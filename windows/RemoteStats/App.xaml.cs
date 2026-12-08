using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace RemoteStats;

public partial class App : Application
{
    // A second launch (Start menu, shortcut) signals the running copy to show itself.
    private const string ShowEventName = @"Local\RemoteStats.Show";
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
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteStats");
            Directory.CreateDirectory(folder);
            File.AppendAllText(Path.Combine(folder, "crash.log"), $"{DateTimeOffset.Now:O}\n{e}\n\n");
        }
        catch (IOException) { }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName, out bool createdNew);
        if (!createdNew)
        {
            showEvent.Set();
            Exit();
            return;
        }
        bool startInTray = Environment.GetCommandLineArgs().Contains("--tray");
        try { window = new MainWindow(startInTray); }
        catch (Exception e) { LogCrash(e); throw; }
        var queue = DispatcherQueue.GetForCurrentThread();
        var listener = new Thread(() =>
        {
            while (showEvent.WaitOne()) queue.TryEnqueue(() => window?.ShowFromTray());
        }) { IsBackground = true, Name = "RemoteStats show listener" };
        listener.Start();
    }
}
