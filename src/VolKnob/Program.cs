namespace VolKnob;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        using var mutex = new Mutex(true, @"Local\VolKnob.SingleInstance", out bool created);
        if (!created)
        {
            MessageBox.Show("VolKnob уже запущен — его значок в трее.", "VolKnob",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        Application.ThreadException += (_, e) => Log.Write("UI error: " + e.Exception);
        ApplicationConfiguration.Initialize();
        Application.Run(new TrayApp());
    }
}
