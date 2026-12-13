namespace VolKnob;

/// <summary>Asks for an optional proxy that Spotify API requests should go through.</summary>
internal sealed class ProxyForm : Form
{
    private readonly TextBox _proxy = new() { Width = 440 };

    /// <summary>Empty string = use the Windows system proxy.</summary>
    public string Proxy => _proxy.Text.Trim();

    public ProxyForm(string? current)
    {
        Text = L.T("VolKnob — proxy for Spotify API", "VolKnob — прокси для Spotify API");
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
                "If Spotify's Web API is not available in your country, VolKnob can send its requests " +
                "through the local proxy of your VPN client (v2rayN, Hiddify, Clash, NekoRay…). " +
                "Only VolKnob's requests to Spotify use it.\n\n" +
                "Examples:  http://127.0.0.1:10809   or   socks5://127.0.0.1:10808\n" +
                "Leave empty to use the Windows system proxy settings.",
                "Если Spotify Web API недоступен в вашей стране, VolKnob может отправлять запросы " +
                "через локальный прокси вашего VPN-клиента (v2rayN, Hiddify, Clash, NekoRay…). " +
                "Через него идут только запросы VolKnob к Spotify.\n\n" +
                "Примеры:  http://127.0.0.1:10809   или   socks5://127.0.0.1:10808\n" +
                "Оставьте пустым, чтобы использовать системные настройки прокси Windows."),
        });
        _proxy.Text = current ?? "";
        _proxy.Margin = new Padding(3, 10, 3, 3);
        layout.Controls.Add(_proxy);

        var buttons = new FlowLayoutPanel
        {
            AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Width = 446, Margin = new Padding(0, 14, 0, 0),
        };
        var ok = new Button { Text = L.T("Save", "Сохранить"), DialogResult = DialogResult.OK, AutoSize = true };
        var cancel = new Button { Text = L.T("Cancel", "Отмена"), DialogResult = DialogResult.Cancel, AutoSize = true };
        ok.Click += (_, _) =>
        {
            if (Proxy.Length == 0) return;
            bool valid = Uri.TryCreate(Proxy, UriKind.Absolute, out var uri)
                && uri.Scheme is "http" or "https" or "socks4" or "socks4a" or "socks5"
                && uri.Port > 0;
            if (!valid)
            {
                MessageBox.Show(this, L.T(
                        "Enter the proxy as scheme://host:port, for example socks5://127.0.0.1:10808",
                        "Укажите прокси в виде схема://адрес:порт, например socks5://127.0.0.1:10808"),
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
