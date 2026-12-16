using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LuoDian.App;

internal sealed record SavePopUpdate(Version Version, string Tag, long Size, string Sha256);

internal sealed class SavePopUpdateService(string repository, string installDirectory)
{
    private const string PackageName = "SavePop-windows-x64.zip";
    private const long MaxPackageBytes = 128 * 1024 * 1024;
    private const long MaxMetadataBytes = 1024 * 1024;
    private const string HelperName = "apply-update.ps1";

    private static readonly string[] UpdateFiles =
    [
        "LuoDian.App.exe", "LuoDian.App.dll", "LuoDian.App.deps.json", "LuoDian.App.runtimeconfig.json",
        "LuoDian.Host.exe", "LuoDian.Host.dll", "LuoDian.Host.deps.json", "LuoDian.Host.runtimeconfig.json",
        "LuoDian.Core.dll", "LuoDian.Protocol.dll", HelperName
    ];

    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        UseCookies = false
    })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    public async Task<SavePopUpdate?> CheckAsync(Version currentVersion, CancellationToken cancellationToken)
    {
        if (!Regex.IsMatch(repository, @"\A[A-Za-z0-9][A-Za-z0-9-]*/[A-Za-z0-9][A-Za-z0-9._-]*\z"))
            return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"https://api.github.com/repos/{repository}/releases/latest");
            request.Headers.UserAgent.ParseAdd("SavePop");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return null;
            response.EnsureSuccessStatusCode();

            await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
            await using var metadata = new MemoryStream();
            await CopyBoundedAsync(input, metadata, MaxMetadataBytes, timeout.Token);
            metadata.Position = 0;
            using var json = await JsonDocument.ParseAsync(metadata, cancellationToken: timeout.Token);
            return FindUpdate(json.RootElement, currentVersion);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException("检查 GitHub 更新超时，请稍后重试。");
        }
        catch (HttpRequestException error)
        {
            throw new HttpRequestException("无法检查 GitHub 更新，请检查网络后重试。", error);
        }
    }

    public async Task<PreparedSavePopUpdate> PrepareAsync(SavePopUpdate update, CancellationToken cancellationToken)
    {
        var helper = Path.Combine(installDirectory, HelperName);
        if (!File.Exists(helper))
            throw new InvalidDataException("缺少 SavePop 更新程序，请从项目仓库重新安装完整版本。");

        string stage = Directory.CreateTempSubdirectory("SavePop-update-").FullName;
        PreparedSavePopUpdate? prepared = null;
        try
        {
            string package = Path.Combine(stage, PackageName);
            string payload = Directory.CreateDirectory(Path.Combine(stage, "payload")).FullName;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            await DownloadAsync(update, package, timeout.Token);
            await ExtractAsync(package, payload, update.Version, timeout.Token);
            File.Delete(package);
            File.Copy(helper, Path.Combine(stage, HelperName));
            prepared = new PreparedSavePopUpdate(installDirectory, stage, payload);
            return prepared;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException("下载或解包 SavePop 更新超时，请稍后重试。");
        }
        catch (HttpRequestException error)
        {
            throw new HttpRequestException("无法下载 GitHub 更新包，请检查网络后重试。", error);
        }
        finally
        {
            if (prepared is null)
                PreparedSavePopUpdate.TryRemoveStage(stage);
        }
    }

    internal SavePopUpdate? FindUpdate(JsonElement release, Version currentVersion)
    {
        if (release.ValueKind != JsonValueKind.Object ||
            !release.TryGetProperty("draft", out var draft) || draft.ValueKind != JsonValueKind.False ||
            !release.TryGetProperty("prerelease", out var prerelease) || prerelease.ValueKind != JsonValueKind.False ||
            ReadString(release, "tag_name") is not { } tag ||
            !Regex.IsMatch(tag, @"\Av[0-9]+\.[0-9]+(?:\.[0-9]+)?\z") ||
            !Version.TryParse(tag[1..], out var version) ||
            Normalize(version) <= Normalize(currentVersion) ||
            !release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var asset in assets.EnumerateArray())
        {
            if (ReadString(asset, "name") != PackageName || ReadString(asset, "state") != "uploaded" ||
                !string.Equals(ReadString(asset, "browser_download_url"), PackageUrl(tag).AbsoluteUri,
                    StringComparison.OrdinalIgnoreCase) ||
                ReadString(asset, "digest") is not { } digest ||
                !Regex.IsMatch(digest, @"\Asha256:[0-9A-Fa-f]{64}\z") ||
                !asset.TryGetProperty("size", out var bytes) || bytes.ValueKind != JsonValueKind.Number ||
                !bytes.TryGetInt64(out var size) || size is <= 0 or > MaxPackageBytes)
            {
                continue;
            }

            return new SavePopUpdate(Normalize(version), tag, size, digest["sha256:".Length..]);
        }

        return null;
    }

    private async Task DownloadAsync(SavePopUpdate update, string package, CancellationToken cancellationToken)
    {
        using var response = await OpenDownloadAsync(PackageUrl(update.Tag), cancellationToken);
        if (response.Content.Headers.ContentLength is { } length && length != update.Size)
            throw new InvalidDataException("更新包大小和 GitHub Releases 公布的大小不一致。");

        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var file = new FileStream(package, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (await CopyBoundedAsync(source, file, update.Size, cancellationToken) != update.Size)
            throw new InvalidDataException("更新包下载不完整。");

        file.Position = 0;
        var digest = await SHA256.HashDataAsync(file, cancellationToken);
        if (!CryptographicOperations.FixedTimeEquals(digest, Convert.FromHexString(update.Sha256)))
            throw new InvalidDataException("更新包的 SHA-256 校验失败，请稍后重试。");
    }

    private static async Task<HttpResponseMessage> OpenDownloadAsync(Uri uri, CancellationToken cancellationToken)
    {
        for (int redirect = 0; redirect <= 4; redirect++)
        {
            if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                uri.Host is not ("github.com" or "release-assets.githubusercontent.com" or
                    "objects.githubusercontent.com" or "github-releases.githubusercontent.com"))
            {
                throw new InvalidDataException("GitHub 更新包指向了未受信任的下载地址。");
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("SavePop");
            var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode == HttpStatusCode.OK)
                return response;

            using (response)
            {
                if (response.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or
                    HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect) ||
                    response.Headers.Location is not { } location)
                {
                    throw new HttpRequestException("GitHub 没有返回更新包。", null, response.StatusCode);
                }
                if (!Uri.TryCreate(uri, location, out var next))
                    throw new InvalidDataException("更新服务器返回的地址无效。");
                uri = next;
            }
        }

        throw new InvalidDataException("GitHub 更新包的重定向次数过多。");
    }

    private static async Task ExtractAsync(string package, string payload, Version version,
        CancellationToken cancellationToken)
    {
        using var zip = ZipFile.OpenRead(package);
        if (zip.Entries.Count > UpdateFiles.Length + 1)
            throw new InvalidDataException("SavePop 更新包包含的文件过多。");

        var allowed = new HashSet<string>(UpdateFiles, StringComparer.OrdinalIgnoreCase)
        {
            "register-edge.ps1"
        };
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            string path = entry.FullName;
            if (!allowed.Contains(path) || ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
            {
                throw new InvalidDataException("SavePop 更新包含有非法的文件路径。");
            }
            if (!entries.TryAdd(path, entry))
                throw new InvalidDataException("SavePop 更新包里存在重复文件。");
        }

        long remaining = MaxPackageBytes;
        foreach (string filename in UpdateFiles)
        {
            if (!entries.TryGetValue(filename, out var entry) || entry.Length <= 0 || entry.Length > remaining)
                throw new InvalidDataException("SavePop 更新包缺少必要文件或文件大小异常。");

            await using var source = entry.Open();
            await using var target = new FileStream(Path.Combine(payload, filename), FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous);
            if (await CopyBoundedAsync(source, target, entry.Length, cancellationToken) != entry.Length)
                throw new InvalidDataException("SavePop 更新包中的文件不完整。");
            remaining -= entry.Length;
        }

        try
        {
            var installedVersion = AssemblyName.GetAssemblyName(Path.Combine(payload, "LuoDian.App.dll")).Version;
            if (installedVersion is null || Normalize(installedVersion) != version)
                throw new InvalidDataException("更新包中的 SavePop 版本与 GitHub Releases 标注的版本不一致。");
        }
        catch (BadImageFormatException error)
        {
            throw new InvalidDataException("SavePop 更新包中的桌面程序格式无效。", error);
        }
    }

    private static async Task<long> CopyBoundedAsync(Stream input, Stream output, long limit,
        CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[64 * 1024];
        long written = 0;
        int count;
        while ((count = await input.ReadAsync(buffer.AsMemory(), cancellationToken)) != 0)
        {
            written += count;
            if (written > limit)
                throw new InvalidDataException("更新数据大小超出允许范围。");
            await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
        }
        return written;
    }

    private Uri PackageUrl(string tag) => new($"https://github.com/{repository}/releases/download/{tag}/{PackageName}");

    private static string? ReadString(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var prop) &&
        prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;

    private static Version Normalize(Version version) => new(version.Major, version.Minor, Math.Max(version.Build, 0));
}

