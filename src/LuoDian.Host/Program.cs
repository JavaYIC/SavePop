using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using LuoDian.Protocol;

namespace LuoDian.Host;

internal static class Program
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string AppPath = Path.Combine(AppContext.BaseDirectory, "LuoDian.App.exe");

    private static async Task<int> Main()
    {
        using var input = Console.OpenStandardInput();
        using var output = Console.OpenStandardOutput();
        Reply reply;
        try
        {
            byte[]? data = await BridgeFrames.ReadAsync(input);
            if (data is null)
            {
                return 0;
            }

            reply = await HandleAsync(data);
        }
        catch (JsonException)
        {
            reply = new Reply(false, "下载请求的格式有误。");
        }
        catch (InvalidDataException)
        {
            reply = new Reply(false, "下载请求的数据大小不正确。");
        }
        catch (OperationCanceledException)
        {
            reply = new Reply(false, "SavePop 响应超时，请打开桌面端后重试。");
        }
        catch (TimeoutException)
        {
            reply = new Reply(false, "无法连接 SavePop，请打开桌面端后重试。");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            reply = new Reply(false, "连接 SavePop 失败，请打开桌面端后重试。");
        }

        try
        {
            await BridgeFrames.WriteAsync(output, JsonSerializer.SerializeToUtf8Bytes(reply, Json));
            return 0;
        }
        catch (IOException)
        {
            return 1;
        }
    }

    private static async Task<Reply> HandleAsync(byte[] data)
    {
        var request = JsonSerializer.Deserialize<BridgeRequest>(data, Json);
        if (request?.Action == "ping")
        {
            return File.Exists(AppPath)
                ? new Reply(true)
                : new Reply(false, "找不到 SavePop 桌面端，请检查安装目录。");
        }

        if (request?.Action != "download" || BridgeFrames.ReadSource(request.Url) is null)
        {
            return new Reply(false, "请选择有效的 HTTP 或 HTTPS 视频地址。");
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await using NamedPipeClientStream pipe = await ConnectAsync(timeout.Token);
        // Both ends deserialize the same contract. Encoding again can expand query
        // separators into JSON escapes and push a valid request past the frame limit.
        await BridgeFrames.WriteAsync(pipe, data, timeout.Token);
        byte[]? response = await BridgeFrames.ReadAsync(pipe, timeout.Token);
        return response is not null && JsonSerializer.Deserialize<Reply>(response, Json) is { } reply
            ? reply
            : new Reply(false, "SavePop 未确认收到任务，请查看桌面下载列表。");
    }

    private static async Task<NamedPipeClientStream> ConnectAsync(CancellationToken cancellationToken)
    {
        var pipe = new NamedPipeClientStream(
            ".", BridgeFrames.PipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            try
            {
                await pipe.ConnectAsync(300, cancellationToken);
            }
            catch (TimeoutException)
            {
                if (!File.Exists(AppPath))
                {
                    throw new FileNotFoundException("The desktop app is missing.");
                }

                using var app = Process.Start(new ProcessStartInfo
                {
                    FileName = AppPath,
                    WorkingDirectory = AppContext.BaseDirectory,
                    UseShellExecute = true
                });
                await pipe.ConnectAsync(8_000, cancellationToken);
            }

            return pipe;
        }
        catch
        {
            await pipe.DisposeAsync();
            throw;
        }
    }

    private sealed record Reply(bool Ok, string? Error = null);
}
