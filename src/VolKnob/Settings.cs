using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VolKnob;

internal sealed class Settings
{
    public const string ModeAuto = "Auto";   // Web API when connected, otherwise Windows mixer
    public const string ModeMixer = "Mixer"; // always Windows mixer

    public static string Folder { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VolKnob");
    private static string FilePath => Path.Combine(Folder, "settings.json");
    private static readonly object SaveLock = new();
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>"VID:PID" of the device whose knob controls Spotify; null = learn from the first turn.</summary>
    public string? KnobKey { get; set; }
    public string? KnobName { get; set; }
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
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath), Json) ?? new Settings();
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
