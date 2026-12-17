using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using static SavePop.Protocol.BridgeFrames;

namespace SavePop.Core;

public sealed record DownloadRequest(string Url, string? Title = null);

public sealed record BridgeReply(bool Ok, string? Error = null);

public sealed record DownloadPreferences(string DownloadsDirectory, int? MaximumVideoHeight = null,
    int MaximumConcurrentDownloads = 1);

public enum DownloadStatus { Queued, Preparing, Downloading, Completed, Failed, Merging, Canceled, Canceling }

public sealed record DownloadState(
    Guid Id, string Url, string Title, DownloadStatus Status, double? Percent,
    string? Detail, string? FilePath, DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt = null,
    [property: JsonIgnore] double? BytesPerSecond = null,
    [property: JsonIgnore] TimeSpan? EstimatedRemaining = null,
    [property: JsonIgnore] bool CanRetry = false,
    string? RetryUrl = null, DownloadPreferences? Preferences = null, bool RequiresYouTubeSignIn = false);

internal sealed record DownloadProgress(DownloadStatus Status, double? Percent = null,
    double? BytesPerSecond = null, TimeSpan? EstimatedRemaining = null, string? Detail = null,
    long? TotalBytes = null);

public sealed class DownloadQueue : IAsyncDisposable
{
    private sealed class Job(Guid id, Uri source, string key, DownloadPreferences preferences)
    {
        public Guid Id { get; } = id;
        public Uri Source { get; } = source;
        public string Key { get; } = key;
        public DownloadPreferences Preferences { get; } = preferences;
        // One explicitly selected login file for this attempt only. Never part of download history.
        public string? YouTubeSessionFile { get; init; }
        public CancellationTokenSource Stop { get; } = new();
        public LinkedListNode<Job>? PendingNode { get; set; }
        public Task? Execution { get; set; }
        public Task? Cancellation { get; set; }
        public bool UserCanceled { get; set; }
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly object gate = new();
    private readonly Dictionary<Guid, DownloadState> history;
    private readonly Dictionary<Guid, Job> active = new();
    private readonly Dictionary<Guid, Uri> retrySources = new();
    private readonly HashSet<string> activeSources = new(StringComparer.Ordinal);
    private readonly LinkedList<Job> pending = new();
    private readonly string historyPath;
    private readonly VideoDownloader downloader;
    private DownloadPreferences preferences;
    private Guid[]? orderedIds;
    private string? recoveryWarning;
    private string? saveWarning;
    private bool historyUnreadable;
    private bool protectDamagedHistory;
    private int running;
    private bool updating;
    private bool closing;
    private Task? shutdown;

    public DownloadQueue(string workspaceDirectory, string downloadsDirectory, string toolsDirectory)
    {
        Directory.CreateDirectory(workspaceDirectory);
        historyPath = Path.Combine(workspaceDirectory, "downloads.json");
        downloader = new VideoDownloader(toolsDirectory);
        preferences = new DownloadPreferences(Path.GetFullPath(downloadsDirectory));
        history = LoadHistory();
    }

    public event Action? Changed;

    public string? HistoryWarning
    {
        get { lock (gate) return saveWarning ?? recoveryWarning; }
    }

    private void NotifyChanged()
    {
        // A closed window or another observer must not interrupt a download or its persistence.
        foreach (var observer in Delegate.EnumerateInvocationList(Changed))
        {
            try { observer(); }
            catch (Exception error) { Debug.WriteLine($"SavePop queue observer: {error.GetType().Name}"); }
        }
    }

    public void UpdatePreferences(DownloadPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        ArgumentException.ThrowIfNullOrWhiteSpace(preferences.DownloadsDirectory);
        if (preferences.MaximumVideoHeight is not (null or 720 or 1080))
            throw new ArgumentOutOfRangeException(nameof(preferences), "画质上限须为 720p、1080p 或无限制。");
        if (preferences.MaximumConcurrentDownloads is < 1 or > 3)
            throw new ArgumentOutOfRangeException(nameof(preferences), "同时下载数须介于 1 和 3。");

        var downloadsDirectory = Path.GetFullPath(preferences.DownloadsDirectory);
        lock (gate)
        {
            this.preferences = preferences with { DownloadsDirectory = downloadsDirectory };
            StartPendingJobs();
        }
    }

