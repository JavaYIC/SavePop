using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace LuoDian.Core;

internal sealed class DownloadException(string message) : Exception(message);

internal sealed class VideoDownloader(string downloadsDirectory, string toolsDirectory)
{
    private const string TitlePrefix = "LUODIAN_TITLE:";
    private const string FilePrefix = "LUODIAN_FILE:";
    private const string ProgressPrefix = "LUODIAN_PROGRESS:";
    private const string YouTubeFragmentConcurrency = "8";
    private static readonly string[] SelectionArguments =
    [
        "--ignore-config", "--no-plugin-dirs", "--no-playlist", "--no-colors",
        "--socket-timeout", "15", "--extractor-retries", "1", "--retries", "2",
        "--format", "bv*[ext=mp4]+ba[ext=m4a]/b[ext=mp4]",
        "--format-sort", "res,fps,vbr,abr", "--format-sort-force"
    ];

    public string? MissingTools(Uri source) =>
        DirectMp4Downloader.IsDirectLink(source) ? null : MissingVideoTools();

    private string? MissingVideoTools() =>
        FindTool("yt-dlp.exe") is null ? "未找到 yt-dlp，请将它放入 SavePop 的 tools 文件夹。"
        : FindTool("ffmpeg.exe") is null ? "未找到 FFmpeg，请将它放入 SavePop 的 tools 文件夹。"
        : null;

    public async Task<string> DownloadAsync(Uri source, Guid id, Action<string> updateTitle,
        Action<double> updateProgress, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var work = Path.Combine(downloadsDirectory, ".luodian-work", id.ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            if (DirectMp4Downloader.IsDirectLink(source)
                && await DirectMp4Downloader.TryDownloadAsync(source, work, updateTitle, updateProgress,
                    cancellationToken).ConfigureAwait(false) is { } directFile)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return SaveResult(work, directFile);
            }

            var ytDlp = FindTool("yt-dlp.exe");
            var ffmpeg = FindTool("ffmpeg.exe");
            if (ytDlp is null || ffmpeg is null)
                throw new DownloadException(MissingVideoTools() ?? "视频工具不可用。");

            if (BilibiliDownloader.IsVideoPage(source) &&
                await BilibiliDownloader.TryDownloadAsync(source, ytDlp, ffmpeg, SelectionArguments,
                    work, updateTitle, updateProgress, cancellationToken).ConfigureAwait(false) is { } fastFile
                && ContainsMp4Video(fastFile))
            {
                cancellationToken.ThrowIfCancellationRequested();
                return SaveResult(work, fastFile);
            }

            var info = CreateToolStartInfo(ytDlp, work, SelectionArguments);
            foreach (var argument in new[]
            {
                "--no-simulate", "--newline", "--progress", "--progress-delta", "0.25", "--windows-filenames",
                "--fragment-retries", "2", "--ffmpeg-location", ffmpeg,
                "--merge-output-format", "mp4", "--remux-video", "mp4",
                "--output", "%(title).130B.%(ext)s",
                "--print", "before_dl:" + TitlePrefix + "%(title)j",
                "--print", "after_move:" + FilePrefix + "%(filepath)j",
                "--progress-template", "download:" + ProgressPrefix
                    + "%(progress.downloaded_bytes)s:%(progress.total_bytes,progress.total_bytes_estimate)s"
            })
            {
                info.ArgumentList.Add(argument);
            }
            if (IsYouTube(source))
            {
                info.ArgumentList.Add("--downloader");
                info.ArgumentList.Add("m3u8:native");
                info.ArgumentList.Add("--concurrent-fragments");
                info.ArgumentList.Add(YouTubeFragmentConcurrency);
                info.ArgumentList.Add("--abort-on-unavailable-fragments");
            }
            if (FindTool("node.exe") is { } node)
            {
                info.ArgumentList.Add("--js-runtimes");
                info.ArgumentList.Add("node:" + node);
            }
            info.ArgumentList.Add("--");
            info.ArgumentList.Add(source.AbsoluteUri);

            string? produced = null;
            string? diagnostic = null;
            int exitCode = await RunToolAsync(info, line =>
            {
                if (line.StartsWith(TitlePrefix, StringComparison.Ordinal))
                {
                    if (ReadJsonString(line[TitlePrefix.Length..]) is { Length: > 0 } title)
                        updateTitle(title);
                }
                else if (line.StartsWith(FilePrefix, StringComparison.Ordinal))
                {
                    produced = ReadJsonString(line[FilePrefix.Length..]);
                }
                else if (line.StartsWith(ProgressPrefix, StringComparison.Ordinal))
                {
                    var lengths = line[ProgressPrefix.Length..].Split(':', 2);
                    if (lengths.Length == 2
                        && long.TryParse(lengths[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var got)
                        && long.TryParse(lengths[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var total)
                        && total > 0)
                    {
                        updateProgress(Math.Clamp(100.0 * got / total, 0, 99));
                    }
                }
            }, line => diagnostic = ErrorHint(line) ?? diagnostic, cancellationToken).ConfigureAwait(false);
            if (exitCode != 0)
                throw new DownloadException(diagnostic ?? $"视频下载失败（退出代码 {exitCode}）。");

            return SaveResult(work, produced);
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static bool IsYouTube(Uri source) =>
        source.Host is ("youtube.com" or "youtu.be" or "youtube-nocookie.com") ||
        source.Host.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase) ||
        source.Host.EndsWith(".youtube-nocookie.com", StringComparison.OrdinalIgnoreCase);

    internal static ProcessStartInfo CreateToolStartInfo(string executable, string work,
        IEnumerable<string> arguments)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
            WorkingDirectory = work
        };
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        return info;
    }

