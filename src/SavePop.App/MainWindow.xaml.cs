using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SavePop.Core;
using Microsoft.Win32;

namespace SavePop.App;

public partial class MainWindow : Window
{
    private static readonly int?[] VideoQualityLimits = [null, 1080, 720];
    private readonly DownloadQueue queue;
    private readonly SavePopSettingsStore settings;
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
    private string search = "";
    private readonly DispatcherTimer feedbackTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private int refreshScheduled;
    private SavePopUpdate? availableUpdate;
    private bool checkingForUpdate;
    private bool preparingUpdate;
    private bool startingUpdater;
    private bool windowClosed;
    private bool refreshingSettings;

    public MainWindow(DownloadQueue queue, SavePopSettingsStore settings)
    {
        this.queue = queue;
        this.settings = settings;
        Assembly assembly = typeof(MainWindow).Assembly;
        string repository = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "SavePopRepository")?.Value ?? "";
        installedVersion = assembly.GetName().Version ?? new Version();
        updateService = new SavePopUpdateService(repository, AppContext.BaseDirectory);
        view = CollectionViewSource.GetDefaultView(rows);
        view.SortDescriptions.Add(new SortDescription(nameof(DownloadRow.SortTime), ListSortDirection.Descending));
        view.SortDescriptions.Add(new SortDescription(nameof(DownloadRow.Id), ListSortDirection.Descending));
        view.Filter = item => item is DownloadRow row && IsInSection(row) && row.Matches(search);

        InitializeComponent();
        DownloadList.ItemsSource = view;
        InstalledVersionLabel.Text = $"当前版本 {FormatVersion(installedVersion)}";
        RefreshSettingsControls();
        AllSection.IsChecked = true;
        queue.Changed += QueueChanged;
        Loaded += OnLoaded;
        updateTimer.Tick += OnUpdateTimerTick;
        feedbackTimer.Tick += HideFeedback;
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
        bool countsChanged = snapshot.Count != rows.Count;
        int active = 0;
        int completed = 0;
        foreach (var item in snapshot)
        {
            if (DownloadRow.IsWaitingOrRunning(item.Status)) active++;
            if (item.Status == DownloadStatus.Completed) completed++;
            if (byId.TryGetValue(item.Id, out var row))
            {
                bool refilter = search.Length > 0 && item.Title != row.Title;
                refreshOrder |= row.Update(item);
                refreshOrder |= refilter;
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

        if (refreshOrder || countsChanged || AllCount.Text.Length == 0)
        {
            AllCount.Text = rows.Count.ToString();
            ActiveCount.Text = active.ToString();
            CompletedCount.Text = completed.ToString();
            UpdateSection();
            RefreshUpdateButton(active > 0);
        }
        UpdateStorageNotice();
    }

    private void UpdateStorageNotice()
    {
        var warnings = string.Join("  ", new[] { queue.HistoryWarning, settings.LoadWarning }
            .Where(text => !string.IsNullOrWhiteSpace(text)));
        if (StorageNotice.Text == warnings) return;
        StorageNotice.Text = warnings;
        StorageNotice.Visibility = warnings.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        if (DownloadPane.IsVisible)
            UrlBox.Focus();
        RefreshRows();
        if (!settings.Current.CheckUpdatesAutomatically)
            return;

        updateTimer.Start();
        await CheckForUpdateAsync();
    }

    private async void OnUpdateTimerTick(object? sender, EventArgs e)
    {
        if (settings.Current.CheckUpdatesAutomatically)
            await CheckForUpdateAsync();
    }

    private async void CheckForUpdates(object sender, RoutedEventArgs e) => await CheckForUpdateAsync();

    private async Task CheckForUpdateAsync()
    {
        if (checkingForUpdate || preparingUpdate || windowClosed)
            return;

        checkingForUpdate = true;
        CheckUpdatesButton.IsEnabled = false;
        UpdateCheckStatus.Text = "正在检查更新…";
        try
        {
            var update = await updateService.CheckAsync(installedVersion, windowLifetime.Token);
            if (!windowClosed && !preparingUpdate)
                SetAvailableUpdate(update);
        }
        catch (Exception error) when (IsUpdateError(error))
        {
            // Transient failures must not hide a release found on a previous check.
            Debug.WriteLine($"SavePop update check: {error.GetType().Name}");
            if (!windowClosed)
                UpdateCheckStatus.Text = "检查更新失败，请稍后重试。";
        }
        finally
        {
            checkingForUpdate = false;
            if (!windowClosed)
                CheckUpdatesButton.IsEnabled = !preparingUpdate;
        }
    }

    internal void SetAvailableUpdate(SavePopUpdate? update)
    {
        availableUpdate = update;
        UpdateCheckStatus.Text = update is null ? "没有发现可用更新。" : $"发现新版本 {FormatVersion(update.Version)}。";
        RefreshUpdateButton(HasActiveDownloads());
    }

    private void RefreshUpdateButton(bool hasActiveDownloads)
    {
        CheckUpdatesButton.IsEnabled = !checkingForUpdate && !preparingUpdate;
        UpdateButton.Visibility = availableUpdate is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateButton.IsEnabled = availableUpdate is not null && !preparingUpdate && !hasActiveDownloads;
        UpdateButton.Content = preparingUpdate ? "正在准备升级…" : "升级并重启";
        if (availableUpdate is { } update)
        {
            string version = FormatVersion(update.Version);
            string hint = hasActiveDownloads
                ? $"当前有下载任务，完成后可升级到 {version}。"
                : $"升级到 SavePop {version}。";
            UpdateButton.ToolTip = hint;
            AutomationProperties.SetHelpText(UpdateButton, hint);
        }
    }

    private static string FormatVersion(Version version) => version.ToString(version.Build <= 0 ? 2 : 3);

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
        HideFeedback();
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
        bool showSettings = section == "Settings";
        DownloadPane.Visibility = showSettings ? Visibility.Collapsed : Visibility.Visible;
        SearchPanel.Visibility = DownloadPane.Visibility;
        SettingsPane.Visibility = showSettings ? Visibility.Visible : Visibility.Collapsed;
        if (showSettings)
        {
            SectionTitle.Text = "设置";
            return;
        }

        var (title, emptyTitle) = section switch
        {
            "Active" => ("进行中", "当前没有进行中的下载"),
            "Completed" => ("已完成", "还没有已完成的下载"),
            _ => ("全部下载", "还没有下载")
        };
        int count = DownloadList.Items.Count;
        SectionTitle.Text = title;
        DownloadList.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyState.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyTitle.Text = search.Length > 0 ? "没有匹配的下载" : emptyTitle;
        EmptyHint.Text = search.Length > 0 ? "试试其他关键词，或按 Esc 清除搜索。" : "在 Edge 视频上点击「下载」，或在上方粘贴链接。";
        EmptyHint.Visibility = section == "All" || search.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AdjustLayout(object sender, SizeChangedEventArgs e)
    {
        bool compact = e.NewSize.Width < 850;
        NavigationColumn.Width = new GridLength(compact ? 170 : 202);
        Workspace.Margin = compact ? new Thickness(20, 36, 20, 12) : new Thickness(32, 42, 32, 18);
        SearchPanel.Width = compact ? 146 : 204;
        SectionTitle.FontSize = compact ? 25 : 29;
    }

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (ClearSearchButton is null) return;
        ClearSearchButton.Visibility = SearchBox.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        string next = SearchBox.Text.Trim();
        if (search == next) return;
        search = next;
        view.Refresh();
        UpdateSection();
    }

