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
        Action<DownloadProgress> updateProgress, CancellationToken token)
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
            var progress = new DownloadProgress?[2];
            void Report(int track, DownloadProgress value)
            {
                lock (progress)
                {
                    progress[track] = value;
                    var percent = (progress[0], progress[1]) switch
                    {
                        ({ Percent: { } video, TotalBytes: > 0 and var videoSize },
                            { Percent: { } audio, TotalBytes: > 0 and var audioSize }) =>
                            Math.Min((video * videoSize + audio * audioSize) / ((double)videoSize + audioSize), 99),
                        _ => (double?)null
                    };
                    var speed = (progress[0]?.BytesPerSecond ?? 0) + (progress[1]?.BytesPerSecond ?? 0);
                    var remaining = (TimeLeft(progress[0]), TimeLeft(progress[1])) switch
                    {
                        ({ } video, { } audio) => video > audio ? video : audio,
                        _ => (TimeSpan?)null
                    };
                    updateProgress(new(DownloadStatus.Downloading, percent, speed > 0 ? speed : null,
                        remaining > TimeSpan.Zero ? remaining : null, "正在下载音视频"));
                }
            }

            inputs = await Task.WhenAll(
                DownloadTrackAsync(media.Video, referer, staging, "video.m4s", 6, value => Report(0, value), transfers),
                DownloadTrackAsync(media.Audio, referer, staging, "audio.m4s", 2, value => Report(1, value), transfers));
        }
        catch (DownloadException error) when (!error.RetryLater)
        {
            token.ThrowIfCancellationRequested();
            return null;
        }

        string output = Path.Combine(staging, DirectMp4Downloader.GetMp4FileName(media.Title));
        updateProgress(new(DownloadStatus.Merging, Detail: "正在合并音视频"));
        var mux = VideoDownloader.CreateToolStartInfo(ffmpeg, staging,
            ["-nostdin", "-hide_banner", "-loglevel", "error", "-i", inputs[0], "-i", inputs[1],
             "-map", "0:v:0", "-map", "1:a:0", "-c", "copy", output]);
        exitCode = await VideoDownloader.RunToolAsync(mux, _ => { }, _ => { }, token);
        return exitCode == 0 && File.Exists(output) ? output : null;
    }

    private static TimeSpan? TimeLeft(DownloadProgress? progress) =>
        progress is { Percent: >= 100 } ? TimeSpan.Zero : progress?.EstimatedRemaining;

    private static async Task<string> DownloadTrackAsync(Track track, Uri referer, string staging,
        string fileName, int ranges, Action<DownloadProgress> updateProgress, CancellationTokenSource transfers)
    {
        try
        {
            string? file = await DirectMp4Downloader.TryDownloadTrackAsync(track.Url, referer,
                track.UserAgent, staging, fileName, ranges, updateProgress, transfers.Token);
            if (file is null)
                throw new DownloadException("B 站未返回可用的音视频分轨。");
            updateProgress(new(DownloadStatus.Downloading, 100, TotalBytes: new FileInfo(file).Length));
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
