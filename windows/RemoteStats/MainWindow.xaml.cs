using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.Graphics;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace RemoteStats;

public sealed partial class MainWindow : Window
{
    private const int HistoryLength = 90;
    private static readonly Color Blue = Color.FromArgb(255, 0x3B, 0x82, 0xF6), Green = Color.FromArgb(255, 0x22, 0xC5, 0x5E),
        Purple = Color.FromArgb(255, 0x8B, 0x5C, 0xF6), Teal = Color.FromArgb(255, 0x14, 0xB8, 0xA6),
        Red = Color.FromArgb(255, 0xEF, 0x44, 0x44), Orange = Color.FromArgb(255, 0xF5, 0x9E, 0x0B), Gray = Color.FromArgb(255, 0x8A, 0x8A, 0x8A);

    private readonly Settings settings;
    private readonly StatsClient client = new();
    private readonly TrayIcon tray;
    private readonly IntPtr hwnd;
    private readonly UISettings ui = new();
    private readonly DispatcherQueueTimer freshness;
    private readonly Dictionary<string, TextBlock> details = [];
    private readonly List<Rectangle> coreFills = [];
    private Reading reading = new(null, [], [], "", false, default, TimeSpan.Zero, 0);
    private string shownStatus = "";
    private bool quitting, themeBusy;

    public MainWindow(Settings settings, bool startInTray)
    {
        this.settings = settings;
        InitializeComponent();
        Root.RequestedTheme = SystemTheme();
        // Selected in code: IsSelected on SelectorBarItem in XAML failed to parse at startup.
        Tabs.SelectedItem = Tabs.Items[0];
        hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBar);
        AppWindow.Title = TitleText.Text = settings.IsDefault && settings.Host.Length == 0 ? "Remote Stats" : $"Remote Stats · {Label(settings)}";

        var appIcon = TrayIcon.CreateAppIcon();
        AppWindow.SetIcon(Win32Interop.GetIconIdFromIcon(appIcon));
        double scale = Content.XamlRoot?.RasterizationScale ?? GetDpiScale();
        AppWindow.Resize(new SizeInt32((int)(400 * scale), (int)(820 * scale)));
        AppWindow.Closing += OnClosing;

        BuildDetails(CpuDetails, [("Performance cores", Purple), ("Efficiency cores", Teal), ("Core layout", null),
            ("User", Blue), ("System", Red), ("Idle + I/O wait", Gray), ("Logical CPUs / processes", null),
            ("Uptime", null), ("Load · 1 / 5 / 15 min", null), ("Network · ↓ / ↑", null), ("Disk · read / write", null)]);
        BuildDetails(RamDetails, [("Used", Blue), ("Available", Green), ("Total", null), ("Free", Gray),
            ("Page cache", Teal), ("Buffers", Purple), ("Swap used / total", Orange), ("Root filesystem free / total", null)]);
        CpuRing.Foreground = new SolidColorBrush(Blue);

        tray = new TrayIcon(hwnd) { MenuItems = TrayMenu };
        tray.Activated += ShowFromTray;
        // Both report the same change on most systems; applying the theme is idempotent.
        tray.ColorSetChanged += () => _ = FollowSystemThemeAsync();
        ui.ColorValuesChanged += (_, _) => DispatcherQueue.TryEnqueue(() => _ = FollowSystemThemeAsync());

        // At most one queued UI callback at a time; it always picks up the newest sample.
        client.Mailbox.Wake += () => DispatcherQueue.TryEnqueue(Pump);
        // Ages the status line and tray icon between samples, so a stall shows within a second.
        freshness = DispatcherQueue.CreateTimer();
        freshness.Interval = TimeSpan.FromSeconds(1);
        freshness.Tick += (_, _) => RenderStatus();
        freshness.Start();