    internal static async Task<int> RunToolAsync(ProcessStartInfo info, Action<string> stdout,
        Action<string> stderr, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(info) ?? throw new DownloadException("无法启动视频工具。");
        using var killOnCancel = token.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); }
            catch (Exception error) when (error is InvalidOperationException
                or System.ComponentModel.Win32Exception) { }
        });
        await Task.WhenAll(process.WaitForExitAsync(),
            ReadLinesAsync(process.StandardOutput, stdout),
            ReadLinesAsync(process.StandardError, stderr)).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return process.ExitCode;
    }

    private string SaveResult(string work, string? produced)
    {
        if (string.IsNullOrWhiteSpace(produced))
            throw new DownloadException("视频工具没有返回已完成的文件。");

        var path = Path.GetFullPath(produced, work);
        var safePrefix = Path.GetFullPath(work).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(safePrefix, StringComparison.OrdinalIgnoreCase)
            || !Path.GetExtension(path).Equals(".mp4", StringComparison.OrdinalIgnoreCase)
            || !File.Exists(path) || !ContainsMp4Video(path))
        {
            throw new DownloadException("没有找到可保存的 MP4 文件。");
        }

        var stem = Path.GetFileNameWithoutExtension(path);
        for (var number = 1; ; number++)
        {
            var filename = number == 1 ? stem + ".mp4" : $"{stem} ({number}).mp4";
            var destination = Path.GetFullPath(Path.Combine(downloadsDirectory, filename));
            try
            {
                File.Move(path, destination);
                return destination;
            }
            catch (IOException) when (File.Exists(destination) || Directory.Exists(destination))
            {
                // Keep the file already in Downloads when another job uses the same name.
            }
        }
    }

    private static bool ContainsMp4Video(string path)
    {
        // A URL or server-provided MIME type is not enough to identify a saved video.
        // Inspect top-level ISO BMFF boxes without reading the contents of the media data.
        using var file = File.OpenRead(path);
        long length = file.Length;
        bool hasMovie = false;
        bool hasMedia = false;
        Span<byte> header = stackalloc byte[8];
        Span<byte> extendedSize = stackalloc byte[8];
        while (length - file.Position >= header.Length)
        {
            long start = file.Position;
            file.ReadExactly(header);
            ulong size = BinaryPrimitives.ReadUInt32BigEndian(header[..4]);
            if (size == 1)
            {
                if (length - file.Position < extendedSize.Length)
                    return false;
                file.ReadExactly(extendedSize);
                size = BinaryPrimitives.ReadUInt64BigEndian(extendedSize);
            }
            else if (size == 0)
            {
                size = (ulong)(length - start);
            }
            if (size < (ulong)(file.Position - start) || size > (ulong)(length - start))
                return false;

            bool containsData = size > (ulong)(file.Position - start);
            hasMovie |= containsData && header[4..].SequenceEqual("moov"u8);
            hasMedia |= containsData && header[4..].SequenceEqual("mdat"u8);
            if (hasMovie && hasMedia)
                return true;
            file.Position = start + (long)size;
        }
        return false;
    }

    private string? FindTool(string filename)
    {
        var projectTool = Path.Combine(toolsDirectory, filename);
        if (File.Exists(projectTool))
            return Path.GetFullPath(projectTool);
        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            var folder = entry.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(folder))
                continue;
            var path = Path.Combine(folder, filename);
            if (File.Exists(path))
                return path;
        }
        return null;
    }

    private static async Task ReadLinesAsync(StreamReader reader, Action<string> handle)
    {
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            handle(line);
    }

    private static string? ReadJsonString(string value)
    {
        try { return JsonSerializer.Deserialize<string>(value); }
        catch (JsonException) { return null; }
    }

    private static string? ErrorHint(string line)
    {
        if (!line.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase))
            return null;
        if (line.Contains("DRM", StringComparison.OrdinalIgnoreCase))
            return "此视频受 DRM 保护。";
        if (line.Contains("sign in", StringComparison.OrdinalIgnoreCase)
            || line.Contains("login", StringComparison.OrdinalIgnoreCase))
            return "网站要求登录或验证。可先试一条无需登录的公开视频。";
        if (line.Contains("requested format is not available", StringComparison.OrdinalIgnoreCase)
            || line.Contains("no video formats", StringComparison.OrdinalIgnoreCase))
            return "此地址没有提供可下载的 MP4 格式。";
        if (line.Contains("unsupported url", StringComparison.OrdinalIgnoreCase))
            return "未识别到视频，请打开视频详情页后再试。";
        if (line.Contains("timed out", StringComparison.OrdinalIgnoreCase)
            || line.Contains("unable to download", StringComparison.OrdinalIgnoreCase))
            return "无法从网站获取视频，请检查页面和网络后重试。";
        return null;
    }
}
