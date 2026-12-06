using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using LuoDian.Core;

namespace LuoDian.App;

public partial class App : Application
{
    private Mutex? instanceMutex;
    private bool ownsMutex;
    private DownloadQueue? queue;
    private PipeServer? pipe;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            instanceMutex = new Mutex(false, @"Local\LuoDian.Desktop.v1");
            try
            {
                ownsMutex = instanceMutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                ownsMutex = true;
            }

            if (!ownsMutex)
            {
                Shutdown();
                return;
            }

            var data = DirectoryOverride("LUODIAN_DATA_DIR",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LuoDian"));
            var downloads = DirectoryOverride("LUODIAN_DOWNLOADS_DIR", Path.Combine(DownloadsFolder(), "LuoDian"));
            var tools = DirectoryOverride("LUODIAN_TOOLS_DIR", Path.Combine(AppContext.BaseDirectory, "tools"));
            Directory.CreateDirectory(data);
            Directory.CreateDirectory(downloads);

            queue = new DownloadQueue(data, downloads, tools);
            pipe = new PipeServer(queue);
            var window = new MainWindow(queue, downloads);
            MainWindow = window;
            window.Closed += OnWindowClosed;
            window.Show();
            ReportUpdateStartup();
        }
        catch (Exception ex)
        {
            MessageBox.Show("无法启动 SavePop。\n" + ex.Message, "SavePop", MessageBoxButton.OK, MessageBoxImage.Error);
            CloseApplication();
        }
    }

    private static void ReportUpdateStartup()
    {
        const string variable = "SAVEPOP_UPDATE_READY_FILE";
        string? marker = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrEmpty(marker))
            return;
        Environment.SetEnvironmentVariable(variable, null);
        try
        {
            string path = Path.GetFullPath(marker);
            var payload = Directory.GetParent(path);
            if (Path.GetFileName(path) != "app-ready" || payload?.Name != "payload" ||
                payload.Parent is not { } stage ||
                !stage.Name.StartsWith("SavePop-update-", StringComparison.Ordinal) ||
                !string.Equals(stage.Parent?.FullName,
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())),
                    StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            string temporary = path + ".tmp";
            using (var status = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(status))
            {
                writer.Write(typeof(App).Assembly.GetName().Version);
            }
            File.Move(temporary, path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException) { }
    }

    private static string DirectoryOverride(string name, string defaultPath)
    {
        var configured = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(configured) ? defaultPath : Path.GetFullPath(configured);
    }

    private static string DownloadsFolder()
    {
        var folder = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        var result = SHGetKnownFolderPath(in folder, 0, IntPtr.Zero, out var path);
        try
        {
            return result == 0 && Marshal.PtrToStringUni(path) is { Length: > 0 } known
                ? known
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        }
        finally
        {
            Marshal.FreeCoTaskMem(path);
        }
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid folder, uint flags, IntPtr token, out IntPtr path);

    private void OnWindowClosed(object? sender, EventArgs e) => CloseApplication();

    private async void CloseApplication()
    {
        try
        {
            if (pipe is not null)
            {
                await pipe.DisposeAsync();
            }
        }
        finally
        {
            try
            {
                if (queue is not null)
                {
                    await queue.DisposeAsync();
                }
            }
            finally
            {
                Shutdown();
            }
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (ownsMutex)
        {
            instanceMutex?.ReleaseMutex();
        }

        instanceMutex?.Dispose();
        base.OnExit(e);
    }
}
