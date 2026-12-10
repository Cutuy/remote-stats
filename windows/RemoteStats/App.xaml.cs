using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace RemoteStats;

public partial class App : Application
{
    private EventWaitHandle? showEvent;
    private MainWindow? window;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) => LogCrash(e.Exception);
    }

    // Crashes land in %LOCALAPPDATA%\RemoteStats\crash.log for diagnosis.
    internal static void LogCrash(Exception e)
    {
        try
        {
            Directory.CreateDirectory(Settings.Folder);
            File.AppendAllText(Path.Combine(Settings.Folder, "crash.log"), $"{DateTimeOffset.Now:O}\n{e}\n\n");
        }
        catch (IOException) { }
    }

    /// `--instance NAME` picks which collector profile this process runs; default otherwise.
    private static string InstanceFromArgs(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            string? value = args[i] == "--instance" && i + 1 < args.Length ? args[i + 1]
                : args[i].StartsWith("--instance=", StringComparison.Ordinal) ? args[i]["--instance=".Length..] : null;
            if (value is not null && Settings.IsValidInstance(value)) return value;
        }
        return Settings.DefaultInstance;
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var argv = Environment.GetCommandLineArgs();
        string instance = InstanceFromArgs(argv);
        // One process per instance. Launching an instance that is already running (Start menu,
        // shortcut, the tray's instance list) signals that copy to show itself instead.
        string eventName = instance == Settings.DefaultInstance ? @"Local\RemoteStats.Show" : $@"Local\RemoteStats.Show.{instance}";
        showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, eventName, out bool createdNew);
        if (!createdNew)
        {
            showEvent.Set();
            Exit();
            return;
        }
        var settings = Settings.Load(instance);
        if (!settings.IsDefault && !Settings.Exists(instance)) settings.Save(); // list it in other instances' menus
        bool startInTray = argv.Contains("--tray");
        try { window = new MainWindow(settings, startInTray); }
        catch (Exception e) { LogCrash(e); throw; }
        var queue = DispatcherQueue.GetForCurrentThread();
        var listener = new Thread(() =>
        {
            while (showEvent.WaitOne()) queue.TryEnqueue(() => window?.ShowFromTray());
        }) { IsBackground = true, Name = "RemoteStats show listener" };
        listener.Start();
    }
}
