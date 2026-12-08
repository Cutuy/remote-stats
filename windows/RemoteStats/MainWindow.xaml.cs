using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.Graphics;
using Windows.UI;

namespace RemoteStats;

public sealed partial class MainWindow : Window
{
    private const int HistoryLength = 90;
    private static readonly Color Blue = Color.FromArgb(255, 0x3B, 0x82, 0xF6), Green = Color.FromArgb(255, 0x22, 0xC5, 0x5E),
        Purple = Color.FromArgb(255, 0x8B, 0x5C, 0xF6), Teal = Color.FromArgb(255, 0x14, 0xB8, 0xA6),
        Red = Color.FromArgb(255, 0xEF, 0x44, 0x44), Orange = Color.FromArgb(255, 0xF5, 0x9E, 0x0B), Gray = Color.FromArgb(255, 0x8A, 0x8A, 0x8A);

    private readonly Settings settings = Settings.Load();
    private readonly StatsClient client = new();
    private readonly TrayIcon tray;
    private readonly IntPtr hwnd;
    private readonly Queue<double> cpuHistory = new(), ramHistory = new();
    private readonly Dictionary<string, TextBlock> details = [];
    private readonly List<Rectangle> coreFills = [];
    private Snapshot? snapshot;
    private bool connected, quitting;
    private int epoch;

    public MainWindow(bool startInTray)
    {
        InitializeComponent();
        // Selected in code: IsSelected on SelectorBarItem in XAML failed to parse at startup.
        Tabs.SelectedItem = Tabs.Items[0];
        hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBar);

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

        tray = new TrayIcon(hwnd);
        tray.Activated += ShowFromTray;
        tray.QuitRequested += Quit;
        client.Received += frame => Dispatch(() => OnFrame(frame));
        client.StatusChanged += message => Dispatch(() => OnStatus(message));