internal sealed class PreparedSavePopUpdate(string installDirectory, string stage, string payload) : IDisposable
{
    private bool started;
    private bool disposed;

    public void Start(int parentPid)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (started)
            throw new InvalidOperationException("SavePop 更新程序已启动。");

        var executable = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var info = new ProcessStartInfo(executable)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            WorkingDirectory = stage
        };
        foreach (string arg in new[]
        {
            "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "RemoteSigned",
            "-File", Path.Combine(stage, "apply-update.ps1"),
            "-ParentPid", parentPid.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-InstallDirectory", installDirectory,
            "-StagingDirectory", payload
        })
        {
            info.ArgumentList.Add(arg);
        }

        using var process = Process.Start(info) ?? throw new InvalidOperationException("无法启动 SavePop 更新程序。");
        string ready = Path.Combine(payload, "ready");
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(8))
        {
            if (process.WaitForExit(50))
                throw new InvalidOperationException("SavePop 更新程序未能准备重启，当前版本仍可继续使用。");
            if (File.Exists(ready))
            {
                started = true;
                return;
            }
        }

        if (!process.HasExited)
        {
            try { process.Kill(); }
            catch (InvalidOperationException) { }
        }
        throw new InvalidOperationException("SavePop 更新程序准备超时，请重试。");
    }

    public void Dispose()
    {
        if (!started)
            TryRemoveStage(stage);
        disposed = true;
    }

    internal static void TryRemoveStage(string stage)
    {
        try { Directory.Delete(stage, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