    public IReadOnlyList<DownloadState> Snapshot()
    {
        lock (gate)
        {
            // Progress notifications change the row data, but not the ordering.
            orderedIds ??= history.Values
                .OrderByDescending(item => item.CompletedAt ?? item.CreatedAt)
                .Select(row => row.Id)
                .ToArray();
            var snapshot = new DownloadState[orderedIds.Length];
            for (int i = 0; i < orderedIds.Length; i++)
                snapshot[i] = history[orderedIds[i]];
            return snapshot;
        }
    }

    public bool TryBeginClose(bool interruptActiveDownloads)
    {
        lock (gate)
        {
            if (active.Count != 0 && !interruptActiveDownloads)
                return false;
            closing = true;
            return true;
        }
    }

    public void EndClose()
    {
        lock (gate)
        {
            closing = false;
            StartPendingJobs();
        }
    }

    public bool TryBeginUpdate()
    {
        lock (gate)
        {
            if (updating || closing || shutdown is not null || active.Count != 0)
                return false;
            updating = true;
            return true;
        }
    }

    public void EndUpdate()
    {
        lock (gate)
            updating = false;
    }

    public Task<BridgeReply> EnqueueAsync(DownloadRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ReadSource(request.Url) is not { } source)
            return Task.FromResult(new BridgeReply(false, "视频地址无效。"));

        var id = Guid.NewGuid();
        var title = CleanTitle(request.Title, source.Host);
        var retryUrl = GetSafeRetryUrl(source);
        return ScheduleAsync(() =>
        {
            var row = new DownloadState(id, source.GetLeftPart(UriPartial.Path), title, DownloadStatus.Queued,
                null, null, null, DateTimeOffset.UtcNow, RetryUrl: retryUrl, Preferences: preferences);
            return QueueJob(source, row, preferences);
        }, cancellationToken);
    }

    public Task<BridgeReply> RetryAsync(Guid id, CancellationToken cancellationToken = default) =>
        RetryCoreAsync(id, null, cancellationToken);

    public Task<BridgeReply> RetryYouTubeAsync(Guid id, string selectedFile, CancellationToken cancellationToken = default) =>
        string.IsNullOrWhiteSpace(selectedFile)
            ? Task.FromResult(new BridgeReply(false, "请先选择 YouTube 登录文件。"))
            : RetryCoreAsync(id, selectedFile, cancellationToken);

    private Task<BridgeReply> RetryCoreAsync(Guid id, string? selectedFile, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ScheduleAsync(() =>
        {
            if (!history.TryGetValue(id, out var row) || !row.CanRetry ||
                (retrySources.GetValueOrDefault(id) ?? ReadSource(row.RetryUrl)) is not { } source)
            {
                return new BridgeReply(false, "此任务无法重试，请从网页重新发起下载。");
            }

            if (selectedFile is not null)
            {
                // A launch URL can contain arbitrary query parameters. Only pass a canonical watch URL.
                if (!row.RequiresYouTubeSignIn || row.Status != DownloadStatus.Failed || !IsYouTube(source) ||
                    ReadSource(GetSafeRetryUrl(source)) is not { } watch)
                    return new BridgeReply(false, "此任务不支持 YouTube 登录重试。");
                source = watch;
            }
            var retryPreferences = row.Preferences ?? preferences;
            return QueueJob(source, row with
            {
                Status = DownloadStatus.Queued,
                Percent = null,
                Detail = null,
                FilePath = null,
                CanRetry = false,
                RequiresYouTubeSignIn = false,
                CompletedAt = null,
                Preferences = retryPreferences
            }, retryPreferences, selectedFile);
        }, cancellationToken);
    }

