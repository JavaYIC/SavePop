using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace LuoDian.Core;

internal sealed class DownloadException(string message, bool retryLater = false) : Exception(message)
{
    public bool RetryLater { get; } = retryLater;
}

internal sealed class VideoDownloader(string toolsDirectory)
{
    private const string TitlePrefix = "LUODIAN_TITLE:";
    private const string FilePrefix = "LUODIAN_FILE:";
    private const string ProgressPrefix = "LUODIAN_PROGRESS:";
    private const string PostProcessPrefix = "LUODIAN_POSTPROCESS:";
    private const string YouTubeFragmentConcurrency = "8";

    private static string[] GetSelectionArguments(int? maximumVideoHeight)
    {
        var heightFilter = maximumVideoHeight is { } height
            ? FormattableString.Invariant($"[height<={height}]") : "";
        return
        [
            "--ignore-config", "--no-plugin-dirs", "--no-playlist", "--no-colors",
            "--socket-timeout", "15", "--extractor-retries", "1", "--retries", "2",
            "--format", $"bv*[ext=mp4]{heightFilter}+ba[ext=m4a]/b[ext=mp4]{heightFilter}",
            "--format-sort", "res,fps,vbr,abr", "--format-sort-force"
        ];
    }

    public string? MissingTools(Uri source) =>
        DirectMp4Downloader.IsDirectLink(source) ? null : MissingVideoTools();

    private string? MissingVideoTools() =>
        FindTool("yt-dlp.exe") is null ? "未找到 yt-dlp，请将它放入 SavePop 的 tools 文件夹。"
        : FindTool("ffmpeg.exe") is null ? "未找到 FFmpeg，请将它放入 SavePop 的 tools 文件夹。"
        : null;

    public async Task<string> DownloadAsync(Uri source, Guid id, DownloadPreferences preferences,
        Action<string> updateTitle, Action<DownloadProgress> updateProgress, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var downloadsDirectory = preferences.DownloadsDirectory;
        var scratch = Path.Combine(downloadsDirectory, ".luodian-work");
        var jobDirectory = Path.Combine(scratch, id.ToString("N"));
        var directWork = DirectMp4Downloader.IsDirectLink(source) ? Path.Combine(jobDirectory, "direct") : null;
        // A retry can follow a crash. Only the validated direct MP4 checkpoint is reusable.
        var work = Path.Combine(jobDirectory, Path.GetRandomFileName());
        CreateScratchDirectory(scratch);
        CreateScratchDirectory(jobDirectory);
        if (directWork is not null)
            CreateScratchDirectory(directWork);
        bool completed = false;

        string? Publish(string directory, string? path)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = SaveResult(downloadsDirectory, directory, path, cancellationToken);
            completed = result is not null;
            return result;
        }

        string Complete(string directory, string? path) =>
            Publish(directory, path) ?? throw new DownloadException("未找到完整的 MP4 视频，请重试。");