        Connect();
        if (startInTray) AppWindow.Hide(); else Activate();
    }

    private double GetDpiScale() => GetDpiForWindow(hwnd) is var dpi and > 0 ? dpi / 96.0 : 1;

    // Events from the network thread carry the epoch they were started under; stale ones are dropped.
    private void Dispatch(Action action)
    {
        int current = epoch;
        DispatcherQueue.TryEnqueue(() => { if (current == epoch) action(); });
    }

    private void Connect()
    {
        epoch++;
        snapshot = null; connected = false;
        cpuHistory.Clear(); ramHistory.Clear();
        if (!Settings.IsValidHost(settings.Host))
        {
            client.Stop();
            Render("Set the collector address in settings");
            return;
        }
        client.Start(settings.Host, settings.Port);
        Render("Connecting…");
    }

    private void OnFrame(Snapshot frame)
    {
        if (snapshot is { } old && frame.Sequence <= old.Sequence) { cpuHistory.Clear(); ramHistory.Clear(); } // collector restarted
        snapshot = frame; connected = true;
        if (frame.Ready)
        {
            Push(cpuHistory, frame.Cpu);
            Push(ramHistory, frame.MemoryPercent);
        }
        Render(frame.Ready ? $"Live · every {frame.Interval:0.#} s" : "Warming up…");
    }

    private void OnStatus(string message)
    {
        if (message == "Connecting…" && snapshot is not null && connected) return;
        connected = false;
        Render(message);
    }

    private static void Push(Queue<double> history, double value)
    {
        history.Enqueue(value);
        while (history.Count > HistoryLength) history.Dequeue();
    }

    private void Render(string status)
    {
        var s = snapshot;
        UpdateTray(s);
        if (!AppWindow.IsVisible) return; // hidden: only the tray icon is kept current

        HostText.Text = s?.Hostname is { Length: > 0 } name ? name : (settings.Host.Length > 0 ? $"{settings.Host}:{settings.Port}" : "Remote Stats");
        StatusText.Text = connected ? status : (s is null ? status : "Offline · showing last sample");
        StatusDot.Fill = new SolidColorBrush(connected ? Green : Orange);
        OfflineBar.IsOpen = !connected;
        OfflineBar.Message = status;
        Footer.Text = s is null ? $"Direct TCP · port {settings.Port}" : $"{s.CollectMicros} µs/sample · 1 KiB/frame · {settings.Host}:{settings.Port}";
        if (s is null)
        {
            foreach (var block in details.Values) block.Text = "—";
            CpuRingText.Text = LoadRingText.Text = RamRingText.Text = SwapRingText.Text = "—";
            CpuRing.Value = LoadRing.Value = RamRing.Value = SwapRing.Value = 0;
            CpuProcesses.Children.Clear(); RamProcesses.Children.Clear();
            DrawHistory(CpuHistory, cpuHistory, Blue); DrawHistory(RamHistory, ramHistory, Green);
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
        DrawHistory(CpuHistory, cpuHistory, Blue);
        DrawHistory(RamHistory, ramHistory, Green);
        FillProcesses(CpuProcesses, s.TopCpu);
        FillProcesses(RamProcesses, s.TopMemory);
    }

    private void UpdateTray(Snapshot? s)
    {
        if (s is null || !connected) { tray.Update(-1, -1, $"Remote Stats · {(settings.Host.Length > 0 ? settings.Host : "not configured")}\nOffline"); return; }
        tray.Update(s.Ready ? s.Cpu : 0, s.MemoryPercent, $"Remote Stats · {s.Hostname}\nCPU {Format.Percent(s.Cpu)} · RAM {Format.Percent(s.MemoryPercent)} ({Format.Bytes(s.MemoryUsed)})");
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
            var name = new TextBlock { Text = label, Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"] };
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
                var track = new Grid { CornerRadius = new CornerRadius(2), Background = (Brush)Application.Current.Resources["ControlFillColorSecondaryBrush"] };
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

    private static void DrawHistory(Canvas canvas, Queue<double> values, Color color)
    {
        canvas.Children.Clear();
        double w = canvas.ActualWidth, h = canvas.Height;
        if (w <= 0) return;
        var baseline = new Line { X1 = 0, X2 = w, Y1 = h - 0.5, Y2 = h - 0.5, StrokeThickness = 1,
            Stroke = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"] };
        canvas.Children.Add(baseline);
        if (values.Count < 2) return;
        double step = w / (HistoryLength - 1), x = w - step * (values.Count - 1);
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
        var tertiary = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"];
        for (int r = 0; r < processes.Length; r++)
        {
            var p = processes[r];
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            TextBlock Cell(string text, int column, bool right = false, Brush? brush = null)
            {
                var t = new TextBlock { Text = text, Style = caption, TextTrimming = TextTrimming.CharacterEllipsis,
                    HorizontalAlignment = right ? HorizontalAlignment.Right : HorizontalAlignment.Left };
                if (brush is not null) t.Foreground = brush;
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
        if (ReferenceEquals(sender, CpuHistory)) DrawHistory(CpuHistory, cpuHistory, Blue);
        else DrawHistory(RamHistory, ramHistory, Green);
    }

    private void OnTabChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        bool cpu = sender.Items.IndexOf(sender.SelectedItem) <= 0;
        CpuPanel.Visibility = cpu ? Visibility.Visible : Visibility.Collapsed;
        RamPanel.Visibility = cpu ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnReconnect(object sender, RoutedEventArgs e) => Connect();

    private async void OnSettings(object sender, RoutedEventArgs e)
    {
        var host = new TextBox { Header = "Collector address", PlaceholderText = "Tailscale IP or MagicDNS name", Text = settings.Host };
        var port = new NumberBox { Header = "Port", Minimum = 1, Maximum = 65535, Value = settings.Port, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden };
        var startup = new ToggleSwitch { Header = "Start with Windows (in the tray)", IsOn = Settings.StartWithWindows };
        var toTray = new ToggleSwitch { Header = "Closing the window keeps it in the tray", IsOn = settings.CloseToTray };
        var error = new TextBlock { Foreground = new SolidColorBrush(Red), Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };
        var panel = new StackPanel { Spacing = 12, MinWidth = 300 };
        panel.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Text = "Connects straight to the collector over TCP. Use an address only reachable on your tailnet; Tailscale provides the encryption." });
        foreach (var c in new UIElement[] { host, port, startup, toTray, error }) panel.Children.Add(c);
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot, Title = "Connection", Content = panel,
            PrimaryButtonText = "Save & reconnect", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary,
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
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        settings.Host = host.Text.Trim();
        settings.Port = (int)port.Value;
        settings.CloseToTray = toTray.IsOn;
        settings.Save();
        try { Settings.StartWithWindows = startup.IsOn; } catch (UnauthorizedAccessException) { }
        Connect();
    }

    public void ShowFromTray()
    {
        AppWindow.Show();
        Activate();
        TrayIcon.SetForegroundWindow(hwnd);
        Render(connected ? StatusText.Text : OfflineBar.Message ?? "");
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
        epoch++;
        client.Dispose();
        tray.Dispose();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);
}