    // Keep the durable write and the admission decision atomic, and off the WPF dispatcher.
    private Task<BridgeReply> ScheduleAsync(Func<BridgeReply> submit, CancellationToken token) =>
        Task.Run(() =>
        {
            BridgeReply reply;
            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                reply = submit();
            }
            if (reply.Ok)
                NotifyChanged();
            return reply;
        }, token);

    public BridgeReply Cancel(Guid id)
    {
        lock (gate)
        {
            if (!active.TryGetValue(id, out var job) || job.UserCanceled || closing || shutdown is not null)
                return new(false, "此任务目前无法取消。");

            job.UserCanceled = true;
            if (job.PendingNode is { } node)
            {
                pending.Remove(node);
                RemoveActiveJob(job);
                job.Stop.Dispose();
                SetTerminalState(job, DownloadStatus.Canceled, "已取消下载。");
                PersistTerminalStates();
            }
            else
            {
                history[id] = history[id] with
                {
                    Status = DownloadStatus.Canceling,
                    Detail = "正在取消",
                    BytesPerSecond = null,
                    EstimatedRemaining = null
                };
                job.Cancellation = job.Stop.CancelAsync();
            }
        }
        NotifyChanged();
        return new(true);
    }

    // The caller holds gate until both the durable queue record and the live job are in place.
    private BridgeReply QueueJob(Uri source, DownloadState row, DownloadPreferences jobPreferences,
        string? youTubeSessionFile = null)
    {
        if (closing || shutdown is not null)
            return new(false, "SavePop 正在关闭，请稍后重试。");
        if (historyUnreadable)
            return new(false, recoveryWarning);
        if (updating)
            return new(false, "SavePop 正在升级，请重启后重试。");
        if (downloader.MissingTools(source) is { } error)
            return new(false, error);

        var key = row.RetryUrl ?? source.AbsoluteUri;
        if (activeSources.Contains(key))
            return new(false, "这条视频已在下载队列中。");

        var previous = history.GetValueOrDefault(row.Id);
        history[row.Id] = row;
        try
        {
            SaveHistory();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (previous is null)
                history.Remove(row.Id);
            else
                history[row.Id] = previous;
            return new(false, "下载记录写入失败，请检查权限和可用磁盘空间。");
        }

        orderedIds = null;
        var job = new Job(row.Id, source, key, jobPreferences) { YouTubeSessionFile = youTubeSessionFile };
        active.Add(job.Id, job);
        activeSources.Add(key);
        job.PendingNode = pending.AddLast(job);
        StartPendingJobs();
        return new(true);
    }

    private void StartPendingJobs()
    {
        while (!closing && shutdown is null && running < preferences.MaximumConcurrentDownloads &&
            pending.First is { } next)
        {
            var job = next.Value;
            pending.RemoveFirst();
            job.PendingNode = null;
            running++;
            job.Execution = Task.Run(() => RunAsync(job));
        }
    }

    private async Task RunAsync(Job job)
    {
        string? result = null;
        string? error = null;
        bool requiresYouTubeSignIn = false;
        try
        {
            job.Stop.Token.ThrowIfCancellationRequested();
            Update(job, item => item with { Status = DownloadStatus.Preparing, Detail = "正在解析视频" });
            result = await downloader.DownloadAsync(job.Source, job.Id, job.Preferences,
                title => Update(job, item => item with { Title = CleanTitle(title, job.Source.Host) }),
                progress => Update(job, item => item with
                {
                    Status = progress.Status,
                    Percent = progress.Percent is { } percent && double.IsFinite(percent)
                        ? Math.Clamp(percent, 0, 100) : null,
                    Detail = progress.Detail ?? progress.Status switch
                    {
                        DownloadStatus.Preparing => "正在解析视频",
                        DownloadStatus.Merging => "正在合并音视频",
                        _ => "正在下载"
                    },
                    BytesPerSecond = progress.BytesPerSecond,
                    EstimatedRemaining = progress.EstimatedRemaining
                }), job.Stop.Token, job.YouTubeSessionFile).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (job.Stop.IsCancellationRequested)
        {
            error = "应用已关闭，下载已中断。";
        }
        catch (DownloadException exception)
        {
            error = exception.Message;
            requiresYouTubeSignIn = exception.RequiresYouTubeSignIn && IsYouTube(job.Source);
        }
        catch (UnauthorizedAccessException)
        {
            error = "无法写入下载目录，请检查目录权限。";
        }
        catch (IOException)
        {
            error = "文件保存失败，请检查下载目录和磁盘空间。";
        }
        catch (System.ComponentModel.Win32Exception)
        {
            error = "视频工具无法启动，请检查 yt-dlp 和 FFmpeg。";
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"SavePop download failed: {exception.GetType().Name}");
            error = "下载遇到意外错误，请重试。";
        }

        Task? cancellation;
        lock (gate)
        {
            cancellation = job.Cancellation;
            if (result is not null)
                SetTerminalState(job, DownloadStatus.Completed, filePath: result);
            else if (job.UserCanceled)
                SetTerminalState(job, DownloadStatus.Canceled, "已取消下载。");
            else
                SetTerminalState(job, DownloadStatus.Failed, error ?? "下载失败，请重试。",
                    requiresYouTubeSignIn: requiresYouTubeSignIn);

            PersistTerminalStates();
            RemoveActiveJob(job);
            running--;
            StartPendingJobs();
        }

        try
        {
            if (cancellation is not null)
                await cancellation.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"SavePop cancellation callback failed: {exception.GetType().Name}");
        }
        finally
        {
            job.Stop.Dispose();
            NotifyChanged();
        }
    }

    private void RemoveActiveJob(Job job)
    {
        active.Remove(job.Id);
        activeSources.Remove(job.Key);
    }

    private void SetTerminalState(Job job, DownloadStatus status, string? detail = null, string? filePath = null,
        bool requiresYouTubeSignIn = false)
    {
        bool completed = status == DownloadStatus.Completed;
        if (completed)
        {
            orderedIds = null;
            retrySources.Remove(job.Id);
        }
        else
            retrySources[job.Id] = job.Source;

        history[job.Id] = history[job.Id] with
        {
            Status = status,
            Detail = detail,
            FilePath = filePath,
            RequiresYouTubeSignIn = requiresYouTubeSignIn,
            Percent = completed ? 100 : null,
            CompletedAt = completed ? DateTimeOffset.UtcNow : null,
            BytesPerSecond = null,
            EstimatedRemaining = null,
            CanRetry = !completed
        };
    }

    private void Update(Job job, Func<DownloadState, DownloadState> update)
    {
        lock (gate)
        {
            if (job.Stop.IsCancellationRequested)
                return;
            var previous = history[job.Id];
            var next = update(previous);
            if (next == previous)
                return;
            history[job.Id] = next;
        }
        NotifyChanged();
    }

    private void PersistTerminalStates()
    {
        try { SaveHistory(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            saveWarning = "最近的下载状态未能保存，请检查磁盘空间和写入权限。";
        }
    }

    private Dictionary<Guid, DownloadState> LoadHistory()
    {
        var rows = new Dictionary<Guid, DownloadState>();
        try
        {
            if (ReadHistory(historyPath, rows))
                return rows;
        }
        catch (FileNotFoundException) { return rows; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            historyUnreadable = true;
            recoveryWarning = "暂时无法读取下载记录。请检查文件权限，关闭占用记录的程序后重启 SavePop。";
            return new();
        }

        // Keep the original untouched until the next successful atomic write. Prefer newer rows.
        protectDamagedHistory = true;
        try { ReadHistory(historyPath + ".bak", rows); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        recoveryWarning = rows.Count == 0
            ? "下载记录已损坏，原件已保留。已下载的文件不受影响。"
            : "下载记录有损坏，已恢复可读取的记录并保留原件。";
        return rows;
    }

    private bool ReadHistory(string path, Dictionary<Guid, DownloadState> rows)
    {
        ReadOnlySpan<byte> bytes = File.ReadAllBytes(path);
        var reader = new Utf8JsonReader(bytes.StartsWith(System.Text.Encoding.UTF8.Preamble) ? bytes[3..] : bytes);
        bool healthy = true;
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                return false;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndArray)
                    return !reader.Read() && healthy;
                // Parse the whole entry before deserializing it so one invalid field does not
                // prevent recovery of later entries. A truncated file still yields its prefix.
                using var entry = JsonDocument.ParseValue(ref reader);
                try
                {
                    if (entry.Deserialize<DownloadState>(Json) is not { } row ||
                        row.Id == Guid.Empty || !Enum.IsDefined(row.Status) ||
                        !rows.TryAdd(row.Id, RestoreRow(row, ref healthy)))
                    {
                        healthy = false;
                    }
                }
                catch (JsonException) { healthy = false; }
            }
        }
        catch (JsonException) { return false; }
        return false;
    }

    private DownloadState RestoreRow(DownloadState row, ref bool healthy)
    {
        var source = ReadSource(row.Url);
        var retry = ReadSource(row.RetryUrl);
        var retryUrl = retry is not null ? GetSafeRetryUrl(retry)
            : row.Preferences is null && source is not null ? GetSafeRetryUrl(source, legacy: true) : null;
        if (row.RetryUrl is not null && (retryUrl is null || !MatchesOriginalSource(source, retryUrl)))
        {
            // Missing metadata identifies legacy records. Never infer a retry from a damaged new record.
            row = row with { Preferences = row.Preferences ?? preferences };
            retryUrl = null;
            healthy = false;
        }
        if (row.Preferences is { } saved &&
            (saved.MaximumVideoHeight is not (null or 720 or 1080) ||
             saved.MaximumConcurrentDownloads is < 1 or > 3 ||
             !ValidPath(saved.DownloadsDirectory)))
        {
            // Do not silently redirect a retry to another folder when the original path is damaged.
            row = row with { Preferences = preferences };
            retryUrl = null;
            healthy = false;
        }
        bool completed = row.Status == DownloadStatus.Completed;
        if (row.FilePath is not null && (!ValidPath(row.FilePath) ||
            !row.FilePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)))
        {
            healthy = false;
            row = row with { FilePath = null };
        }
        if (row.Status is DownloadStatus.Queued or DownloadStatus.Preparing or DownloadStatus.Downloading
            or DownloadStatus.Merging or DownloadStatus.Canceling)
        {
            row = row with
            {
                Status = DownloadStatus.Failed,
                Percent = null,
                Detail = retryUrl is not null ? "上次下载中断，可以重试。" : "上次下载中断，请从网页重新发起。"
            };
        }
        return row with
        {
            Url = source?.GetLeftPart(UriPartial.Path) ?? "",
            Title = CleanTitle(row.Title, source?.Host ?? "视频"),
            Percent = completed ? 100 : null,
            CompletedAt = completed ? row.CompletedAt : null,
            FilePath = completed ? row.FilePath : null,
            RetryUrl = retryUrl,
            RequiresYouTubeSignIn = row.RequiresYouTubeSignIn && source is not null && IsYouTube(source) && retryUrl is not null,
            CanRetry = retryUrl is not null && row.Status is DownloadStatus.Failed or DownloadStatus.Canceled
        };
    }

    private static bool MatchesOriginalSource(Uri? source, string retryUrl)
    {
        if (source is null || ReadSource(retryUrl) is not { } retry)
            return false;
        if (source.GetLeftPart(UriPartial.Path) == retry.GetLeftPart(UriPartial.Path))
            return true;
        // YouTube retry links are canonicalized; stored display paths intentionally omit ?v=.
        return IsYouTube(source) && IsYouTube(retry) &&
            (source.AbsolutePath.TrimEnd('/') == "/watch" || GetSafeRetryUrl(source) == retryUrl);
    }

    private static bool IsYouTube(Uri source) => source.IsDefaultPort &&
        source.Host is "youtube.com" or "www.youtube.com" or "m.youtube.com" or "music.youtube.com"
            or "youtube-nocookie.com" or "www.youtube-nocookie.com" or "youtu.be";

    private static bool ValidPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
            path.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            return false;
        try
        {
            _ = Path.GetFullPath(path);
            return true;
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }

    private static string? GetSafeRetryUrl(Uri source, bool legacy = false)
    {
        // Keeping the pathname for display is separate from deciding whether it identifies a retryable video.
        string path = source.AbsolutePath.TrimEnd('/');
        string baseUrl = source.GetLeftPart(UriPartial.Path);
        if (source.IsDefaultPort)
        {
            if (IsYouTube(source))
            {
                var id = ReadYouTubeVideoId(source, path);
                return id is { Length: 11 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
                    ? $"https://www.youtube.com/watch?v={id}" : null;
            }

            if (source.Host is "bilibili.com" or "www.bilibili.com" or "m.bilibili.com" &&
                path.StartsWith("/video/", StringComparison.OrdinalIgnoreCase))
            {
                string id = path["/video/".Length..];
                if (!(id.StartsWith("BV", StringComparison.Ordinal) && id.Length == 12 && id.All(char.IsAsciiLetterOrDigit)
                    || id.StartsWith("av", StringComparison.OrdinalIgnoreCase) && id.Length > 2 && id[2..].All(char.IsAsciiDigit)))
                {
                    return null;
                }

                var part = ReadQueryValue(source, "p");
                if (part is null)
                    return baseUrl;
                return int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var page) && page > 0
                    ? FormattableString.Invariant($"{baseUrl}?p={page}") : null;
            }
        }

        return source.Query.Length == 0 && path.Length != 0 &&
            (!legacy || DirectMp4Downloader.IsDirectLink(source)) ? baseUrl : null;
    }

    private static string? ReadYouTubeVideoId(Uri source, string path)
    {
        if (source.Host == "youtu.be")
            return path.TrimStart('/');
        if (path == "/watch")
            return ReadQueryValue(source, "v");

        var segments = path.Split('/');
        return segments is ["", "shorts" or "live" or "embed", var id] ? id : null;
    }

    private static string? ReadQueryValue(Uri source, string name)
    {
        string? found = null;
        foreach (var field in source.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = field.Split('=', 2);
            if (Uri.UnescapeDataString(pair[0]) != name)
                continue;
            if (found is not null)
                return "";
            found = pair.Length == 2 ? Uri.UnescapeDataString(pair[1]) : "";
        }
        return found;
    }

    private void SaveHistory()
    {
        var temporary = $"{historyPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, history.Values, Json);
                file.Flush(flushToDisk: true);
            }
            if (File.Exists(historyPath))
            {
                string backup = protectDamagedHistory
                    ? $"{historyPath}.damaged-{Guid.NewGuid():N}" : historyPath + ".bak";
                File.Replace(temporary, historyPath, backup);
            }
            else
                File.Move(temporary, historyPath);
            protectDamagedHistory = false;
            saveWarning = null;
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static string CleanTitle(string? title, string fallback)
    {
        // A browser can supply the complete signed media URL as its document title.
        if (string.IsNullOrWhiteSpace(title))
            return fallback;
        title = title.Trim();
        if (title.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            title.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return fallback;
        var clean = new string(title.Where(c => !char.IsControl(c)).Take(200).ToArray());
        if (clean.Length != 0 && char.IsHighSurrogate(clean[^1]))
            clean = clean[..^1];
        return string.IsNullOrWhiteSpace(clean) ? fallback : clean;
    }

    public ValueTask DisposeAsync()
    {
        Task completion;
        lock (gate)
        {
            if (shutdown is not null)
                return new(shutdown);

            var executions = new List<Task>(running);
            foreach (var job in active.Values)
            {
                if (job.Execution is not { } execution)
                    continue;
                job.Cancellation ??= job.Stop.CancelAsync();
                executions.Add(execution);
            }
            shutdown = completion = Task.WhenAll(executions);
            bool needsSave = pending.Count > 0 || saveWarning is not null;
            while (pending.First is { } node)
            {
                var job = node.Value;
                pending.RemoveFirst();
                RemoveActiveJob(job);
                job.Stop.Dispose();
                SetTerminalState(job, DownloadStatus.Failed, "应用已关闭，下载已中断。");
            }
            if (needsSave)
                PersistTerminalStates();
        }
        NotifyChanged();
        return new(completion);
    }
}