        try
        {
            if (directWork is not null)
            {
                DirectMp4Downloader.CleanupWorkForRetry(directWork);
                if (await DirectMp4Downloader.TryDownloadAsync(source, directWork, updateTitle, updateProgress,
                    cancellationToken).ConfigureAwait(false) is { } directFile)
                {
                    return Complete(directWork, directFile);
                }
            }

            var ytDlp = FindTool("yt-dlp.exe");
            var ffmpeg = FindTool("ffmpeg.exe");
            if (ytDlp is null || ffmpeg is null)
                throw new DownloadException(MissingVideoTools() ?? "视频工具不可用。");

            CreateScratchDirectory(work);
            var selectionArguments = GetSelectionArguments(preferences.MaximumVideoHeight);
            if (BilibiliDownloader.IsVideoPage(source) &&
                await BilibiliDownloader.TryDownloadAsync(source, ytDlp, ffmpeg, selectionArguments,
                    work, updateTitle, updateProgress, cancellationToken).ConfigureAwait(false) is { } fastFile
                && Publish(work, fastFile) is { } published)
            {
                return published;
            }

            updateProgress(new(DownloadStatus.Preparing));
            var info = CreateToolStartInfo(ytDlp, work, selectionArguments);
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
                    + ":%(progress.speed)s:%(progress.eta)s:%(info.vcodec)s",
                "--progress-template", "postprocess:" + PostProcessPrefix + "%(progress.postprocessor)s"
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
            var progressGate = new object();
            bool postProcessing = false;

            void ReportToolProgress(string line)
            {
                lock (progressGate)
                {
                    if (line.StartsWith(PostProcessPrefix, StringComparison.Ordinal))
                    {
                        var processor = line[PostProcessPrefix.Length..].Trim();
                        if (processor is "Merger" or "FFmpegMerger" or "VideoRemuxer" or "FFmpegVideoRemuxer")
                        {
                            postProcessing = true;
                            updateProgress(new(DownloadStatus.Merging, Detail: processor.Contains("Remuxer", StringComparison.Ordinal)
                                ? "正在封装 MP4" : "正在合并音视频"));
                        }
                    }
                    else if (!postProcessing && line.StartsWith(ProgressPrefix, StringComparison.Ordinal) &&
                        ReadToolProgress(line[ProgressPrefix.Length..]) is { } progress)
                    {
                        updateProgress(progress);
                    }
                }
            }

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
                else
                {
                    ReportToolProgress(line);
                }
            }, line =>
            {
                ReportToolProgress(line);
                diagnostic = ErrorHint(line, preferences.MaximumVideoHeight) ?? diagnostic;
            }, cancellationToken).ConfigureAwait(false);
            if (exitCode != 0)
                throw new DownloadException(diagnostic ?? $"视频下载失败（退出代码 {exitCode}）。");

            return Complete(work, produced);
        }
        finally
        {
            if (Directory.Exists(work))
                TryDeleteDirectory(work, recursive: true);
            if (directWork is not null)
            {
                if (!completed)
                    DirectMp4Downloader.CleanupWorkForRetry(directWork);
                TryDeleteDirectory(directWork, recursive: completed);
            }
            TryDeleteDirectory(jobDirectory, recursive: false);
        }
    }

    private static DownloadProgress? ReadToolProgress(string line)
    {
        var values = line.Split(':', 5);
        if (values.Length != 5)
            return null;

        static double? ReadNumber(string value) =>
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            && double.IsFinite(number) && number >= 0 ? number : null;

        var received = ReadNumber(values[0]);
        var total = ReadNumber(values[1]);
        var speed = ReadNumber(values[2]);
        var eta = ReadNumber(values[3]);
        if (eta is null && total > received && speed is > 0)
            eta = (total - received) / speed;
        double? percent = received is { } bytes && total is > 0
            ? Math.Clamp(100 * (bytes / total.Value), 0, 99) : null;
        var remaining = eta is > 0 and < 31536000 ? TimeSpan.FromSeconds(eta.Value) : (TimeSpan?)null;
        return new(DownloadStatus.Downloading, percent, speed is > 0 ? speed : null, remaining,
            values[4] == "none" ? "正在下载音频" : "正在下载视频");
    }

    private static void CreateScratchDirectory(string path)
    {
        if (Directory.CreateDirectory(path).Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new DownloadException("临时目录已被重定向，请更换下载目录后重试。");
    }

    private static void TryDeleteDirectory(string directory, bool recursive)
    {
        try
        {
            if (!File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
                Directory.Delete(directory, recursive);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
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
        void StopTool()
        {
            try { process.Kill(entireProcessTree: true); }
            catch (Exception error) when (error is InvalidOperationException
                or System.ComponentModel.Win32Exception or AggregateException)
            { }
        }

        // A failed callback must not leave the child blocked on a full stdout/stderr pipe.
        async Task ReadLinesAsync(StreamReader reader, Action<string> handle)
        {
            try
            {
                while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
                    handle(line);
            }
            catch
            {
                StopTool();
                throw;
            }
        }

        using var killOnCancel = token.Register(StopTool);
        await Task.WhenAll(process.WaitForExitAsync(),
            ReadLinesAsync(process.StandardOutput, stdout),
            ReadLinesAsync(process.StandardError, stderr)).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return process.ExitCode;
    }

    private static string? SaveResult(string downloadsDirectory, string work, string? produced, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(produced))
            throw new DownloadException("视频工具没有返回已完成的文件。");

        var path = Path.GetFullPath(produced, work);
        var safePrefix = Path.GetFullPath(work).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(safePrefix, StringComparison.OrdinalIgnoreCase)
            || !Path.GetExtension(path).Equals(".mp4", StringComparison.OrdinalIgnoreCase)
            || !File.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)
            || !ContainsMp4Video(path, token))
        {
            return null;
        }

        var stem = Path.GetFileNameWithoutExtension(path);
        for (var number = 1; ; number++)
        {
            token.ThrowIfCancellationRequested();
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

    private static bool ContainsMp4Video(string path, CancellationToken token)
    {
        // Both audio-only and video MP4s have moov and mdat. Check the track's handler
        // and all top-level boundaries, including fragments after the first mdat.
        using var file = File.OpenRead(path);
        long length = file.Length;
        bool hasVideo = false;
        bool hasMedia = false;
        Span<byte> header = stackalloc byte[8];
        while (file.Position < length)
        {
            token.ThrowIfCancellationRequested();
            if (!ReadBox(file, length, header, out var end))
                return false;
            if (header[4..].SequenceEqual("moov"u8))
                hasVideo |= HasVideoHandler(file, end, "trakmdiahdlr"u8, token);
            if (header[4..].SequenceEqual("mdat"u8) && end > file.Position)
                hasMedia = true;
            file.Position = end;
        }
        return hasVideo && hasMedia;
    }

    // Walk only moov/trak/mdia/hdlr. The fixed path bounds recursion to three levels.
    private static bool HasVideoHandler(Stream file, long limit, ReadOnlySpan<byte> path, CancellationToken token)
    {
        Span<byte> header = stackalloc byte[8];
        Span<byte> handler = stackalloc byte[12];
        while (file.Position < limit)
        {
            token.ThrowIfCancellationRequested();
            if (!ReadBox(file, limit, header, out var end))
                return false;
            if (header[4..].SequenceEqual(path[..4]))
            {
                if (path.Length > 4)
                {
                    if (HasVideoHandler(file, end, path[4..], token))
                        return true;
                }
                else if (end - file.Position >= handler.Length)
                {
                    file.ReadExactly(handler);
                    if (handler[8..].SequenceEqual("vide"u8))
                        return true;
                }
            }
            file.Position = end;
        }
        return false;
    }

    private static bool ReadBox(Stream file, long limit, Span<byte> header, out long end)
    {
        end = limit;
        long start = file.Position;
        if (limit - start < header.Length)
            return false;
        file.ReadExactly(header);
        ulong size = BinaryPrimitives.ReadUInt32BigEndian(header[..4]);
        if (size == 0)
            return true;
        if (size == 1)
        {
            Span<byte> extended = stackalloc byte[8];
            if (limit - file.Position < extended.Length)
                return false;
            file.ReadExactly(extended);
            size = BinaryPrimitives.ReadUInt64BigEndian(extended);
        }
        if (size < (ulong)(file.Position - start) || size > (ulong)(limit - start))
            return false;
        end = start + (long)size;
        return true;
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

    private static string? ReadJsonString(string value)
    {
        try { return JsonSerializer.Deserialize<string>(value); }
        catch (JsonException) { return null; }
    }

    private static string? ErrorHint(string line, int? maximumVideoHeight)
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
            return maximumVideoHeight is { } height ? $"此地址没有提供 {height}p 或更低画质的可下载 MP4。"
                : "此地址没有提供可下载的 MP4 格式。";
        if (line.Contains("unsupported url", StringComparison.OrdinalIgnoreCase))
            return "未识别到视频，请打开视频详情页后再试。";
        if (line.Contains("timed out", StringComparison.OrdinalIgnoreCase)
            || line.Contains("unable to download", StringComparison.OrdinalIgnoreCase))
            return "无法从网站获取视频，请检查页面和网络后重试。";
        return null;
    }
}
