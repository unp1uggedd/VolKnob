namespace VolKnob;

internal static class Program
{
    // VOLKNOB_INSTANCE lets a second copy run side by side (testing a build while VolKnob runs).
    private static readonly string Suffix = Environment.GetEnvironmentVariable("VOLKNOB_INSTANCE") is { Length: > 0 } v ? "." + v : "";
    public static readonly string ShowEventName = @"Local\VolKnob.Show" + Suffix;

    [STAThread]
    private static void Main(string[] args)
    {
        // After a self-update the new exe is started by the old one, which is still exiting.
        string? updatedTo = args.Length >= 2 && args[0] == Updater.UpdatedArg ? args[1] : null;

        bool autostart = args.Contains("--autostart");

        using var mutex = new Mutex(true, @"Local\VolKnob.SingleInstance" + Suffix, out bool created);
        if (!created && !(updatedTo != null && WaitForPreviousInstance(mutex)))
        {
            // Already running: bring up its window instead (desktop shortcut, second launch).
            try
            {
                using var show = EventWaitHandle.OpenExisting(ShowEventName);
                if (!autostart) show.Set();
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                MessageBox.Show(L.T("VolKnob is already running — look for its icon in the system tray.",
                        "VolKnob уже запущен — его значок в трее."), "VolKnob",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            return;
        }

        Application.ThreadException += (_, e) => Log.Write("UI error: " + e.Exception);
        ApplicationConfiguration.Initialize();
        Application.Run(new TrayApp(updatedTo, autostart));
    }

    private static bool WaitForPreviousInstance(Mutex mutex)
    {
        try { return mutex.WaitOne(TimeSpan.FromSeconds(15)); }
        catch (AbandonedMutexException) { return true; } // previous instance exited without releasing
    }
}
