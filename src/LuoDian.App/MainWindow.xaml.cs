using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using LuoDian.Core;

namespace LuoDian.App;

public partial class MainWindow : Window
{
    private readonly DownloadQueue queue;
    private readonly string downloadsDirectory;
    private readonly ObservableCollection<DownloadRow> rows = [];
    private readonly Dictionary<Guid, DownloadRow> byId = [];
    private readonly ICollectionView view;
    private readonly SavePopUpdateService updateService;
    private readonly CancellationTokenSource windowLifetime = new();
    private readonly DispatcherTimer updateTimer = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromHours(1)
    };
    private readonly Version installedVersion;
    private string section = "All";
    private int refreshScheduled;
    private SavePopUpdate? availableUpdate;
    private bool checkingForUpdate;
    private bool preparingUpdate;
    private bool startingUpdater;
    private bool windowClosed;

    public MainWindow(DownloadQueue queue, string downloadsDirectory)
    {
        this.queue = queue;
        this.downloadsDirectory = downloadsDirectory;
        Assembly assembly = typeof(MainWindow).Assembly;
        string repository = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "SavePopRepository")?.Value ?? "";
        installedVersion = assembly.GetName().Version ?? new Version();
        updateService = new SavePopUpdateService(repository, AppContext.BaseDirectory);
        view = CollectionViewSource.GetDefaultView(rows);
        view.SortDescriptions.Add(new SortDescription(nameof(DownloadRow.SortTime), ListSortDirection.Descending));
        view.SortDescriptions.Add(new SortDescription(nameof(DownloadRow.Id), ListSortDirection.Descending));
        view.Filter = item => item is DownloadRow row && IsInSection(row);

        InitializeComponent();
        DownloadList.ItemsSource = view;
        FolderButton.ToolTip = downloadsDirectory;
        AllSection.IsChecked = true;
        queue.Changed += QueueChanged;
        Loaded += OnLoaded;
        updateTimer.Tick += OnUpdateTimerTick;
        RefreshRows();
    }

    private void QueueChanged()
    {
        if (Interlocked.Exchange(ref refreshScheduled, 1) != 0)
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            Interlocked.Exchange(ref refreshScheduled, 0);
            if (IsLoaded)
            {
                RefreshRows();
            }
        }));
    }

    private void RefreshRows()
    {
        var snapshot = queue.Snapshot();
        bool refreshOrder = false;
        foreach (var item in snapshot)
        {
            if (byId.TryGetValue(item.Id, out var row))
            {
                refreshOrder |= row.Update(item);
                continue;
            }

            row = new DownloadRow(item);
            byId.Add(item.Id, row);
            rows.Add(row);
        }

        if (byId.Count > snapshot.Count)
        {
            var retained = snapshot.Select(item => item.Id).ToHashSet();
            foreach (var id in byId.Keys.Where(id => !retained.Contains(id)).ToArray())
            {
                rows.Remove(byId[id]);
                byId.Remove(id);
            }
        }

        if (refreshOrder)
        {
            view.Refresh();
        }

        UpdateSection();
        RefreshUpdateButton(snapshot.Any(item => DownloadRow.IsWaitingOrRunning(item.Status)));
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        updateTimer.Start();
        await CheckForUpdateAsync();
    }

    private async void OnUpdateTimerTick(object? sender, EventArgs e) => await CheckForUpdateAsync();

    private async Task CheckForUpdateAsync()
    {
        if (checkingForUpdate || preparingUpdate || windowClosed)
            return;

        checkingForUpdate = true;
        try
        {
            var update = await updateService.CheckAsync(installedVersion, windowLifetime.Token);
            if (!windowClosed && !preparingUpdate)
            {
                availableUpdate = update;
                RefreshUpdateButton(HasActiveDownloads());
            }
        }
        catch (Exception error) when (IsUpdateError(error))
        {
            // Transient failures must not hide a release found on a previous check.
            Debug.WriteLine($"SavePop update check: {error.GetType().Name}");
        }
        finally
        {
            checkingForUpdate = false;
        }
    }

    private void RefreshUpdateButton(bool hasActiveDownloads)
    {
        UpdateButton.Visibility = availableUpdate is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateButton.IsEnabled = availableUpdate is not null && !preparingUpdate && !hasActiveDownloads;
        UpdateButton.Content = preparingUpdate ? "正在准备升级…" : "升级并重启";
        if (availableUpdate is { } update)
        {
            string version = update.Version.ToString(update.Version.Build == 0 ? 2 : 3);
            string hint = hasActiveDownloads
                ? $"当前有下载任务，完成后可升级到 {version}。"
                : $"升级到 SavePop {version}。";
            UpdateButton.ToolTip = hint;
            AutomationProperties.SetHelpText(UpdateButton, hint);
        }
    }

    private async void UpdateAndRestart(object sender, RoutedEventArgs e)
    {
        if (availableUpdate is not { } update || preparingUpdate || HasActiveDownloads())
            return;

        preparingUpdate = true;
        RefreshUpdateButton(hasActiveDownloads: false);
        try
        {
            using var prepared = await updateService.PrepareAsync(update, windowLifetime.Token);
            if (windowClosed)
                return;

            // Block new downloads only after the update is ready to install.
            if (!queue.TryBeginUpdate())
            {
                MessageBox.Show(this, "请等当前下载完成后再升级。", "升级 SavePop",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            startingUpdater = true;
            try
            {
                await Task.Run(() => prepared.Start(Environment.ProcessId));
            }
            catch
            {
                queue.EndUpdate();
                throw;
            }
            finally
            {
                startingUpdater = false;
            }

            Close();
            if (!windowClosed)
                queue.EndUpdate();
        }
        catch (Exception error) when (IsUpdateError(error))
        {
            if (!windowClosed)
            {
                string message = error switch
                {
                    InvalidDataException => "升级包校验未通过，请稍后重试。",
                    HttpRequestException or OperationCanceledException => "升级包下载未完成，请检查网络后重试。",
                    UnauthorizedAccessException => "无法写入升级文件，请检查安装目录的写入权限。",
                    _ => "无法准备升级，请稍后重试。"
                };
                MessageBox.Show(this, message, "升级 SavePop", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        finally
        {
            preparingUpdate = false;
            if (!windowClosed)
                RefreshUpdateButton(HasActiveDownloads());
        }
    }

    private static bool IsUpdateError(Exception error) => error is
        HttpRequestException or OperationCanceledException or InvalidDataException or IOException or
        UnauthorizedAccessException or InvalidOperationException or Win32Exception or JsonException;

    private bool HasActiveDownloads() =>
        queue.Snapshot().Any(item => DownloadRow.IsWaitingOrRunning(item.Status));

    private void SelectSection(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string selected })
        {
            return;
        }

        section = selected;
        view.Refresh();
        UpdateSection();
    }

    private bool IsInSection(DownloadRow row) => section switch
    {
        "Active" => row.IsActive,
        "Completed" => row.Status == DownloadStatus.Completed,
        _ => true
    };

    private void UpdateSection()
    {
        var (title, emptyTitle) = section switch
        {
            "Active" => ("进行中", "当前没有进行中的下载"),
            "Completed" => ("已完成", "还没有已完成的下载"),
            _ => ("全部下载", "还没有下载")
        };
        int count = rows.Count(IsInSection);
        SectionTitle.Text = title;
        SectionCount.Text = count > 0 ? $"{count} 项" : "";
        DownloadList.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyState.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyTitle.Text = emptyTitle;
        EmptyHint.Visibility = section == "All" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OpenDownloads(object sender, RoutedEventArgs e) => OpenFolder(downloadsDirectory);

    private void ShowFile(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string path })
        {
            return;
        }

        if (!File.Exists(path))
        {
            MessageBox.Show(this, "文件可能已被移动或删除。", "找不到文件", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
                Arguments = "/select,\"" + path + "\"",
                UseShellExecute = true
            });
        }
        catch (Win32Exception ex)
        {
            ShowOpenError(ex.Message);
        }
    }

    private void OpenFolder(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException)
        {
            ShowOpenError(ex.Message);
        }
    }

    private void ShowOpenError(string reason) =>
        MessageBox.Show(this, reason, "无法打开文件夹", MessageBoxButton.OK, MessageBoxImage.Information);

    private void Minimize(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void ToggleMaximize(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized)
        {
            SystemCommands.RestoreWindow(this);
        }
        else
        {
            SystemCommands.MaximizeWindow(this);
        }
    }

    private void CloseWindow(object sender, RoutedEventArgs e) => Close();

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        bool isMaximized = WindowState == WindowState.Maximized;
        MaximizeGlyph.Data = Geometry.Parse(isMaximized
            ? "M 0,2 L 6,2 L 6,8 L 0,8 Z M 2,2 L 2,0 L 8,0 L 8,6 L 6,6"
            : "M 0,0 L 8,0 L 8,8 L 0,8 Z");
        var label = isMaximized ? "还原窗口" : "最大化";
        MaximizeButton.ToolTip = label;
        AutomationProperties.SetName(MaximizeButton, label);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (startingUpdater)
        {
            e.Cancel = true;
        }
        else if (HasActiveDownloads())
        {
            e.Cancel = MessageBox.Show(
                this, "还有下载正在进行或等待中。关闭窗口会中断这些下载。", "关闭 SavePop",
                MessageBoxButton.OKCancel, MessageBoxImage.Question,
                MessageBoxResult.Cancel) != MessageBoxResult.OK;
        }

        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        windowClosed = true;
        updateTimer.Stop();
        windowLifetime.Cancel();
        windowLifetime.Dispose();
        queue.Changed -= QueueChanged;
        base.OnClosed(e);
    }
}
