using System.Diagnostics;
using System.Drawing.Drawing2D;
using Microsoft.Win32;

namespace VolKnob;

/// <summary>
/// Tray application. Flow for each knob click:
///   1. The low-level hook swallows Volume Up/Down so the system volume does not move.
///   2. Raw Input tells us which device sent it.
///   3. From the knob device → change Spotify volume (Web API or Windows mixer).
///      From anything else (headset buttons, media keys on another keyboard, software)
///      → the key is re-sent unchanged after a short wait, so it works as before.
/// </summary>
internal sealed class TrayApp : ApplicationContext
{
    private const long MatchWindowMs = 150;
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    private readonly Settings _settings = Settings.Load();
    private readonly NotifyIcon _icon;
    private readonly ContextMenuStrip _menu = new();
    private readonly RawInputWindow _raw;
    private readonly VolumeKeyHook _hook;
    private readonly SpotifyClient _spotify;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 15 };
    private readonly Dictionary<string, string> _seenDevices = new();
    private readonly List<(int Dir, long At)> _pendingKeys = new();  // hook saw a key, raw input not yet
    private readonly List<(int Dir, long At)> _knobCredits = new();  // knob raw input came before the hook
    private bool _paused;
    private string _lastRoute = "";

    public TrayApp()
    {
        if (_settings.KnobKey != null) _seenDevices[_settings.KnobKey] = _settings.KnobName ?? _settings.KnobKey;

        _spotify = new SpotifyClient(_settings)
        {
            Fallback = delta => MixerVolume.Nudge(delta),
            MuteFallback = () => MixerVolume.ToggleMute(),
        };
        _raw = new RawInputWindow();
        _raw.VolumeTurn += OnKnobTurn;
        _hook = new VolumeKeyHook { OnVolumeKeyDown = OnVolumeKey };
        _timer.Tick += (_, _) => FlushPending();

        _menu.Opening += (_, e) => { BuildMenu(); e.Cancel = false; };
        BuildMenu();

        _icon = new NotifyIcon { Icon = CreateIcon(), ContextMenuStrip = _menu, Visible = true };
        UpdateTooltip();
        Log.Write("Started. Knob: " + (_settings.KnobName ?? "not learned yet"));

        _icon.BalloonTipClicked += (_, _) =>
        {
            if (_connectHintShown && !_spotify.IsConnected) ConnectSpotify();
            _connectHintShown = false;
        };
        _icon.DoubleClick += (_, _) => { if (!_spotify.IsConnected) ConnectSpotify(); };

        if (_settings.KnobKey == null)
            _icon.ShowBalloonTip(5000, "VolKnob запущен",
                "Покрутите крутилку громкости на клавиатуре — я её запомню и буду менять громкость Spotify.",
                ToolTipIcon.Info);
        else if (!_spotify.IsConnected && _settings.Mode == Settings.ModeAuto)
            ShowConnectHint("Сейчас крутилка меняет громкость Spotify в микшере Windows.");
    }

    private bool _connectHintShown;

    private void ShowConnectHint(string prefix)
    {
        _connectHintShown = true;
        _icon.ShowBalloonTip(8000, "Подключите Spotify",
            prefix + " Нажмите сюда, чтобы крутилка двигала ползунок громкости внутри Spotify (нужен Premium).",
            ToolTipIcon.Info);
    }

    // ---- input routing ----

    private bool OnVolumeKey(int dir)
    {
        if (_paused) return false;
        long now = Environment.TickCount64;
        _knobCredits.RemoveAll(c => now - c.At > MatchWindowMs);
        int i = _knobCredits.FindIndex(c => c.Dir == dir);
        if (i >= 0)
        {
            _knobCredits.RemoveAt(i); // already handled as a knob turn
            return true;
        }
        _pendingKeys.Add((dir, now));
        _timer.Start();
        return true;
    }

    private void OnKnobTurn(KnobDevice device, int dir)
    {
        _seenDevices[device.Key] = device.Name;
        if (_paused) return;

        if (_settings.KnobKey == null)
        {
            _settings.KnobKey = device.Key;
            _settings.KnobName = device.Name;
            _settings.Save();
            Log.Write($"Knob learned: {device.Name} [{device.Key}]");
            UpdateTooltip();
            if (_spotify.IsConnected)
                _icon.ShowBalloonTip(3000, "VolKnob", $"Крутилка найдена: {device.Name}", ToolTipIcon.Info);
            else
                ShowConnectHint($"Крутилка найдена: {device.Name}. Пока меняю громкость Spotify в микшере Windows.");
        }
        if (device.Key != _settings.KnobKey) return; // not the knob: its key gets re-sent by FlushPending

        long now = Environment.TickCount64;
        int i = _pendingKeys.FindIndex(p => p.Dir == dir);
        if (i >= 0) _pendingKeys.RemoveAt(i);
        else { _knobCredits.Add((dir, now)); _timer.Start(); }

        bool useApi = _settings.Mode == Settings.ModeAuto && _spotify.CanUse;
        string route = useApi ? "api" : "mixer (" + RouteDescription() + ")";
        if (route != _lastRoute) { Log.Write("Knob route: " + route); _lastRoute = route; }

        if (dir == Native.ActionMute)
        {
            if (useApi) _spotify.ToggleMute();
            else MixerVolume.ToggleMute();
            return;
        }

        int delta = dir * _settings.StepPercent;
        if (useApi) _spotify.Nudge(delta);
        else MixerVolume.Nudge(delta);
    }

    private void FlushPending()
    {
        long now = Environment.TickCount64;
        for (int i = 0; i < _pendingKeys.Count;)
        {
            if (now - _pendingKeys[i].At >= MatchWindowMs)
            {
                int dir = _pendingKeys[i].Dir;
                _pendingKeys.RemoveAt(i);
                VolumeKeyHook.Inject(dir); // not from the knob: let Windows handle it as usual
            }
            else i++;
        }
        _knobCredits.RemoveAll(c => now - c.At > MatchWindowMs);
        if (_pendingKeys.Count == 0 && _knobCredits.Count == 0) _timer.Stop();
    }

    // ---- tray menu ----

    private void BuildMenu()
    {
        _menu.Items.Clear();

        _menu.Items.Add(new ToolStripMenuItem("Крутилка: " + (_settings.KnobName ?? "покрутите её, чтобы определить"))
            { Enabled = false });
        _menu.Items.Add(new ToolStripMenuItem("Громкость: " + RouteDescription()) { Enabled = false });
        _menu.Items.Add(new ToolStripSeparator());

        var devices = new ToolStripMenuItem("Устройство с крутилкой");
        foreach (var (key, name) in _seenDevices)
        {
            devices.DropDownItems.Add(Item($"{name}  ({key})", key == _settings.KnobKey, () =>
            {
                _settings.KnobKey = key;
                _settings.KnobName = name;
                _settings.Save();
                UpdateTooltip();
            }));
        }
        if (_seenDevices.Count > 0) devices.DropDownItems.Add(new ToolStripSeparator());
        devices.DropDownItems.Add(Item("Определить заново (покрутите крутилку)", false, () =>
        {
            _settings.KnobKey = null;
            _settings.KnobName = null;
            _settings.Save();
            UpdateTooltip();
        }));
        _menu.Items.Add(devices);

        var mode = new ToolStripMenuItem("Режим");
        mode.DropDownItems.Add(Item("Внутри Spotify (Web API, нужен Premium), иначе микшер",
            _settings.Mode == Settings.ModeAuto, () => SetMode(Settings.ModeAuto)));
        mode.DropDownItems.Add(Item("Всегда микшер Windows",
            _settings.Mode == Settings.ModeMixer, () => SetMode(Settings.ModeMixer)));
        _menu.Items.Add(mode);

        var step = new ToolStripMenuItem("Шаг громкости");
        foreach (int s in new[] { 1, 2, 3, 4, 5, 10 })
            step.DropDownItems.Add(Item($"{s}%", _settings.StepPercent == s, () => { _settings.StepPercent = s; _settings.Save(); }));
        _menu.Items.Add(step);

        _menu.Items.Add(_spotify.IsConnected
            ? Item("Отключить Spotify", false, () => { _spotify.Disconnect(); UpdateTooltip(); })
            : Item("Подключить Spotify…", false, ConnectSpotify));

        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(Item("Пауза", _paused, () => { _paused = !_paused; UpdateTooltip(); }));
        _menu.Items.Add(Item("Запускать вместе с Windows", IsAutostart(), ToggleAutostart));
        _menu.Items.Add(Item("Открыть папку настроек", false,
            () => Process.Start(new ProcessStartInfo(Settings.Folder) { UseShellExecute = true })));
        _menu.Items.Add(Item("Выход", false, ExitApp));
    }

    private static ToolStripMenuItem Item(string text, bool isChecked, Action onClick)
    {
        var item = new ToolStripMenuItem(text) { Checked = isChecked };
        item.Click += (_, _) => onClick();
        return item;
    }

    private string RouteDescription()
    {
        if (_settings.Mode == Settings.ModeMixer) return "микшер Windows";
        if (!_spotify.IsConnected) return "микшер Windows (Spotify не подключён)";
        if (_spotify.PremiumRequired) return "микшер Windows (для Web API нужен Premium)";
        return "внутри Spotify (Web API)";
    }

    private void SetMode(string mode)
    {
        _settings.Mode = mode;
        _settings.Save();
        UpdateTooltip();
    }

    private void UpdateTooltip()
    {
        string text = _paused
            ? "VolKnob — пауза"
            : $"VolKnob: {_settings.KnobName ?? "крутилка не определена"} → Spotify";
        _icon.Text = text.Length > 120 ? text[..120] : text;
    }

    private async void ConnectSpotify()
    {
        using (var form = new ClientIdForm(_settings.ClientId))
        {
            if (form.ShowDialog() != DialogResult.OK) return;
            _settings.ClientId = form.ClientId;
            _settings.Save();
        }

        try
        {
            var (name, premium) = await _spotify.ConnectAsync();
            if (premium && _settings.Mode != Settings.ModeAuto) SetMode(Settings.ModeAuto);
            _icon.ShowBalloonTip(4000, "Spotify подключён", premium
                ? $"Аккаунт {name}. Крутилка теперь двигает ползунок громкости в Spotify."
                : $"Аккаунт {name} без Premium — Spotify не даёт менять громкость через API, использую микшер Windows.",
                ToolTipIcon.Info);
        }
        catch (Exception ex)
        {
            Log.Write("Connect failed: " + ex.Message);
            MessageBox.Show("Не удалось подключить Spotify:\n\n" + ex.Message, "VolKnob",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        UpdateTooltip();
    }

    private static bool IsAutostart()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue("VolKnob") is string;
    }

    private static void ToggleAutostart()
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (key.GetValue("VolKnob") is string) key.DeleteValue("VolKnob", false);
        else key.SetValue("VolKnob", $"\"{Environment.ProcessPath}\"");
    }

    private void ExitApp()
    {
        _hook.Dispose();
        _raw.Dispose();
        _timer.Dispose();
        _icon.Visible = false;
        _icon.Dispose();
        ExitThread();
    }

    private static Icon CreateIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var ring = new SolidBrush(Color.FromArgb(225, 225, 225));
            using var face = new SolidBrush(Color.FromArgb(60, 60, 60));
            using var notch = new Pen(Color.FromArgb(240, 240, 240), 3.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.FillEllipse(ring, 1, 1, 30, 30);
            g.FillEllipse(face, 4, 4, 24, 24);
            g.DrawLine(notch, 16, 16, 23, 8);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }
}
