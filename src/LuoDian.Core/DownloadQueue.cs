using System.Text.Json;
using System.Threading.Channels;

namespace LuoDian.Core;

public sealed record DownloadRequest(string Url, string? Title = null);

public sealed record BridgeReply(bool Ok, string? Error = null);

public enum DownloadStatus { Queued, Preparing, Downloading, Completed, Failed }

public sealed record DownloadState(
    Guid Id, string Url, string Title, DownloadStatus Status, double? Percent,
    string? Detail, string? FilePath, DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt = null);

public sealed class DownloadQueue : IAsyncDisposable
{
    private sealed record Job(Guid Id, Uri Source);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly object gate = new();
    private readonly Dictionary<Guid, DownloadState> history;
    private readonly HashSet<string> active = new(StringComparer.Ordinal);
    private readonly Channel<Job> jobs = Channel.CreateUnbounded<Job>(new() { SingleReader = true });
    private readonly CancellationTokenSource stop = new();
    private readonly string historyPath;
    private readonly VideoDownloader downloader;
    private readonly Task worker;
    private bool updating;

    public DownloadQueue(string workspaceDirectory, string downloadsDirectory, string toolsDirectory)
    {
        Directory.CreateDirectory(workspaceDirectory);
        historyPath = Path.Combine(workspaceDirectory, "downloads.json");
        downloader = new VideoDownloader(downloadsDirectory, toolsDirectory);
        history = LoadHistory();
        worker = Task.Run(RunAsync);
    }

    public event Action? Changed;

    public IReadOnlyList<DownloadState> Snapshot()
    {
        lock (gate)
        {
            return history.Values
                .OrderByDescending(item => item.CompletedAt ?? item.CreatedAt)
                .ToArray();
        }
    }

    public bool TryBeginUpdate()
    {
        lock (gate)
        {
            if (updating || stop.IsCancellationRequested || active.Count != 0)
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
        if (request.Url is null || request.Url.Length > 4096
            || !Uri.TryCreate(request.Url, UriKind.Absolute, out var source)
            || source.Scheme is not ("http" or "https") || source.UserInfo.Length != 0)
        {
            return Task.FromResult(new BridgeReply(false, "视频地址无效。"));
        }

        if (downloader.MissingTools(source) is { } error)
            return Task.FromResult(new BridgeReply(false, error));

        source = new UriBuilder(source) { Fragment = "" }.Uri;
        var id = Guid.NewGuid();
        var title = string.IsNullOrWhiteSpace(request.Title) ? source.Host : CleanTitle(request.Title);
        // Keep the source query only in the live job. Media URLs can contain temporary credentials.
        var row = new DownloadState(id, source.GetLeftPart(UriPartial.Path), title,
            DownloadStatus.Queued, null, null, null, DateTimeOffset.UtcNow);
        lock (gate)
        {
            if (stop.IsCancellationRequested)
                return Task.FromResult(new BridgeReply(false, "SavePop 正在关闭，请稍后重试。"));
            if (updating)
                return Task.FromResult(new BridgeReply(false, "SavePop 正在升级，请重启后重试。"));
            if (!active.Add(source.AbsoluteUri))
                return Task.FromResult(new BridgeReply(false, "这条视频已在下载队列中。"));

            history.Add(id, row);
            try
            {
                SaveHistory();
            }
            catch (IOException)
            {
                history.Remove(id);
                active.Remove(source.AbsoluteUri);
                return Task.FromResult(new BridgeReply(false, "下载记录写入失败，请检查可用磁盘空间。"));
            }
            catch (UnauthorizedAccessException)
            {
                history.Remove(id);
                active.Remove(source.AbsoluteUri);
                return Task.FromResult(new BridgeReply(false, "SavePop 无法写入下载记录。"));
            }
            jobs.Writer.TryWrite(new(id, source));
        }
        Changed?.Invoke();
        return Task.FromResult(new BridgeReply(true));
    }

    private async Task RunAsync()
    {
        await foreach (var job in jobs.Reader.ReadAllAsync())
        {
            try
            {
                stop.Token.ThrowIfCancellationRequested();
                var activeDetail = DirectMp4Downloader.IsDirectLink(job.Source) ? "正在下载" : "正在下载或合并视频";
                Update(job.Id, item => item with { Status = DownloadStatus.Preparing, Detail = "正在识别视频" });
                var result = await downloader.DownloadAsync(job.Source, job.Id,
                    title => Update(job.Id, item => item with
                    {
                        Title = CleanTitle(title), Status = DownloadStatus.Downloading, Detail = "正在下载"
                    }),
                    percent => Update(job.Id, item => item with
                    {
                        Status = DownloadStatus.Downloading,
                        Percent = Math.Max(item.Percent ?? 0, percent),
                        Detail = activeDetail
                    }),
                    stop.Token);
                Update(job.Id, item => item with
                {
                    Status = DownloadStatus.Completed, Percent = 100, Detail = null,
                    FilePath = result, CompletedAt = DateTimeOffset.UtcNow
                }, save: true);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                Fail(job.Id, "应用已关闭，请从网页重新发起下载。");
            }
            catch (DownloadException exception)
            {
                Fail(job.Id, exception.Message);
            }
            catch (UnauthorizedAccessException)
            {
                Fail(job.Id, "无法写入下载目录，请检查目录权限。");
            }
            catch (IOException)
            {
                Fail(job.Id, "文件保存失败，请检查下载目录和磁盘空间。");
            }
            catch (System.ComponentModel.Win32Exception)
            {
                Fail(job.Id, "视频工具无法启动，请检查 yt-dlp 和 FFmpeg。");
            }
            finally
            {
                lock (gate)
                    active.Remove(job.Source.AbsoluteUri);
            }
        }
    }

    private void Fail(Guid id, string detail) =>
        Update(id, item => item with { Status = DownloadStatus.Failed, Detail = detail }, save: true);

    private void Update(Guid id, Func<DownloadState, DownloadState> update, bool save = false)
    {
        lock (gate)
        {
            var previous = history[id];
            var next = update(previous);
            if (next == previous)
                return;
            history[id] = next;
            if (save)
            {
                try { SaveHistory(); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    history[id] = next with { Detail = $"{next.Detail} 任务记录保存失败。".Trim() };
                }
            }
        }
        Changed?.Invoke();
    }

    private Dictionary<Guid, DownloadState> LoadHistory()
    {
        if (!File.Exists(historyPath))
            return [];
        var saved = JsonSerializer.Deserialize<DownloadState[]>(File.ReadAllBytes(historyPath), Json) ?? [];
        return saved.ToDictionary(item => item.Id, item => item.Status is
            DownloadStatus.Queued or DownloadStatus.Preparing or DownloadStatus.Downloading
                ? item with { Status = DownloadStatus.Failed, Detail = "上次下载中断，请从网页重新发起。" }
                : item);
    }

    private void SaveHistory()
    {
        var temporary = historyPath + ".tmp";
        File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(history.Values, Json));
        File.Move(temporary, historyPath, overwrite: true);
    }

    private static string CleanTitle(string title) =>
        new(title.Trim().Where(c => !char.IsControl(c)).Take(200).ToArray());

    public async ValueTask DisposeAsync()
    {
        lock (gate)
        {
            stop.Cancel();
            jobs.Writer.TryComplete();
        }
        await worker.ConfigureAwait(false);
        stop.Dispose();
    }
}
