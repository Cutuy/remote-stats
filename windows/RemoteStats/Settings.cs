using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace RemoteStats;

/// Settings for one instance. Each instance is its own process watching one collector,
/// with its own window, tray icon and "start with Windows" entry. The default instance
/// keeps the original file and Run entry so existing installs carry over unchanged.
public sealed class Settings
{
    public const string DefaultInstance = "default";

    public string Host { get; set; } = "";
    public int Port { get; set; } = 47391;
    public bool CloseToTray { get; set; } = true;

    [JsonIgnore] public string Instance { get; private set; } = DefaultInstance;
    [JsonIgnore] public bool IsDefault => Instance == DefaultInstance;

    internal static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteStats");
    private static string InstanceFolder => Path.Combine(Folder, "instances");
    private static string PathFor(string instance) =>
        instance == DefaultInstance ? Path.Combine(Folder, "settings.json") : Path.Combine(InstanceFolder, instance + ".json");

    public static bool IsValidInstance(string name) =>
        name.Length is > 0 and <= 32 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public static bool Exists(string instance) => File.Exists(PathFor(instance));

    public static Settings Load(string instance)
    {
        Settings settings = new();
        try
        {
            var path = PathFor(instance);
            if (File.Exists(path))
                settings = JsonSerializer.Deserialize(File.ReadAllText(path), SettingsJson.Default.Settings) ?? new Settings();
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        settings.Instance = instance;
        return settings;
    }

    public void Save()
    {
        var path = PathFor(Instance);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, SettingsJson.Default.Settings));
        File.Move(temp, path, overwrite: true);
    }

    /// Deletes this instance's settings and startup entry (not for the default instance).
    public void Forget()
    {
        if (IsDefault) return;
        try { StartWithWindows = false; } catch (UnauthorizedAccessException) { }
        try { File.Delete(PathFor(Instance)); } catch (IOException) { }
    }

    /// The default instance first, then saved ones by name.
    public static List<string> KnownInstances()
    {
        var names = new List<string> { DefaultInstance };
        try
        {
            if (Directory.Exists(InstanceFolder))
                names.AddRange(Directory.GetFiles(InstanceFolder, "*.json")
                    .Select(Path.GetFileNameWithoutExtension).OfType<string>()
                    .Where(IsValidInstance).Order(StringComparer.OrdinalIgnoreCase));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return names;
    }

    /// "server-2", "server-3", … : the first name not taken yet.
    public static string NextInstanceName()
    {
        var taken = KnownInstances().ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (int i = 2; ; i++)
            if (!taken.Contains($"server-{i}")) return $"server-{i}";
    }

    public static bool IsValidHost(string host) =>
        host.Length is > 0 and <= 253 && host.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or ':' or '_');

    /// Command-line arguments that open this instance.
    public string LaunchArguments(bool tray) =>
        string.Join(' ', new[] { IsDefault ? null : $"--instance {Instance}", tray ? "--tray" : null }.OfType<string>());

    // Per-user "start with Windows" through the HKCU Run key; launches straight to the tray.
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private string RunName => IsDefault ? "RemoteStats" : $"RemoteStats.{Instance}";

    [JsonIgnore]
    public bool StartWithWindows
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(RunName) is string;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) key.SetValue(RunName, $"\"{Environment.ProcessPath}\" {LaunchArguments(tray: true)}");
            else key.DeleteValue(RunName, throwOnMissingValue: false);
        }
    }
}

// Source-generated serializer: no reflection, so the app can be trimmed.
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(Settings))]
internal partial class SettingsJson : JsonSerializerContext;
