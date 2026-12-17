using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using SavePop.Core;
using SavePop.Protocol;

static void Check(bool passed, string name)
{
    if (!passed) throw new InvalidOperationException(name);
    Console.WriteLine($"PASS {name}");
}

const string prefix = "https://example.invalid/movie.mp4?q=";
string longest = prefix.PadRight(BridgeFrames.MaxSourceLength, 'x');
Check(BridgeFrames.ReadSource(longest)?.AbsoluteUri == longest, "8192 character address");
Check(BridgeFrames.ReadSource(longest + "x") is null, "overlong address");
Check(BridgeFrames.ReadSource(prefix + "a&b#view")?.AbsoluteUri == prefix + "a&b", "fragment removed, query intact");
Check(new[] { null, "", "file:///movie.mp4", "https://user@example.invalid/", prefix + "\n" }
    .All(address => BridgeFrames.ReadSource(address) is null), "invalid address rejection");

using var stream = new MemoryStream();
var payload = Encoding.UTF8.GetBytes("视频");
await BridgeFrames.WriteAsync(stream, payload);
stream.Position = 0;
byte[]? decoded = await BridgeFrames.ReadAsync(stream);
Check(BinaryPrimitives.ReadInt32LittleEndian(stream.GetBuffer()) == payload.Length &&
    payload.SequenceEqual(decoded), "UTF-8 byte framing");
Check(await BridgeFrames.ReadAsync(stream) is null, "clean EOF");

var directory = Directory.CreateTempSubdirectory("savepop-bridge-checks-");
string pipeName = "savepop-check-" + Guid.NewGuid().ToString("N");
try
{
    await using var queue = new DownloadQueue(directory.FullName, directory.FullName, directory.FullName);
    await using var server = new PipeServer(queue, pipeName);
    Check(await SendAsync("""{"action":"ping"}"""), "isolated pipe ping");
    Check(!await SendAsync(null), "invalid frame rejected");
    Check(await SendAsync("""{"action":"ping"}"""), "listener remains available");
    Check(!await SendAsync("{"), "invalid JSON rejected");
    Check(!await SendAsync("""{"action":"download","url":"file:///movie.mp4"}"""), "invalid download rejected");
    Check(await SendAsync("""{"action":"ping"}""") && queue.Snapshot().Count == 0,
        "listener healthy, queue unchanged");
}
finally
{
    directory.Delete();
}

async Task<bool> SendAsync(string? message)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    await using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    await client.ConnectAsync(timeout.Token);
    if (message is null)
        await client.WriteAsync(new byte[sizeof(int)], timeout.Token);
    else
        await BridgeFrames.WriteAsync(client, Encoding.UTF8.GetBytes(message), timeout.Token);

    var response = await BridgeFrames.ReadAsync(client, timeout.Token);
    using var document = JsonDocument.Parse(response ?? throw new EndOfStreamException());
    return document.RootElement.GetProperty("ok").GetBoolean();
}
