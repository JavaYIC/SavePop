using System.Text.Json;

namespace LuoDian.Core;

internal static class BilibiliDownloader
{
    private sealed record Track(Uri Url, string? UserAgent);
    private sealed record DashVideo(string Title, Track Video, Track Audio);

    public static bool IsVideoPage(Uri source) =>
        source.Host is ("www.bilibili.com" or "bilibili.com") &&
        source.AbsolutePath.StartsWith("/video/", StringComparison.OrdinalIgnoreCase);

    public static async Task<string?> TryDownloadAsync(Uri source, string ytDlp, string ffmpeg,
        IReadOnlyList<string> selectionArguments, string work, Action<string> updateTitle,
        Action<double> updateProgress, CancellationToken token)
    {
        var extract = VideoDownloader.CreateToolStartInfo(ytDlp, work,
            [.. selectionArguments, "--dump-single-json", "--", source.AbsoluteUri]);
        string? json = null;
        int exitCode = await VideoDownloader.RunToolAsync(extract, line => json = line, _ => { }, token);
        if (exitCode != 0 || ParseDashVideo(json) is not { } media)
            return null;

        updateTitle(media.Title);
        string staging = Path.Combine(work, "bilibili");
        Directory.CreateDirectory(staging);
        string[] inputs;
        try
        {
            using var transfers = CancellationTokenSource.CreateLinkedTokenSource(token);
            var referer = new Uri(source.GetLeftPart(UriPartial.Path));
            var progress = new double[2];
            void Report(int track, double value)
            {
                lock (progress)
                {
                    progress[track] = Math.Max(progress[track], value);
                    // Reserve the final percentage for muxing the two streams.
                    updateProgress((progress[0] + progress[1]) * 0.49);
                }
            }

            inputs = await Task.WhenAll(
                DownloadTrackAsync(media.Video, referer, staging, "video.m4s", 6, value => Report(0, value), transfers),
                DownloadTrackAsync(media.Audio, referer, staging, "audio.m4s", 2, value => Report(1, value), transfers));
        }
        catch (DownloadException)
        {
            token.ThrowIfCancellationRequested();
            return null;
        }

        string output = Path.Combine(staging, DirectMp4Downloader.GetMp4FileName(media.Title));
        var mux = VideoDownloader.CreateToolStartInfo(ffmpeg, staging,
            ["-nostdin", "-hide_banner", "-loglevel", "error", "-i", inputs[0], "-i", inputs[1],
             "-map", "0:v:0", "-map", "1:a:0", "-c", "copy", output]);
        exitCode = await VideoDownloader.RunToolAsync(mux, _ => { }, _ => { }, token);
        return exitCode == 0 && File.Exists(output) ? output : null;
    }

    private static async Task<string> DownloadTrackAsync(Track track, Uri referer, string staging,
        string fileName, int ranges, Action<double> updateProgress, CancellationTokenSource transfers)
    {
        try
        {
            string? file = await DirectMp4Downloader.TryDownloadTrackAsync(track.Url, referer,
                track.UserAgent, staging, fileName, ranges, updateProgress, transfers.Token);
            if (file is null)
                throw new DownloadException("B 站未返回可用的音视频分轨。");
            updateProgress(100);
            return file;
        }
        catch
        {
            transfers.Cancel();
            throw;
        }
    }

    private static DashVideo? ParseDashVideo(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (ReadString(root, "title") is not { Length: > 0 } title ||
                !root.TryGetProperty("requested_formats", out var formats) ||
                formats.ValueKind != JsonValueKind.Array || formats.GetArrayLength() != 2)
            {
                return null;
            }

            Track? video = null;
            Track? audio = null;
            foreach (var format in formats.EnumerateArray())
            {
                if (ReadString(format, "protocol") != "https" ||
                    !Uri.TryCreate(ReadString(format, "url"), UriKind.Absolute, out var url) ||
                    url.Scheme != "https" || url.UserInfo.Length != 0 || !url.IsDefaultPort ||
                    !(url.Host.EndsWith(".bilivideo.com", StringComparison.OrdinalIgnoreCase) ||
                      url.Host.EndsWith(".bilivideo.cn", StringComparison.OrdinalIgnoreCase)) ||
                    format.TryGetProperty("fragments", out var fragments) && fragments.ValueKind != JsonValueKind.Null ||
                    format.TryGetProperty("has_drm", out var drm) &&
                        drm.ValueKind is not (JsonValueKind.Null or JsonValueKind.False))
                {
                    return null;
                }

                var track = new Track(url, format.TryGetProperty("http_headers", out var headers)
                    ? ReadString(headers, "User-Agent") : null);
                var videoCodec = ReadString(format, "vcodec");
                var audioCodec = ReadString(format, "acodec");
                if (ReadString(format, "ext") == "mp4" && videoCodec is not (null or "none") && audioCodec == "none")
                    video = track;
                if (ReadString(format, "ext") == "m4a" && videoCodec == "none" && audioCodec is not (null or "none"))
                    audio = track;
            }
            return video is not null && audio is not null ? new(title, video, audio) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
