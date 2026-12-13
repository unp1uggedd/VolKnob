namespace VolKnob;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // After a self-update the new exe is started by the old one, which is still exiting.
        string? updatedTo = args.Length >= 2 && args[0] == Updater.UpdatedArg ? args[1] : null;

        using var mutex = new Mutex(true, @"Local\VolKnob.SingleInstance", out bool created);
        if (!created && !(updatedTo != null && WaitForPreviousInstance(mutex)))
        {
            MessageBox.Show(L.T("VolKnob is already running — look for its icon in the system tray.",
                    "VolKnob уже запущен — его значок в трее."), "VolKnob",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        Application.ThreadException += (_, e) => Log.Write("UI error: " + e.Exception);
        ApplicationConfiguration.Initialize();
        Application.Run(new TrayApp(updatedTo));
    }

    private static bool WaitForPreviousInstance(Mutex mutex)
    {
        try { return mutex.WaitOne(TimeSpan.FromSeconds(15)); }
        catch (AbandonedMutexException) { return true; } // previous instance exited without releasing
    }
}
