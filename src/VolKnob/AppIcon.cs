using System.Runtime.InteropServices;

namespace VolKnob;

/// <summary>The app icon (app.ico, embedded) for the tray and windows.</summary>
internal static class AppIcon
{
    private static Stream Open() =>
        typeof(AppIcon).Assembly.GetManifestResourceStream("VolKnob.app.ico")
        ?? throw new InvalidOperationException("app.ico resource missing");

    public static Icon Small
    {
        get { using var s = Open(); return new Icon(s, SystemInformation.SmallIconSize); }
    }

    public static Icon Large
    {
        get { using var s = Open(); return new Icon(s); }
    }
}

/// <summary>"VolKnob" shortcut on the user's desktop, pointing at the running exe.</summary>
internal static class DesktopShortcut
{
    private static string PathOnDesktop => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "VolKnob.lnk");

    public static bool Exists() => File.Exists(PathOnDesktop);

    public static void Create()
    {
        string? exe = Environment.ProcessPath;
        if (exe == null) return;
        object? shell = null;
        try
        {
            var type = Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException("WScript.Shell missing");
            shell = Activator.CreateInstance(type);
            dynamic link = ((dynamic)shell!).CreateShortcut(PathOnDesktop);
            link.TargetPath = exe;
            link.WorkingDirectory = Path.GetDirectoryName(exe);
            link.IconLocation = exe + ",0";
            link.Description = L.T("VolKnob — volume knob settings", "VolKnob — настройки крутилки громкости");
            link.Save();
            Marshal.FinalReleaseComObject(link);
            Log.Write("Desktop shortcut created");
        }
        catch (Exception ex) { Log.Write("Desktop shortcut failed: " + ex.Message); }
        finally { if (shell != null) Marshal.FinalReleaseComObject(shell); }
    }

    public static void Delete()
    {
        try { File.Delete(PathOnDesktop); Log.Write("Desktop shortcut removed"); }
        catch (Exception ex) { Log.Write("Desktop shortcut remove failed: " + ex.Message); }
    }
}