        Connect();
        if (startInTray) AppWindow.Hide();
        else
        {
            Activate();
            if (!Settings.IsValidHost(settings.Host)) Root.Loaded += OpenSettingsOnce; // a new instance
        }
    }

    private static string Label(Settings s) =>
        s.Host.Length == 0 ? s.Instance : s.IsDefault ? s.Host : $"{s.Instance} · {s.Host}";

    private double GetDpiScale() => GetDpiForWindow(hwnd) is var dpi and > 0 ? dpi / 96.0 : 1;

    private void Connect()
    {
        if (Settings.IsValidHost(settings.Host)) client.Start(settings.Host, settings.Port);
        else client.Stop("Set the collector address in settings");
    }

    private void Pump()
    {
        if (client.Mailbox.Take() is not { } next) return;
        reading = next;
        Render();
    }

    private void Render()
    {
        RenderStatus(force: true);
        if (AppWindow.IsVisible) RenderData(); // hidden: only the tray icon is kept current
    }

    /// Status line, offline/stale bar, dimming and tray icon; cheap enough to run every second.
    private void RenderStatus(bool force = false)
    {
        var r = reading;
        var s = r.Latest;
        var now = DateTimeOffset.UtcNow;
        bool stale = r.IsStale(now), fresh = r.Connected && s is not null && !stale;
        string age = s is null ? "" : FormatAge(r.Age(now));
        string status = s is null ? r.Status
            : !r.Connected ? "Offline · showing last sample"
            : stale ? $"Stale · last sample {age} old"
            : s.Ready ? $"Live · every {s.Interval:0.#} s" : "Warming up…";
        if (!force && status == shownStatus) return;
        shownStatus = status;

        if (s is null || !r.Connected) tray.Update(-1, -1, false, $"{TrayTitle(s)}\nOffline");
        else tray.Update(s.Ready ? s.Cpu : 0, s.MemoryPercent, stale,
            $"{TrayTitle(s)}\n{(stale ? $"Stale · {age} old" : $"CPU {Format.Percent(s.Cpu)} · RAM {Format.Percent(s.MemoryPercent)} ({Format.Bytes(s.MemoryUsed)})")}");
        if (!AppWindow.IsVisible) return;

        StatusText.Text = status;
        StatusDot.Fill = new SolidColorBrush(fresh ? Green : Orange);
        OfflineBar.IsOpen = !fresh;
        OfflineBar.Title = stale ? "No fresh data" : "Not connected";
        OfflineBar.Message = stale ? $"The last sample arrived {age} ago. Values below are dimmed until a new one comes in." : r.Status;
        CpuPanel.Opacity = RamPanel.Opacity = s is null || fresh ? 1 : 0.45;
    }

    private string TrayTitle(Snapshot? s) =>
        $"Remote Stats · {(s?.Hostname is { Length: > 0 } h ? (settings.IsDefault ? h : $"{settings.Instance} · {h}") : settings.Host.Length > 0 ? Label(settings) : "not configured")}";

    private static string FormatAge(TimeSpan t) =>
        t.TotalSeconds < 90 ? $"{Math.Max(0, (int)t.TotalSeconds)} s" : t.TotalMinutes < 90 ? $"{(int)t.TotalMinutes} min" : $"{(int)t.TotalHours} h";

    private void RenderData()
    {
        var r = reading;
        var s = r.Latest;
        HostText.Text = s?.Hostname is { Length: > 0 } name ? name : (settings.Host.Length > 0 ? $"{settings.Host}:{settings.Port}" : "Remote Stats");
        Footer.Text = s is null ? $"Direct TCP · port {settings.Port}"
            : $"{s.CollectMicros} µs/sample · 1 KiB/frame · {settings.Host}:{settings.Port}" + (r.Coalesced > 0 ? $" · {r.Coalesced} superseded samples skipped" : "");
        if (s is null)
        {
            foreach (var block in details.Values) block.Text = "—";
            CpuRingText.Text = LoadRingText.Text = RamRingText.Text = SwapRingText.Text = "—";
            CpuRing.Value = LoadRing.Value = RamRing.Value = SwapRing.Value = 0;
            CpuProcesses.Children.Clear(); RamProcesses.Children.Clear();
            DrawHistory(CpuHistory, r.CpuHistory, Blue); DrawHistory(RamHistory, r.RamHistory, Green);
            return;
        }

        CpuRing.Value = s.Ready ? s.Cpu : 0;
        CpuRingText.Text = s.Ready ? Format.Percent(s.Cpu) : "—";
        LoadRing.Value = Math.Min(100, s.Load[0] / Math.Max(1, s.Cores) * 100);
        LoadRingText.Text = $"{s.Load[0]:0.00}";
        RamRing.Value = s.MemoryPercent; RamRingText.Text = Format.Percent(s.MemoryPercent);
        SwapRing.Value = s.SwapPercent; SwapRingText.Text = s.SwapTotal > 0 ? Format.Percent(s.SwapPercent) : "—";

        bool hybrid = s.HasHybridCores;
        SetDetail("Performance cores", Format.Percent(s.UsageFor(CoreKind.Performance)), hybrid);
        SetDetail("Efficiency cores", Format.Percent(s.UsageFor(CoreKind.Efficiency)), hybrid);
        SetDetail("Core layout", $"{s.PerformanceCores}P + {s.EfficiencyCores}E · {s.Cores} threads", hybrid);
        SetDetail("User", Format.Percent(s.User));
        SetDetail("System", Format.Percent(s.System));
        SetDetail("Idle + I/O wait", Format.Percent(Math.Max(0, 100 - s.Cpu)));
        SetDetail("Logical CPUs / processes", $"{s.Cores} / {s.ProcessCount}");
        SetDetail("Uptime", Format.Uptime(s.Uptime));
        SetDetail("Load · 1 / 5 / 15 min", string.Join(" / ", s.Load.Select(l => l.ToString("0.00"))));
        SetDetail("Network · ↓ / ↑", $"{Format.Bytes(s.Rx)}/s / {Format.Bytes(s.Tx)}/s");
        SetDetail("Disk · read / write", $"{Format.Bytes(s.DiskRead)}/s / {Format.Bytes(s.DiskWrite)}/s");
        SetDetail("Used", Format.Bytes(s.MemoryUsed));
        SetDetail("Available", Format.Bytes(s.MemoryAvailable));
        SetDetail("Total", Format.Bytes(s.MemoryTotal));
        SetDetail("Free", Format.Bytes(s.MemoryFree));
        SetDetail("Page cache", Format.Bytes(s.Cached));
        SetDetail("Buffers", Format.Bytes(s.Buffers));
        SetDetail("Swap used / total", $"{Format.Bytes(s.SwapUsed)} / {Format.Bytes(s.SwapTotal)}");
        SetDetail("Root filesystem free / total", $"{Format.Bytes(s.FsAvailable)} / {Format.Bytes(s.FsTotal)}");

        DrawCores(s);
        DrawHistory(CpuHistory, r.CpuHistory, Blue);
        DrawHistory(RamHistory, r.RamHistory, Green);
        FillProcesses(CpuProcesses, s.TopCpu);
        FillProcesses(RamProcesses, s.TopMemory);
    }

    private void BuildDetails(StackPanel panel, (string Label, Color? Color)[] rows)
    {
        foreach (var (label, color) in rows)
        {
            var grid = new Grid { ColumnSpacing = 8 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var dot = new Ellipse { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center,
                Fill = color is { } c ? new SolidColorBrush(c) : new SolidColorBrush(Colors.Transparent) };
            var name = new TextBlock { Text = label, Style = (Style)Application.Current.Resources["DetailName"] };
            var value = new TextBlock { Text = "—", Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                HorizontalAlignment = HorizontalAlignment.Right };
            Grid.SetColumn(name, 1); Grid.SetColumn(value, 2);
            grid.Children.Add(dot); grid.Children.Add(name); grid.Children.Add(value);
            panel.Children.Add(grid);
            details[label] = value;
        }
    }

    private void SetDetail(string label, string value, bool visible = true)
    {
        var block = details[label];
        block.Text = value;
        ((FrameworkElement)block.Parent).Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DrawCores(Snapshot s)
    {
        int count = s.CoreUsage.Length;
        if (coreFills.Count != count)
        {
            CoreBars.Children.Clear(); CoreBars.ColumnDefinitions.Clear(); coreFills.Clear();
            for (int i = 0; i < count; i++)
            {
                CoreBars.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var track = new Grid { Style = (Style)Application.Current.Resources["CoreTrack"] };
                var fill = new Rectangle { VerticalAlignment = VerticalAlignment.Bottom, Height = 0 };
                track.Children.Add(fill);
                Grid.SetColumn(track, i);
                CoreBars.Children.Add(track);
                coreFills.Add(fill);
            }
        }
        for (int i = 0; i < count; i++)
        {
            var kind = s.CoreKinds[i];
            coreFills[i].Fill = new SolidColorBrush(kind switch { CoreKind.Performance => Purple, CoreKind.Efficiency => Teal, CoreKind.Offline => Gray, _ => Blue });
            coreFills[i].Height = kind == CoreKind.Offline ? 0 : CoreBars.Height * Math.Clamp(s.CoreUsage[i], 0, 100) / 100;
        }
        CoreLegend.Text = s.HasHybridCores
            ? $"{count} logical CPUs · purple P-core threads, teal E-cores"
            : $"{count} logical CPUs";
    }

    private static void DrawHistory(Canvas canvas, double[] values, Color color)
    {
        canvas.Children.Clear();
        double w = canvas.ActualWidth, h = canvas.Height;
        if (w <= 0) return;
        var baseline = new Line { X1 = 0, X2 = w, Y1 = h - 0.5, Y2 = h - 0.5, Style = (Style)Application.Current.Resources["Baseline"] };
        canvas.Children.Add(baseline);
        if (values.Length < 2) return;
        double step = w / (HistoryLength - 1), x = w - step * (values.Length - 1);
        var line = new Polyline { Stroke = new SolidColorBrush(color), StrokeThickness = 1.5, StrokeLineJoin = PenLineJoin.Round };
        var area = new Polygon { Fill = new SolidColorBrush(Color.FromArgb(48, color.R, color.G, color.B)) };
        area.Points.Add(new Point(x, h));
        foreach (var v in values)
        {
            var p = new Point(x, h - Math.Clamp(v, 0, 100) / 100 * (h - 2) - 1);
            line.Points.Add(p); area.Points.Add(p);
            x += step;
        }
        area.Points.Add(new Point(x - step, h));
        canvas.Children.Add(area);
        canvas.Children.Add(line);
    }

    private static void FillProcesses(Grid grid, RemoteProcess[] processes)
    {
        grid.Children.Clear(); grid.RowDefinitions.Clear(); grid.ColumnDefinitions.Clear();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });
        var caption = (Style)Application.Current.Resources["CaptionTextBlockStyle"];
        var tertiary = (Style)Application.Current.Resources["TertiaryCaption"];
        for (int r = 0; r < processes.Length; r++)
        {
            var p = processes[r];
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            TextBlock Cell(string text, int column, bool right = false, Style? style = null)
            {
                var t = new TextBlock { Text = text, Style = style ?? caption, TextTrimming = TextTrimming.CharacterEllipsis,
                    HorizontalAlignment = right ? HorizontalAlignment.Right : HorizontalAlignment.Left };
                Grid.SetRow(t, r); Grid.SetColumn(t, column); grid.Children.Add(t);
                return t;
            }
            ToolTipService.SetToolTip(Cell(p.Name, 0), $"{p.Name} · PID {p.Pid}");
            Cell(p.Pid.ToString(), 1, true, tertiary);
            Cell($"{p.Cpu:0.0}%", 2, true);
            Cell(Format.Bytes(p.Rss), 3, true);
        }
    }

    private void OnHistorySize(object sender, SizeChangedEventArgs e)
    {
        if (ReferenceEquals(sender, CpuHistory)) DrawHistory(CpuHistory, reading.CpuHistory, Blue);
        else DrawHistory(RamHistory, reading.RamHistory, Green);
    }

    private void OnTabChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        bool cpu = sender.Items.IndexOf(sender.SelectedItem) <= 0;
        CpuPanel.Visibility = cpu ? Visibility.Visible : Visibility.Collapsed;
        RamPanel.Visibility = cpu ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnReconnect(object sender, RoutedEventArgs e) => Connect();

    private void OnSettings(object sender, RoutedEventArgs e) => _ = ShowSettingsAsync();

    private void OpenSettingsOnce(object sender, RoutedEventArgs e)
    {
        Root.Loaded -= OpenSettingsOnce;
        _ = ShowSettingsAsync();
    }

    private async Task ShowSettingsAsync()
    {
        var host = new TextBox { Header = "Collector address", PlaceholderText = "Tailscale IP or MagicDNS name", Text = settings.Host };
        var port = new NumberBox { Header = "Port", Minimum = 1, Maximum = 65535, Value = settings.Port, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden };
        var startup = new ToggleSwitch { Header = "Start with Windows (in the tray)", IsOn = settings.StartWithWindows };
        var toTray = new ToggleSwitch { Header = "Closing the window keeps it in the tray", IsOn = settings.CloseToTray };
        var error = new TextBlock { Foreground = new SolidColorBrush(Red), Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };
        var caption = (Style)Application.Current.Resources["CaptionTextBlockStyle"];
        var panel = new StackPanel { Spacing = 12, MinWidth = 300 };
        panel.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Style = caption,
            Text = "Connects straight to the collector over TCP. Use an address only reachable on your tailnet; Tailscale provides the encryption." });
        panel.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["TertiaryCaption"],
            Text = settings.IsDefault
                ? "Default instance. Watch another collector with “New instance…” in the tray menu."
                : $"Instance “{settings.Instance}”. Each instance watches one collector in its own window and tray icon." });
        foreach (var c in new UIElement[] { host, port, startup, toTray, error }) panel.Children.Add(c);
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot, Title = "Connection", Content = panel,
            // Dialogs live in a popup outside Root and would otherwise use the app theme.
            RequestedTheme = Root.RequestedTheme,
            PrimaryButtonText = "Save & reconnect", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary,
            SecondaryButtonText = settings.IsDefault ? "" : "Remove instance",
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            var value = host.Text.Trim();
            if (!Settings.IsValidHost(value) || double.IsNaN(port.Value))
            {
                error.Text = "Enter a host name or IP address and a port from 1 to 65535.";
                error.Visibility = Visibility.Visible;
                args.Cancel = true;
            }
        };
        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Secondary)
        {
            settings.Forget();
            Quit();
            return;
        }
        if (result != ContentDialogResult.Primary) return;
        settings.Host = host.Text.Trim();
        settings.Port = (int)port.Value;
        settings.CloseToTray = toTray.IsOn;
        settings.Save();
        try { settings.StartWithWindows = startup.IsOn; } catch (UnauthorizedAccessException) { }
        AppWindow.Title = TitleText.Text = $"Remote Stats · {Label(settings)}";
        Connect();
    }

    private IReadOnlyList<(string Text, Action? Run)> TrayMenu()
    {
        var items = new List<(string, Action?)> { ("Show Remote Stats" + (settings.IsDefault ? "" : $" · {settings.Instance}"), ShowFromTray), ("", null) };
        foreach (var name in Settings.KnownInstances().Where(n => n != settings.Instance))
        {
            var other = Settings.Load(name);
            items.Add(($"Open {Label(other)}", () => Launch(other.LaunchArguments(tray: false))));
        }
        items.Add(("New instance…", () => Launch($"--instance {Settings.NextInstanceName()}")));
        items.Add(("", null));
        items.Add(("Quit", Quit));
        return items;
    }

    // A running instance shows its window instead (see App.OnLaunched).
    private static void Launch(string arguments)
    {
        try { Process.Start(new ProcessStartInfo(Environment.ProcessPath!, arguments) { UseShellExecute = false }); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { App.LogCrash(e); }
    }

    // ---- Light/dark: cross-fade instead of snapping ----

    private ElementTheme SystemTheme()
    {
        var bg = ui.GetColorValue(UIColorType.Background);
        return bg.R + bg.G + bg.B < 384 ? ElementTheme.Dark : ElementTheme.Light;
    }

    /// Root pins the theme, so nothing in the window changes until a snapshot of the old
    /// look is laid on top; the theme then switches underneath and the snapshot fades out.
    /// Mica follows Root's theme and transitions by itself.
    private async Task FollowSystemThemeAsync()
    {
        if (themeBusy) return; // re-checked when the running transition ends
        themeBusy = true;
        try
        {
            ElementTheme target;
            while ((target = SystemTheme()) != Root.RequestedTheme)
            {
                if (!AppWindow.IsVisible || !ui.AnimationsEnabled || Root.ActualWidth <= 0)
                {
                    Root.RequestedTheme = target;
                    break;
                }
                var picture = new RenderTargetBitmap();
                try { await picture.RenderAsync(Root); }
                catch (Exception e) when (e is ArgumentException or COMException) { Root.RequestedTheme = target; break; }
                ThemeSnapshot.Source = picture;
                ThemeSnapshot.Opacity = 1;
                ThemeSnapshot.Visibility = Visibility.Visible;
                Root.RequestedTheme = target;
                await FadeOutAsync(ThemeSnapshot, TimeSpan.FromMilliseconds(450));
                ThemeSnapshot.Visibility = Visibility.Collapsed;
                ThemeSnapshot.Source = null;
            }
        }
        finally { themeBusy = false; }
    }

    private static Task FadeOutAsync(UIElement target, TimeSpan duration)
    {
        var done = new TaskCompletionSource();
        var fade = new DoubleAnimation { From = 1, To = 0, Duration = duration, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut } };
        Storyboard.SetTarget(fade, target);
        Storyboard.SetTargetProperty(fade, "Opacity");
        var story = new Storyboard();
        story.Children.Add(fade);
        story.Completed += (_, _) => done.TrySetResult();
        story.Begin();
        return done.Task;
    }

    public void ShowFromTray()
    {
        AppWindow.Show();
        Activate();
        TrayIcon.SetForegroundWindow(hwnd);
        if (SystemTheme() != Root.RequestedTheme) Root.RequestedTheme = SystemTheme(); // changed while hidden
        Render();
    }

    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (quitting || !settings.CloseToTray) { Shutdown(); return; }
        args.Cancel = true;
        sender.Hide();
    }

    private void Quit()
    {
        quitting = true;
        Shutdown();
        Application.Current.Exit();
    }

    private void Shutdown()
    {
        freshness.Stop();
        client.Dispose();
        tray.Dispose();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);
}
