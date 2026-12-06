using System.IO.Pipes;
using System.Text.Json;
using LuoDian.Protocol;

namespace LuoDian.Core;

public sealed class PipeServer : IAsyncDisposable
{
    private sealed record Request(string? Action, string? Url, string? Title);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly CancellationTokenSource stop = new();
    private readonly Task server;

    public PipeServer(DownloadQueue queue)
    {
        server = ServeAsync(queue);
    }

    private async Task ServeAsync(DownloadQueue queue)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(BridgeFrames.PipeName, PipeDirection.InOut,
                    1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(stop.Token).ConfigureAwait(false);
                using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                requestTimeout.CancelAfter(TimeSpan.FromSeconds(8));
                var bytes = await BridgeFrames.ReadAsync(pipe, requestTimeout.Token).ConfigureAwait(false);
                if (bytes is null)
                    continue;

                BridgeReply result;
                try
                {
                    var request = JsonSerializer.Deserialize<Request>(bytes, Json);
                    result = request switch
                    {
                        { Action: "ping" } => new(true),
                        { Action: "download", Url: { } url } =>
                            await queue.EnqueueAsync(new(url, request.Title), requestTimeout.Token).ConfigureAwait(false),
                        _ => new(false, "下载请求格式不正确。")
                    };
                }
                catch (JsonException)
                {
                    result = new(false, "无法读取下载请求。");
                }

                await BridgeFrames.WriteAsync(pipe, JsonSerializer.SerializeToUtf8Bytes(result, Json),
                    requestTimeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (OperationCanceledException) { }
            catch (IOException) when (!stop.IsCancellationRequested)
            {
                // A browser tab can disappear before the response is written.
                await Task.Delay(30).ConfigureAwait(false);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync().ConfigureAwait(false);
        await server.ConfigureAwait(false);
        stop.Dispose();
    }
}
