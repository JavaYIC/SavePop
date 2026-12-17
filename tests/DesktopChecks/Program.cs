using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using SavePop.App;
using SavePop.Core;

internal static class DesktopChecks
{
    // Pumping WPF's dispatcher also invokes App.OnStartup. Load the real theme without
    // opening user history, claiming the desktop mutex or starting a second pipe server.
    private static Application CreateTestApplication()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        using var stream = typeof(DesktopChecks).Assembly.GetManifestResourceStream("SavePop.App.xaml")
            ?? throw new InvalidOperationException("Missing desktop theme.");
        var root = XElement.Load(stream);
        var resources = root.Element(root.Name.Namespace + "Application.Resources")
            ?? throw new InvalidOperationException("Missing application resources.");
        var dictionary = new XElement(root.Name.Namespace + "ResourceDictionary",
            root.Attributes().Where(attribute => attribute.IsNamespaceDeclaration), resources.Elements());
        app.Resources = (ResourceDictionary)XamlReader.Parse(dictionary.ToString());
        return app;
    }

    [STAThread]
    private static void Main(string[] args)
    {
        var root = args.Length == 0 ? Path.GetTempPath() : Path.GetFullPath(args[0]);
        var run = Directory.CreateDirectory(Path.Combine(root, $"desktop-{Guid.NewGuid():N}")).FullName;
        Console.WriteLine(run);
        var app = CreateTestApplication();
        // The harness pumps the dispatcher manually instead of entering Application.Run.
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(app.Dispatcher));
        string media = Path.Combine(run, "media");
        string path = Path.Combine(run, "settings.json");
        File.WriteAllText(path, "{");
        var store = new SavePopSettingsStore(run, media);
        Check(store.LoadWarning != null && !store.Current.CheckUpdatesAutomatically, "damaged settings warning");
        store.Save(new(Path.Combine(run, "custom"), CheckUpdatesAutomatically: false));
        Check(File.ReadAllText(Directory.GetFiles(run, "settings.json.*.bak").Single()) == "{", "settings preserved");
        var time = DateTimeOffset.UtcNow.AddHours(-2);
        var first = new DownloadState(Guid.NewGuid(), "https://www.bilibili.com/video/BV1234567890",
            "城市漫游 · 雨后的上海", DownloadStatus.Completed, 100, null, Path.Combine(media, "clip.mp4"), time, time.AddHours(1));
        var second = first with
        {
            Id = Guid.NewGuid(),
            Title = "Tokyo after dark   /   4K 60 FPS",
            Url = "https://www.youtube.com/watch",
            CreatedAt = time.AddMinutes(5),
            CompletedAt = time.AddMinutes(25)
        };
        var failed = new DownloadState(Guid.NewGuid(), "https://example.org/film.mp4",
            "极光之旅 · Iceland", DownloadStatus.Failed, null, "服务器没有响应，请稍后重试。", null,
            time.AddMinutes(42), RetryUrl: "https://example.org/film.mp4");
        File.WriteAllBytes(Path.Combine(run, "downloads.json"), JsonSerializer.SerializeToUtf8Bytes(
            new[] { second, failed, first }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var queue = new DownloadQueue(run, store.Current.DownloadsDirectory, run);
        var window = new MainWindow(queue, store)
        {
            Left = -20000,
            Top = -20000,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            ShowActivated = false
        };
        T Get<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        var list = Get<ListBox>("DownloadList");
        var add = Get<Button>("AddDownloadButton");
        var url = Get<TextBox>("UrlBox");
        var search = Get<TextBox>("SearchBox");
        var upgrade = Get<Button>("UpdateButton");
        var feedback = Get<TextBlock>("DownloadFeedback");
        var settings = Get<RadioButton>("SettingsSectionButton");
        var all = Get<RadioButton>("AllSection");
        Button ActionFor(Guid id, string label)
        {
            var row = list.Items.Cast<DownloadRow>().Single(r => r.Id == id);
            list.ScrollIntoView(row);
            window.UpdateLayout();
            var item = list.ItemContainerGenerator.ContainerFromItem(row);
            return Children(item).OfType<Button>().Single(button => AutomationProperties.GetName(button) == label);
        }
        try
        {
            window.Show();
            Wait(() => window.IsLoaded && list.Items.Count == 3, "window initialized");
            var patch = CheckReleaseSelection(window, upgrade);
            Check(((DownloadRow)list.Items[0]).Id == first.Id, "newest completion first");
            Check(ActionFor(first.Id, "在文件夹中显示").IsVisible, "completed file action");
            Check(ActionFor(failed.Id, "重试下载").IsVisible, "recoverable failure action");
            const string signInAction = "使用 YouTube 登录文件重试";
            Check(!ActionFor(failed.Id, signInAction).IsVisible, "ordinary failure hides YouTube sign-in");
            foreach (var (width, height) in new[] { (700, 460), (1024, 670), (1440, 900) })
            {
                window.Width = width;
                window.Height = height;
                window.UpdateLayout();
                Check(new FrameworkElement[] { url, search, add, Get<Button>("FolderButton") }
                    .All(control => Fits(control, window)), $"download layout {width}");
                Render(window, Path.Combine(run, $"library-{width}.png"));
                window.SetAvailableUpdate(patch);
                window.UpdateLayout();
                var title = Get<TextBlock>("SectionTitle");
                Check(Fits(upgrade, window) && Fits(search, window) && title.ActualWidth >= title.DesiredSize.Width &&
                    search.TranslatePoint(new Point(search.ActualWidth, 0), window).X <=
                    upgrade.TranslatePoint(new Point(), window).X, $"update button fits next to search {width}");
                Render(window, Path.Combine(run, $"update-{width}.png"));
                settings.IsChecked = true;
                window.UpdateLayout();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                var folder = Get<TextBox>("DownloadsPathBox");
                Check(folder.ExtentWidth <= folder.ViewportWidth + 1 ||
                    folder.HorizontalOffset + folder.ViewportWidth >= folder.ExtentWidth - 1, $"directory name visible {width}");
                Check(!list.IsVisible && !search.IsVisible && Fits(upgrade, window) && Fits(Get<ComboBox>("VideoQualityBox"), window) &&
                    Fits(Get<ComboBox>("DownloadConcurrencyBox"), window), $"settings layout {width}");
                Render(window, Path.Combine(run, $"settings-{width}.png"));
                window.SetAvailableUpdate(null);
                all.IsChecked = true;
            }
            // Exercise the same recycled template without opening a file picker or reading a session.
            var previousSize = new Size(window.Width, window.Height);
            window.Width = 700;
            window.Height = 460;
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            var retryRow = list.Items.Cast<DownloadRow>().Single(row => row.Id == failed.Id);
            var signIn = failed with
            {
                Url = "https://www.youtube.com/watch",
                RetryUrl = "https://www.youtube.com/watch?v=abcdefghijk",
                Detail = "YouTube 要求登录或验证。可在网页完成验证后选择登录重试。",
                CanRetry = true,
                RequiresYouTubeSignIn = true
            };
            retryRow.Update(signIn);
            var login = ActionFor(failed.Id, signInAction);
            var retry = ActionFor(failed.Id, "重试下载");
            Check(Fits(login, window) && Fits(retry, window) && login.IsEnabled && retry.IsEnabled &&
                retry.TranslatePoint(new Point(0, retry.ActualHeight), window).Y <= login.TranslatePoint(new Point(), window).Y,
                "YouTube sign-in and ordinary retry fit at minimum width");
            Render(window, Path.Combine(run, "youtube-sign-in-700.png"));
            retryRow.Update(signIn with { CanRetry = false });
            Check(!ActionFor(failed.Id, signInAction).IsVisible, "non-retryable failure hides YouTube sign-in");
            retryRow.Update(signIn with { Status = DownloadStatus.Canceled });
            Check(!ActionFor(failed.Id, signInAction).IsVisible && ActionFor(failed.Id, "重试下载").IsVisible,
                "canceled task only offers ordinary retry");
            retryRow.Update(failed with { CanRetry = true });
            window.Width = previousSize.Width;
            window.Height = previousSize.Height;
            settings.IsChecked = true;
            Get<ComboBox>("VideoQualityBox").IsDropDownOpen = true;
            window.UpdateLayout();
            Check(Get<ComboBox>("VideoQualityBox").IsDropDownOpen, "quality menu opens");
            Get<ComboBox>("VideoQualityBox").IsDropDownOpen = false;
            Get<ComboBox>("VideoQualityBox").SelectedIndex = 2;
            Get<ComboBox>("DownloadConcurrencyBox").SelectedIndex = 1;
            Click(Get<Button>("ResetDownloadsButton"));
            Check(new SavePopSettingsStore(run, media).Current == new SavePopSettings(media, 720, false, 2),
                "folder reset, quality and concurrency persist");
            Get<RadioButton>("CompletedSection").IsChecked = true;
            Check(list.Items.Count == 2, "completed filter");
            search.Text = "TOKYO";
            Check(list.Items.Count == 1 && ((DownloadRow)list.Items[0]).Id == second.Id, "case-insensitive title search");
            search.Text = "bilibili";
            Check(list.Items.Count == 1 && ((DownloadRow)list.Items[0]).Id == first.Id, "source search");
            search.Text = "找不到的标题";
            Check(!list.IsVisible && Get<StackPanel>("EmptyState").IsVisible, "empty search");
            Click(Get<Button>("ClearSearchButton"));
            Check(list.Items.Count == 2, "clear search");
            Get<RadioButton>("ActiveSection").IsChecked = true;
            Check(list.Items.Count == 0 && !list.IsVisible, "empty active section");
            Render(window, Path.Combine(run, "empty.png"));
            url.Text = "file:///test.mp4";
            Click(add);
            Check(feedback.IsVisible && queue.Snapshot().Count == 3, "invalid URL shown without enqueue");
            window.SetAvailableUpdate(patch);
            url.Text = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/waiting.mp4";
            url.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(url)!, 0, Key.Enter)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Wait(() => add.IsEnabled && list.Items.Count == 1 && url.Text == "", "Enter adds a job");
            Check(upgrade.IsVisible && !upgrade.IsEnabled, "running download disables restart");
            var active = (DownloadRow)list.Items[0];
            Click(ActionFor(active.Id, "取消下载"));
            Wait(() => list.Items.Count == 0, "cancel removes job from active view");
            Check(upgrade.IsVisible && upgrade.IsEnabled, "empty queue re-enables restart");
            all.IsChecked = true;
            Click(ActionFor(active.Id, "重试下载"));
            Wait(() => active.IsActive && list.Items.Count == 4, "retry same ID");
            Click(ActionFor(active.Id, "取消下载"));
            Wait(() => active.Status == DownloadStatus.Canceled, "cancel retry");
        }
        finally
        {
            queue.DisposeAsync().AsTask().GetAwaiter().GetResult();
            window.Close();
        }
        CheckLongHistory(run, media, first);
    }

    private static SavePopUpdate CheckReleaseSelection(MainWindow window, Button button)
    {
        Check(button.Visibility == Visibility.Collapsed, "update hidden before a release is found");
        var desktopAssembly = typeof(MainWindow).Assembly;
        Check(desktopAssembly.GetName().Name == "SavePop", "desktop app builds as SavePop.exe");
        string repository = desktopAssembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(attribute => attribute.Key == "SavePopRepository").Value!;
        var service = new SavePopUpdateService(repository, AppContext.BaseDirectory);
        var installed = new Version(1, 0, 0, 0);
        static JsonElement Release(string tag = "v1.0.1", bool draft = false, bool prerelease = false,
            bool checksum = true, string repo = "JavaYIC/SavePop-Desktop", string name = "SavePop-windows-x64.zip")
        {
            var asset = new
            {
                name,
                state = "uploaded",
                size = 1234,
                digest = checksum ? "sha256:" + new string('a', 64) : null,
                browser_download_url = $"https://github.com/{repo}/releases/download/{tag}/{name}"
            };
            return JsonSerializer.SerializeToElement(new { draft, prerelease, tag_name = tag, assets = new[] { asset } });
        }

        var patch = service.FindUpdate(Release(), installed) ?? throw new InvalidOperationException("Missing v1.0.1 update");
        window.SetAvailableUpdate(patch);
        window.UpdateLayout();
        Check(patch.Version == new Version(1, 0, 1) && button.IsVisible && button.IsEnabled &&
            button.Content as string == "升级并重启", "stable patch enables upgrade from 1.0");
        Check(service.FindUpdate(Release("v1.0.10"), new Version(1, 0, 9, 0))?.Version == new Version(1, 0, 10),
            "patch ordering is numeric");
        foreach (var release in new[]
        {
            Release("v1.0"), Release("v1.0.0"), Release("v0.9.9"), Release("v1.0.1-beta"),
            Release(draft: true), Release(prerelease: true), Release(checksum: false),
            Release(repo: "example/other"), Release(name: "SavePop-edge-extension.zip")
        })
        {
            var result = service.FindUpdate(release, installed);
            window.SetAvailableUpdate(result);
            if (result is not null || button.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException($"Unexpected update for {release}");
        }
        Check(!button.IsVisible, "current, older, incomplete and untrusted releases hide upgrade");
        return patch;
    }

    private static void CheckLongHistory(string root, string media, DownloadState sample)
    {
        string state = Directory.CreateDirectory(Path.Combine(root, "large")).FullName;
        var store = new SavePopSettingsStore(state, media);
        store.Save(new(media, CheckUpdatesAutomatically: false));
        var rows = Enumerable.Range(0, 2000).Select(i => sample with
        {
            Id = Guid.NewGuid(),
            CompletedAt = sample.CompletedAt?.AddMinutes(-i),
            Title = $"旅行记录 {i:D4} · 2026 / " + new string('长', 130)
        });
        File.WriteAllBytes(Path.Combine(state, "downloads.json"), JsonSerializer.SerializeToUtf8Bytes(rows,
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var sw = Stopwatch.StartNew();
        var queue = new DownloadQueue(state, media, root);
        var window = new MainWindow(queue, store)
        {
            Width = 700,
            Height = 460,
            Left = -20000,
            Top = -20000,
            WindowStartupLocation = WindowStartupLocation.Manual,
            ShowInTaskbar = false,
            ShowActivated = false
        };
        try
        {
            window.Show();
            window.UpdateLayout();
            var list = (ListBox)window.FindName("DownloadList");
            var realized = Children(list).OfType<ListBoxItem>().Count();
            Check(list.Items.Count == 2000 && realized is > 0 and < 50,
                $"virtualization ({realized} of 2000 rows realized, warm layout {sw.ElapsedMilliseconds} ms)");
            ((TextBox)window.FindName("SearchBox")).Text = "1999";
            window.UpdateLayout();
            Check(list.Items.Count == 1 && Children(list).OfType<Button>().Any(b => b.IsVisible &&
                AutomationProperties.GetName(b) == "在文件夹中显示" && Fits(b, window)), "long title leaves room for file action");
        }
        finally
        {
            window.Close();
            queue.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static bool Fits(FrameworkElement element, Window window)
    {
        var rect = element.TransformToAncestor(window).TransformBounds(new Rect(new Point(), element.RenderSize));
        return element.IsVisible && rect.Width > 0 && rect.Left >= 0 && rect.Right <= window.ActualWidth;
    }

    private static IEnumerable<DependencyObject> Children(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var nested in Children(child)) yield return nested;
        }
    }

    private static void Click(Button button)
    {
        if (!button.IsEnabled || !button.IsVisible) throw new InvalidOperationException("Inaccessible button");
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
    }

    private static void Wait(Func<bool> predicate, string name)
    {
        var elapsed = Stopwatch.StartNew();
        while (!predicate() && elapsed.Elapsed.TotalSeconds < 8)
        {
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Thread.Sleep(10);
        }
        Check(predicate(), name);
    }

    private static void Check(bool value, string name)
    {
        if (!value) throw new InvalidOperationException(name);
        Console.WriteLine("PASS " + name);
    }

    private static void Render(Window window, string filename)
    {
        window.UpdateLayout();
        var content = (FrameworkElement)window.Content;
        int width = (int)content.ActualWidth;
        int height = (int)content.ActualHeight;
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            Rect bounds = new(0, 0, width, height);
            context.DrawRectangle(Brushes.White, null, bounds);
            // Exclude off-screen children retained by the virtualizing list after a resize.
            context.DrawRectangle(new VisualBrush(content)
            {
                ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = bounds
            }, null, bounds);
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(filename);
        encoder.Save(stream);
    }
}
