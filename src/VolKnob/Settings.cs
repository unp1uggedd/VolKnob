using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VolKnob;

internal sealed class Settings
{
    public const string ModeAuto = "Auto";   // Web API when connected, otherwise Windows mixer
    public const string ModeMixer = "Mixer"; // always Windows mixer

    /// <summary>Volume steps offered in the window and the tray menu (percent per knob click).</summary>
    public static readonly int[] Steps = { 1, 2, 3, 4, 5, 6, 8, 10 };

    public static string Folder { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VolKnob");
    private static string FilePath => Path.Combine(Folder, "settings.json");
    private static readonly object SaveLock = new();
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public const string TargetSpotify = "spotify"; // Spotify: in-app slider via Web API, else its mixer slider
    public const string TargetSystem = "system";   // Windows master volume (the key is passed to Windows)
    public const string AppPrefix = "app:";        // "app:<process name>": that app's mixer slider

    /// <summary>Knobs (by keyboard "VID:PID") and what each one controls. Empty = learn from the first turn.</summary>
    public List<KnobConfig> Knobs { get; set; } = new();

    /// <summary>Old single-knob settings (before 0.6); moved into <see cref="Knobs"/> on load.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? KnobKey { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? KnobName { get; set; }

    public bool DesktopShortcutOffered { get; set; }
    public string Mode { get; set; } = ModeAuto;
    public int StepPercent { get; set; } = 4;
    public bool AutoUpdate { get; set; } = true;
    public string? ClientId { get; set; }
    /// <summary>Proxy for Spotify API requests; null = Windows system proxy.</summary>
    public string? Proxy { get; set; }
    public string? RefreshTokenProtected { get; set; }

    [JsonIgnore]
    public string? RefreshToken
    {
        get
        {
            if (string.IsNullOrEmpty(RefreshTokenProtected)) return null;
            try { return Encoding.UTF8.GetString(Native.Unprotect(Convert.FromBase64String(RefreshTokenProtected))); }
            catch { return null; }
        }
        set => RefreshTokenProtected = value == null
            ? null
            : Convert.ToBase64String(Native.Protect(Encoding.UTF8.GetBytes(value)));
    }

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath), Json) ?? new Settings();
                if (settings.KnobKey != null)
                {
                    if (!settings.Knobs.Any(k => k.Key == settings.KnobKey))
                        settings.Knobs.Add(new KnobConfig { Key = settings.KnobKey, Name = settings.KnobName ?? settings.KnobKey });
                    settings.KnobKey = settings.KnobName = null;
                }
                foreach (var knob in settings.Knobs)
                {
                    if (knob.Target != null) knob.Targets = new() { knob.Target };
                    knob.Target = null;
                }
                return settings;
            }
        }
        catch (Exception ex) { Log.Write("Settings load error: " + ex.Message); }
        return new Settings();
    }

    public void Save()
    {
        lock (SaveLock)
        {
            try
            {
                Directory.CreateDirectory(Folder);
                File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
            }
            catch (Exception ex) { Log.Write("Settings save error: " + ex.Message); }
        }
    }
}

internal sealed class KnobConfig
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Everything this knob controls at once (Spotify, "system", "app:discord"…).</summary>
    public List<string> Targets { get; set; } = new() { Settings.TargetSpotify };

    /// <summary>0.6.0 test builds stored a single target.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Target { get; set; }

    public static string? AppOf(string target) =>
        target.StartsWith(Settings.AppPrefix) ? target[Settings.AppPrefix.Length..] : null;
}

internal static class Log
{
    private static readonly object Lock = new();
    private static string FilePath => Path.Combine(Settings.Folder, "log.txt");

    public static void Write(string message)
    {
        lock (Lock)
        {
            try
            {
                Directory.CreateDirectory(Settings.Folder);
                var file = new FileInfo(FilePath);
                if (file.Exists && file.Length > 512 * 1024) file.Delete();
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}{Environment.NewLine}");
            }
            catch { /* logging must never crash the app */ }
        }
    }
}