    private void ClearSearch(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private void HandleWindowKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && DownloadPane.IsVisible && SearchBox.Text.Length > 0 &&
            Keyboard.Modifiers == ModifierKeys.None)
        {
            SearchBox.Clear();
            e.Handled = true;
            return;
        }
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.L or Key.F)
        {
            if (!DownloadPane.IsVisible) AllSection.IsChecked = true;
            var field = e.Key == Key.F ? SearchBox : UrlBox;
            field.Focus();
            field.SelectAll();
            e.Handled = true;
            return;
        }
        if (e.Key != Key.V || Keyboard.Modifiers != ModifierKeys.Control ||
            Keyboard.FocusedElement is TextBoxBase or PasswordBox)
        {
            return;
        }

        if (!DownloadPane.IsVisible)
            AllSection.IsChecked = true;

        UrlBox.Focus();
        UrlBox.SelectAll();
        try { UrlBox.Paste(); }
        catch (ExternalException) { ShowDownloadFeedback("暂时无法读取剪贴板，请重试。", isError: true); }
        e.Handled = true;
    }

    private void DownloadUrlChanged(object sender, TextChangedEventArgs e)
    {
        if (DownloadFeedback is not null)
            HideFeedback();
    }

    private async void AddDownload(object sender, RoutedEventArgs e) => await AddDownloadAsync();

    private async void AddDownloadOnEnter(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;

        e.Handled = true;
        await AddDownloadAsync();
    }

    private async Task AddDownloadAsync()
    {
        if (!AddDownloadButton.IsEnabled || windowClosed)
            return;

        string address = UrlBox.Text.Trim();
        if (address.Length == 0)
        {
            ShowDownloadFeedback("请粘贴视频网址或直链。", isError: true);
            UrlBox.Focus();
            return;
        }

        AddDownloadButton.IsEnabled = false;
        AddDownloadButton.Content = "添加中…";
        try
        {
            var result = await queue.EnqueueAsync(new DownloadRequest(address), windowLifetime.Token);
            if (windowClosed)
                return;

            if (result.Ok)
            {
                if (UrlBox.Text.Trim() == address)
                    UrlBox.Clear();
                SearchBox.Clear();
                if (section == "Completed")
                    AllSection.IsChecked = true;
            }
            if (result.Ok ? UrlBox.Text.Length == 0 : UrlBox.Text.Trim() == address)
                ShowDownloadFeedback(result.Ok ? "已加入下载队列。" : result.Error ?? "无法添加此下载。", !result.Ok);
        }
        catch (OperationCanceledException) when (windowClosed) { }
        finally
        {
            if (!windowClosed)
            {
                AddDownloadButton.IsEnabled = true;
                AddDownloadButton.Content = "添加下载";
            }
        }
    }

    private async void CancelDownload(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: DownloadRow row })
            return;

        var id = row.Id;
        var result = await Task.Run(() => queue.Cancel(id));
        if (windowClosed) return;
        if (result.Ok)
            DownloadFeedback.Visibility = Visibility.Collapsed;
        else
            ShowDownloadFeedback(result.Error ?? "无法取消此下载。", isError: true);
    }

    private async void RetryDownload(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DownloadRow { CanRetry: true } row })
            await RetryDownloadAsync(row.Id);
    }

    private async void RetryWithYouTubeSignIn(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: DownloadRow { CanRetryWithYouTubeSignIn: true } row })
            return;

        const string warning = "请选择你自己的 YouTube 登录文件（Netscape 格式的 cookies.txt）。" +
            "持有此文件的人可能访问你的账号，请勿分享。\n\n" +
            "SavePop 仅为本次任务使用该文件，不会自动读取浏览器。继续选择文件吗？";
        if (MessageBox.Show(this, warning, "使用 YouTube 登录文件重试", MessageBoxButton.YesNo,
            MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        var picker = new OpenFileDialog
        {
            Title = "选择自己的 YouTube 登录文件",
            Filter = "Netscape 格式的 Cookie 文件 (*.txt)|*.txt",
            AddToRecent = false,
            RestoreDirectory = true,
            DereferenceLinks = false
        };
        try
        {
            if (picker.ShowDialog(this) == true && row.CanRetryWithYouTubeSignIn && !windowClosed)
                await RetryDownloadAsync(row.Id, picker.FileName);
        }
        catch (Exception error) when (error is ExternalException or IOException or UnauthorizedAccessException)
        {
            if (!windowClosed)
                ShowDownloadFeedback("无法使用该登录文件，请检查文件和读取权限。", isError: true);
        }
    }

    private async Task RetryDownloadAsync(Guid id, string? cookieFile = null)
    {
        try
        {
            var result = cookieFile is null
                ? await queue.RetryAsync(id, windowLifetime.Token)
                : await queue.RetryYouTubeAsync(id, cookieFile, windowLifetime.Token);
            if (windowClosed)
                return;

            if (result.Ok)
                DownloadFeedback.Visibility = Visibility.Collapsed;
            else
                ShowDownloadFeedback(result.Error ?? "无法重试此下载。", isError: true);
        }
        catch (OperationCanceledException) when (windowClosed) { }
    }

    private void ShowDownloadFeedback(string message, bool isError)
    {
        feedbackTimer.Stop();
        DownloadFeedback.Text = message;
        DownloadFeedback.Foreground = (Brush)FindResource(isError ? "Danger" : "Success");
        DownloadFeedback.Visibility = Visibility.Visible;
        if (!isError) feedbackTimer.Start();
    }

    private void HideFeedback(object? sender = null, EventArgs? e = null)
    {
        feedbackTimer.Stop();
        DownloadFeedback.Visibility = Visibility.Collapsed;
    }

    private void RefreshSettingsControls()
    {
        refreshingSettings = true;
        try
        {
            var current = settings.Current;
            var directory = current.DownloadsDirectory;
            DownloadsPathBox.Text = directory;
            DownloadsPathBox.ToolTip = directory;
            FolderButton.ToolTip = directory;
            ChooseDownloadsButton.IsEnabled = !settings.IsDownloadsDirectoryOverridden;
            ResetDownloadsButton.IsEnabled = !settings.IsDownloadsDirectoryOverridden &&
                !string.Equals(directory, settings.DefaultDownloadsDirectory, StringComparison.OrdinalIgnoreCase);
            DownloadsPathHint.Text = settings.IsDownloadsDirectoryOverridden
                ? "当前下载位置由启动配置指定。" : "更改后，新的下载任务会保存到此位置。";
            VideoQualityBox.SelectedIndex = Array.IndexOf(VideoQualityLimits, current.MaximumVideoHeight);
            DownloadConcurrencyBox.SelectedIndex = current.MaximumConcurrentDownloads - 1;
            AutoUpdateCheckBox.IsChecked = current.CheckUpdatesAutomatically;
        }
        finally
        {
            refreshingSettings = false;
        }
    }

    private bool SaveSettings(SavePopSettings next)
    {
        try
        {
            settings.Save(next);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            RefreshSettingsControls();
            MessageBox.Show(this, "无法保存设置，请检查所选文件夹和应用设置目录是否可以写入。",
                "保存设置失败", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        var current = settings.Current;
        queue.UpdatePreferences(new DownloadPreferences(current.DownloadsDirectory, current.MaximumVideoHeight,
            current.MaximumConcurrentDownloads));
        RefreshSettingsControls();
        UpdateStorageNotice();
        return true;
    }

    private void RevealDirectoryName(object sender, EventArgs e)
    {
        if (sender is TextBox field)
            field.Dispatcher.InvokeAsync(() =>
            {
                if (field.IsVisible && !field.IsKeyboardFocused)
                    field.ScrollToHorizontalOffset(field.ExtentWidth);
            }, DispatcherPriority.Loaded);
    }

    private void ChooseDownloadsFolder(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择下载文件夹" };
        var directory = settings.Current.DownloadsDirectory;
        if (Directory.Exists(directory))
            dialog.InitialDirectory = directory;

        if (dialog.ShowDialog(this) == true)
            SaveSettings(settings.Current with { DownloadsDirectory = dialog.FolderName });
    }

    private void ResetDownloadsFolder(object sender, RoutedEventArgs e) =>
        SaveSettings(settings.Current with { DownloadsDirectory = settings.DefaultDownloadsDirectory });

    private void ChangeVideoQuality(object sender, SelectionChangedEventArgs e)
    {
        if (!refreshingSettings && IsLoaded && VideoQualityBox.SelectedIndex >= 0)
            SaveSettings(settings.Current with { MaximumVideoHeight = VideoQualityLimits[VideoQualityBox.SelectedIndex] });
    }

    private void ChangeDownloadConcurrency(object sender, SelectionChangedEventArgs e)
    {
        if (!refreshingSettings && IsLoaded && DownloadConcurrencyBox.SelectedIndex >= 0)
            SaveSettings(settings.Current with { MaximumConcurrentDownloads = DownloadConcurrencyBox.SelectedIndex + 1 });
    }

    private async void ChangeAutomaticUpdateCheck(object sender, RoutedEventArgs e)
    {
        if (refreshingSettings || !IsLoaded)
            return;

        bool enabled = AutoUpdateCheckBox.IsChecked == true;
        if (!SaveSettings(settings.Current with { CheckUpdatesAutomatically = enabled }))
            return;

        if (enabled)
        {
            updateTimer.Start();
            await CheckForUpdateAsync();
        }
        else
        {
            updateTimer.Stop();
        }
    }

    private void OpenDownloads(object sender, RoutedEventArgs e) => OpenFolder(settings.Current.DownloadsDirectory);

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
        else if (!queue.TryBeginClose(interruptActiveDownloads: false))
        {
            e.Cancel = MessageBox.Show(
                this, "还有下载正在进行或等待中。关闭窗口会中断这些下载。", "关闭 SavePop",
                MessageBoxButton.OKCancel, MessageBoxImage.Question,
                MessageBoxResult.Cancel) != MessageBoxResult.OK;
            if (!e.Cancel)
                e.Cancel = !queue.TryBeginClose(interruptActiveDownloads: true);
        }

        base.OnClosing(e);
        if (e.Cancel)
            queue.EndClose();
    }

    protected override void OnClosed(EventArgs e)
    {
        windowClosed = true;
        feedbackTimer.Stop();
        feedbackTimer.Tick -= HideFeedback;
        updateTimer.Stop();
        windowLifetime.Cancel();
        windowLifetime.Dispose();
        queue.Changed -= QueueChanged;
        base.OnClosed(e);
    }
}
