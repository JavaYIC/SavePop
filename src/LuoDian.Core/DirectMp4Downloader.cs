using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using Microsoft.Win32.SafeHandles;

namespace LuoDian.Core;

internal static class DirectMp4Downloader
{
    private const int MaximumRanges = 8;
    private const int MinimumRangeSize = 256 * 1024;
    private const int BufferSize = 128 * 1024;
    private const int HeaderSize = 16;
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(15);
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(10),
        MaxConnectionsPerServer = MaximumRanges,
        MaxAutomaticRedirections = 8,
        UseCookies = false
    })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    public static bool IsDirectLink(Uri source) =>
        source.IsAbsoluteUri && source.Scheme is ("http" or "https") &&
        source.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase);

    public static async Task<string?> TryDownloadAsync(Uri source, string work,
        Action<string> updateTitle, Action<double> updateProgress, CancellationToken token)
    {
        return IsDirectLink(source)
            ? await TryTransferAsync(new(source, MaximumRanges), work, updateTitle, updateProgress, token)
            : null;
    }

    internal static Task<string?> TryDownloadTrackAsync(Uri source, Uri referer, string? userAgent,
        string work, string fileName, int ranges, Action<double> updateProgress, CancellationToken token) =>
        TryTransferAsync(new(source, ranges, fileName, referer, userAgent), work, _ => { }, updateProgress, token);

    private static async Task<string?> TryTransferAsync(MediaSource source, string work,
        Action<string> updateTitle, Action<double> updateProgress, CancellationToken token)
    {
        ParallelSource? parallel = null;
        using (var probe = await SendAsync(source, source.Url, new RangeHeaderValue(0, 0), null, token))
        {
            if (probe.StatusCode == HttpStatusCode.OK)
                return await SaveWholeAsync(probe, source, work, updateTitle, updateProgress, token);

            if (probe.StatusCode == HttpStatusCode.PartialContent)
            {
                if (!CouldBeMedia(probe))
                    return null;

                var size = probe.Content.Headers.ContentRange?.Length;
                if (size is >= 2 * MinimumRangeSize && MatchesRange(probe, 0, 0, size.Value) &&
                    GetValidator(probe) is { } validator && await CheckProbeByteAsync(probe, token))
                {
                    parallel = new ParallelSource(source, probe.RequestMessage?.RequestUri ?? source.Url,
                        size.Value, validator, source.FileName ?? GetFileName(probe, source.Url));
                }
            }
            else if (probe.StatusCode is not (HttpStatusCode.BadRequest or
                                                  HttpStatusCode.RequestedRangeNotSatisfiable))
            {
                throw UnexpectedStatus(probe);
            }
        }

        if (parallel is not null)
        {
            string staging = Path.Combine(work, parallel.FileName + ".part");
            updateTitle(Path.GetFileNameWithoutExtension(parallel.FileName));
            if (await TrySaveRangesAsync(parallel, staging, updateProgress, token))
            {
                token.ThrowIfCancellationRequested();
                string result = Path.Combine(work, parallel.FileName);
                File.Move(staging, result);
                return result;
            }

            File.Delete(staging);
        }

        using var whole = await SendAsync(source, source.Url, null, null, token);
        if (whole.StatusCode != HttpStatusCode.OK)
            throw UnexpectedStatus(whole);
        return await SaveWholeAsync(whole, source, work, updateTitle, updateProgress, token);
    }

    private static async Task<HttpResponseMessage> SendAsync(MediaSource source, Uri url,
        RangeHeaderValue? range, RangeConditionHeaderValue? validator, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
        request.Headers.Referrer = source.Referer;
        if (source.UserAgent is { Length: > 0 } userAgent)
            request.Headers.UserAgent.TryParseAdd(userAgent);
        request.Headers.Range = range;
        request.Headers.IfRange = validator;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(IdleTimeout);
        try
        {
            return await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new DownloadException("直链服务器响应超时。");
        }
        catch (HttpRequestException)
        {
            token.ThrowIfCancellationRequested();
            throw new DownloadException("无法连接直链服务器。");
        }
    }

    private static async Task<bool> CheckProbeByteAsync(HttpResponseMessage probe, CancellationToken token)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            using var body = await OpenBodyAsync(probe, token);
            var bytes = new byte[2];
            return await ReadBodyAsync(body, bytes, timeout, token) == 1 &&
                   await ReadBodyAsync(body, bytes, timeout, token) == 0;
        }
        catch (DownloadException)
        {
            return false;
        }
    }

    private static async Task<bool> TrySaveRangesAsync(ParallelSource source, string staging,
        Action<double> updateProgress, CancellationToken token)
    {
        int count = (int)Math.Min(source.Media.Ranges, source.Length / MinimumRangeSize);
        long span = source.Length / count;
        using var output = File.OpenHandle(staging, FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.None, FileOptions.Asynchronous | FileOptions.RandomAccess);
        using var siblings = CancellationTokenSource.CreateLinkedTokenSource(token);
        var progress = new TransferProgress(source.Length, updateProgress);
        var tasks = new Task[count];
        for (int index = 0; index < count; index++)
        {
            long start = index * span;
            long end = index == count - 1 ? source.Length - 1 : start + span - 1;
            tasks[index] = SaveRangeAsync(source, output, start, end, progress, siblings);
        }

        var all = Task.WhenAll(tasks);
        try
        {
            await all;
        }
        catch
        {
            token.ThrowIfCancellationRequested();
            // A local write error must reach the queue instead of triggering a second transfer.
            var localFailure = all.Exception?.Flatten().InnerExceptions
                .FirstOrDefault(error => error is not DownloadException);
            if (localFailure is not null)
                ExceptionDispatchInfo.Throw(localFailure);
            return false;
        }

        var header = new byte[HeaderSize];
        return RandomAccess.GetLength(output) == source.Length &&
            await RandomAccess.ReadAsync(output, header, 0, token) == header.Length &&
            HasMp4Header(header, source.Length);
    }

    private static async Task SaveRangeAsync(ParallelSource source, SafeFileHandle output,
        long start, long end, TransferProgress progress, CancellationTokenSource siblings)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        var token = siblings.Token;
        try
        {
            using var response = await SendAsync(source.Media, source.Url, new RangeHeaderValue(start, end),
                source.Validator, token);
            if (!MatchesRange(response, start, end, source.Length) || !CouldBeMedia(response) ||
                response.RequestMessage?.RequestUri != source.Url ||
                !MatchesValidator(response, source.Validator))
            {
                throw new DownloadException("服务器返回了无效的 MP4 分段。");
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            using var body = await OpenBodyAsync(response, token);
            long position = start;
            while (position <= end)
            {
                int limit = (int)Math.Min(BufferSize, end - position + 1);
                int read = await ReadBodyAsync(body, buffer.AsMemory(0, limit), timeout, token);
                if (read == 0)
                    throw new DownloadException("MP4 分段提前结束。");
                await RandomAccess.WriteAsync(output, buffer.AsMemory(0, read), position, token);
                position += read;
                progress.Add(read);
            }

            if (await ReadBodyAsync(body, buffer.AsMemory(0, 1), timeout, token) != 0)
                throw new DownloadException("MP4 分段长度不正确。");
        }
        catch
        {
            siblings.Cancel();
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<string?> SaveWholeAsync(HttpResponseMessage response, MediaSource source,
        string work, Action<string> updateTitle, Action<double> updateProgress, CancellationToken token)
    {
        if (!CouldBeMedia(response))
            return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var body = await OpenBodyAsync(response, token);
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            int headerLength = 0;
            while (headerLength < HeaderSize)
            {
                int read = await ReadBodyAsync(body,
                    buffer.AsMemory(headerLength, HeaderSize - headerLength), timeout, token);
                if (read == 0)
                    return null;
                headerLength += read;
            }
            long? length = response.Content.Headers.ContentLength;
            if (!HasMp4Header(buffer.AsSpan(0, HeaderSize), length))
                return null;

            string fileName = source.FileName ?? GetFileName(response, source.Url);
            updateTitle(Path.GetFileNameWithoutExtension(fileName));
            string path = Path.Combine(work, fileName);
            var progress = new TransferProgress(length, updateProgress);
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, bufferSize: BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            long written = HeaderSize;
            await output.WriteAsync(buffer.AsMemory(0, HeaderSize), token);
            progress.Add(HeaderSize);
            int next;
            while ((next = await ReadBodyAsync(body, buffer.AsMemory(0, BufferSize), timeout, token)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, next), token);
                written += next;
                progress.Add(next);
            }

            if (length is not null && written != length)
                throw new DownloadException("MP4 文件的实际长度和服务器声明的不一致。");
            return path;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<Stream> OpenBodyAsync(HttpResponseMessage response, CancellationToken token)
    {
        try
        {
            return await response.Content.ReadAsStreamAsync(token);
        }
        catch (Exception error) when (error is IOException or HttpRequestException)
        {
            throw new DownloadException("无法读取直链服务器返回的视频。");
        }
    }

    private static async ValueTask<int> ReadBodyAsync(Stream body, Memory<byte> bytes,
        CancellationTokenSource timeout, CancellationToken token)
    {
        timeout.CancelAfter(IdleTimeout);
        try
        {
            return await body.ReadAsync(bytes, timeout.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new DownloadException("直链服务器长时间没有发送数据。");
        }
        catch (Exception error) when (error is IOException or HttpRequestException)
        {
            token.ThrowIfCancellationRequested();
            throw new DownloadException("接收 MP4 文件时，服务器连接中断。");
        }
        finally
        {
            timeout.CancelAfter(Timeout.InfiniteTimeSpan);
        }
    }

    private static bool MatchesRange(HttpResponseMessage response, long start, long end, long total)
    {
        var range = response.Content.Headers.ContentRange;
        var length = response.Content.Headers.ContentLength;
        return response.StatusCode == HttpStatusCode.PartialContent &&
               range is not null && range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) &&
               range.From == start && range.To == end && range.Length == total &&
               (length is null || length == end - start + 1);
    }

    private static RangeConditionHeaderValue? GetValidator(HttpResponseMessage response)
    {
        if (response.Headers.ETag is { } etag)
            return etag.IsWeak ? null : new RangeConditionHeaderValue(etag);

        // RFC 9110 §8.8.2.2 permits this date to act as a strong validator.
        if (response.Content.Headers.LastModified is { } modified &&
            response.Headers.Date is { } date && date - modified >= TimeSpan.FromMinutes(1))
        {
            return new RangeConditionHeaderValue(modified);
        }
        return null;
    }

    private static bool MatchesValidator(HttpResponseMessage response, RangeConditionHeaderValue validator) =>
        validator.EntityTag is { } tag
            ? tag.Equals(response.Headers.ETag)
            : response.Content.Headers.LastModified == validator.Date;

    private static bool CouldBeMedia(HttpResponseMessage response)
    {
        var headers = response.Content.Headers;
        string mediaType = headers.ContentType?.MediaType ?? "";
        return headers.ContentEncoding.All(value => value.Equals("identity", StringComparison.OrdinalIgnoreCase)) &&
               !mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) &&
               !mediaType.Contains("json", StringComparison.OrdinalIgnoreCase) &&
               !mediaType.Contains("xml", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasMp4Header(ReadOnlySpan<byte> header, long? length)
    {
        // ISO Base Media File Format starts with a file type box. Do not publish HTML error bodies.
        if (!header[4..8].SequenceEqual("ftyp"u8))
            return false;
        ulong boxLength = BinaryPrimitives.ReadUInt32BigEndian(header[..4]);
        ulong minimum = HeaderSize;
        if (boxLength == 1)
        {
            boxLength = BinaryPrimitives.ReadUInt64BigEndian(header[8..16]);
            minimum += sizeof(ulong);
        }
        return boxLength >= minimum && (length is null || boxLength <= (ulong)length.Value);
    }

    private static string GetFileName(HttpResponseMessage response, Uri source)
    {
        var disposition = response.Content.Headers.ContentDisposition;
        string candidate = disposition?.FileNameStar ?? disposition?.FileName ??
            Uri.UnescapeDataString(Path.GetFileName((response.RequestMessage?.RequestUri ?? source).AbsolutePath));
        string stem = Path.GetFileNameWithoutExtension(Path.GetFileName(candidate.Replace('\\', '/').Trim('"')));
        return GetMp4FileName(stem);
    }

    internal static string GetMp4FileName(string stem)
    {
        var invalid = Path.GetInvalidFileNameChars();
        stem = new string(stem.Select(ch => char.IsControl(ch) || invalid.Contains(ch) ? '_' : ch)
            .Take(112).ToArray()).Trim(' ', '.');
        string device = stem.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (device is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (device.Length == 4 && (device.StartsWith("COM", StringComparison.Ordinal) ||
              device.StartsWith("LPT", StringComparison.Ordinal)) && "123456789¹²³".Contains(device[3])))
        {
            stem = "_" + stem;
        }

        return (stem.Length == 0 ? "视频" : stem) + ".mp4";
    }

    private static DownloadException UnexpectedStatus(HttpResponseMessage response) =>
        new($"直链服务器没有返回完整的视频（HTTP {(int)response.StatusCode}）。");

    private sealed record MediaSource(Uri Url, int Ranges, string? FileName = null, Uri? Referer = null,
        string? UserAgent = null);

    private sealed record ParallelSource(MediaSource Media, Uri Url, long Length,
        RangeConditionHeaderValue Validator, string FileName);

    private sealed class TransferProgress(long? length, Action<double> notify)
    {
        private readonly object gate = new();
        private long received;
        private long lastReport = Stopwatch.GetTimestamp();

        public void Add(int bytes)
        {
            if (length is not > 0)
                return;

            lock (gate)
            {
                received += bytes;
                long now = Stopwatch.GetTimestamp();
                if (Stopwatch.GetElapsedTime(lastReport, now) < TimeSpan.FromMilliseconds(200))
                    return;
                lastReport = now;
                notify(Math.Min(99, 100.0 * received / length.Value));
            }
        }
    }
}
