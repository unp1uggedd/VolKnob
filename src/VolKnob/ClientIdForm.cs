using System.Diagnostics;
using System.Text.RegularExpressions;

namespace VolKnob;

/// <summary>Asks for the Client ID of the user's own Spotify developer app.</summary>
internal sealed class ClientIdForm : Form
{
    private readonly TextBox _clientId = new() { Width = 440 };
    public string ClientId => _clientId.Text.Trim();

    public ClientIdForm(string? current)
    {
        Text = L.T("VolKnob — connect Spotify", "VolKnob — подключение Spotify");
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(12);
        Font = SystemFonts.MessageBoxFont ?? Font;

        var layout = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Dock = DockStyle.Fill,
        };

        layout.Controls.Add(new Label
        {
            AutoSize = true,
            MaximumSize = new Size(460, 0),
            Text = L.T(
                "To let the knob move the volume slider inside Spotify you need Spotify Premium " +
                "and your own (free) Spotify developer app:\n\n" +
                "1. Open the developer dashboard and click \"Create app\".\n" +
                "2. Use any name and description. Add the address below to \"Redirect URIs\", " +
                "tick \"Web API\" and save.\n" +
                "3. Copy the \"Client ID\" from the app settings and paste it here.",
                "Чтобы крутилка двигала ползунок громкости внутри Spotify, нужен Spotify Premium " +
                "и своё (бесплатное) приложение разработчика Spotify:\n\n" +
                "1. Откройте панель разработчика и нажмите «Create app».\n" +
                "2. Название и описание — любые. В «Redirect URIs» добавьте адрес ниже, " +
                "отметьте «Web API» и сохраните.\n" +
                "3. Скопируйте «Client ID» из настроек приложения и вставьте сюда."),
        });

        var link = new LinkLabel { AutoSize = true, Text = "developer.spotify.com/dashboard", Margin = new Padding(3, 6, 3, 0) };
        link.LinkClicked += (_, _) => Process.Start(new ProcessStartInfo("https://developer.spotify.com/dashboard") { UseShellExecute = true });
        layout.Controls.Add(link);

        layout.Controls.Add(new Label { AutoSize = true, Text = "Redirect URI:", Margin = new Padding(3, 12, 3, 0) });
        var uriRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        var uri = new TextBox { ReadOnly = true, Text = SpotifyClient.RedirectUri, Width = 340 };
        var copy = new Button { Text = L.T("Copy", "Копировать"), AutoSize = true };
        copy.Click += (_, _) => Clipboard.SetText(SpotifyClient.RedirectUri);
        uriRow.Controls.Add(uri);
        uriRow.Controls.Add(copy);
        layout.Controls.Add(uriRow);

        layout.Controls.Add(new Label { AutoSize = true, Text = "Client ID:", Margin = new Padding(3, 12, 3, 0) });
        _clientId.Text = current ?? "";
        layout.Controls.Add(_clientId);

        var buttons = new FlowLayoutPanel
        {
            AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Width = 446, Margin = new Padding(0, 14, 0, 0),
        };
        var ok = new Button { Text = L.T("Connect", "Подключить"), DialogResult = DialogResult.OK, AutoSize = true };
        var cancel = new Button { Text = L.T("Cancel", "Отмена"), DialogResult = DialogResult.Cancel, AutoSize = true };
        ok.Click += (_, _) =>
        {
            if (!Regex.IsMatch(ClientId, "^[0-9a-fA-F]{32}$"))
            {
                MessageBox.Show(this, L.T("A Client ID is 32 characters (digits and letters a–f). Copy it from the Spotify dashboard.",
                    "Client ID — это 32 символа (цифры и буквы a–f). Скопируйте его из панели Spotify."),
                    "VolKnob", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                DialogResult = DialogResult.None;
            }
        };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(ok);
        layout.Controls.Add(buttons);

        Controls.Add(layout);
        AcceptButton = ok;
        CancelButton = cancel;
    }
}
