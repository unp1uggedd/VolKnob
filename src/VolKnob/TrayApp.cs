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
    private const long MatchWindowMs = 400; // wait this long for knob raw input after a key
    private const long KnobRecentMs = 600;  // a key within this long after knob raw input is the knob's
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    private readonly Settings _settings = Settings.Load();
    private readonly NotifyIcon _icon;
    private readonly ContextMenuStrip _menu = new();
    private readonly RawInputWindow _raw;
    private readonly VolumeKeyHook _hook;
    private readonly SpotifyClient _spotify;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 15 };
    private readonly Dictionary<string, string> _seenDevices = new();
    private readonly List<(int Dir, long At)> _pendingKeys = new();  // hook saw a key, knob raw input not yet
    private long _lastKnobAt = long.MinValue / 2;
    private bool _paused;
    private string _lastRoute = "";

    private readonly System.Windows.Forms.Timer _updateTimer = new() { Interval = 30_000 }; // first check after 30 s
    private const int UpdateIntervalMs = 6 * 60 * 60 * 1000;                                 // then every 6 hours
    private bool _updating;
    private bool _updateHintShown;

    public TrayApp(string? updatedTo = null)
    {
        if (_settings.KnobKey != null) _seenDevices[_settings.KnobKey] = _settings.KnobName ?? _settings.KnobKey;

        _spotify = new SpotifyClient(_settings)
        {
            Fallback = delta => MixerVolume.NudgeAsync(delta),
            MuteFallback = () => MixerVolume.ToggleMuteAsync(),
        };
        _raw = new RawInputWindow();
        _raw.VolumeTurn += OnKnobActivity;
        _hook = new VolumeKeyHook { VolumeKeyDown = OnVolumeKey };
        _timer.Tick += (_, _) => FlushPending();

        _menu.Opening += (_, e) => { BuildMenu(); e.Cancel = false; };
        BuildMenu();

        _icon = new NotifyIcon { Icon = CreateIcon(), ContextMenuStrip = _menu, Visible = true };
        UpdateTooltip();
        Log.Write($"Started v{Application.ProductVersion}. UI: {(L.IsRussian ? "ru" : "en")} " +
            $"({System.Globalization.CultureInfo.CurrentUICulture.Name}). Knob: {_settings.KnobName ?? "not learned yet"}");

        _icon.BalloonTipClicked += (_, _) =>
        {
            if (_updateHintShown) OpenReleasesPage();
            else if (_connectHintShown && !_spotify.IsConnected) ConnectSpotify();
            _connectHintShown = false;
            _updateHintShown = false;
        };
        _icon.DoubleClick += (_, _) => { if (!_spotify.IsConnected) ConnectSpotify(); };

        Updater.CleanupOld();
        _updateTimer.Tick += async (_, _) =>
        {
            _updateTimer.Interval = UpdateIntervalMs;
            if (_settings.AutoUpdate) await CheckForUpdatesAsync(manual: false);
        };
        _updateTimer.Start();

        if (updatedTo != null)
        {
            Log.Write("Updated to v" + updatedTo);
            _icon.ShowBalloonTip(5000, "VolKnob",
                L.T($"Updated to version {updatedTo}.", $"Обновлено до версии {updatedTo}."), ToolTipIcon.Info);
        }
        else if (_settings.KnobKey == null)
            _icon.ShowBalloonTip(5000, L.T("VolKnob is running", "VolKnob запущен"),
                L.T("Turn the volume knob on your keyboard — I'll remember it and use it for Spotify's volume.",
                    "Покрутите крутилку громкости на клавиатуре — я её запомню и буду менять громкость Spotify."),
                ToolTipIcon.Info);
        else if (!_spotify.IsConnected && _settings.Mode == Settings.ModeAuto)
            ShowConnectHint(L.T("The knob currently changes Spotify's volume in the Windows mixer.",
                "Сейчас крутилка меняет громкость Spotify в микшере Windows."));
    }

    private bool _connectHintShown;

    private void ShowConnectHint(string prefix)
    {
        _connectHintShown = true;
        _icon.ShowBalloonTip(8000, L.T("Connect Spotify", "Подключите Spotify"),
            prefix + L.T(" Click here to make the knob move the volume slider inside Spotify (Premium required).",
                " Нажмите сюда, чтобы крутилка двигала ползунок громкости внутри Spotify (нужен Premium)."),
            ToolTipIcon.Info);
    }

    // ---- input routing ----
    //
    // Every swallowed volume key (from the hook) is counted exactly once. It belongs to the knob
    // if the knob device produced Raw Input shortly before or shortly after it; otherwise it is
    // re-sent to Windows unchanged. Raw Input only says "the knob is active right now": some
    // keyboards don't send a release between fast clicks, so its events can't be paired 1:1.

    private void OnVolumeKey(int dir)
    {
        long now = Environment.TickCount64;
        _stats.Keys++;
        _knobRawWithoutKeys = 0;
        if (now - _lastKnobAt <= KnobRecentMs)
        {
            _stats.Routed++;
            RouteToSpotify(dir);
            return;
        }
        _pendingKeys.Add((dir, now));
        _timer.Start();
    }

    private void OnKnobActivity(KnobDevice device, int dir)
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
                _icon.ShowBalloonTip(3000, "VolKnob",
                    L.T($"Knob found: {device.Name}", $"Крутилка найдена: {device.Name}"), ToolTipIcon.Info);
            else
                ShowConnectHint(L.T($"Knob found: {device.Name}. For now I change Spotify's volume in the Windows mixer.",
                    $"Крутилка найдена: {device.Name}. Пока меняю громкость Spotify в микшере Windows."));
        }
        if (device.Key != _settings.KnobKey) { _stats.OtherRaw++; return; } // its keys get re-sent by FlushPending

        _stats.KnobRaw++;
        _lastKnobAt = Environment.TickCount64;
        CheckHookAlive();
        foreach (var (pendingDir, _) in _pendingKeys) // keys that arrived just before the knob's raw input
        {
            _stats.Routed++;
            RouteToSpotify(pendingDir);
        }
        _pendingKeys.Clear();
        LogStatsIfDue();
    }

    private void RouteToSpotify(int dir)
    {
        bool useApi = _settings.Mode == Settings.ModeAuto && _spotify.CanUse;
        string route = useApi ? "api" : "mixer (" + RouteDescription() + ")";
        if (route != _lastRoute) { Log.Write("Knob route: " + route); _lastRoute = route; }

        if (_spotify.CountryBlocked && _spotify.TemporarilyUnavailable && !_countryHintShown)
        {
            _countryHintShown = true; // once per session
            _icon.ShowBalloonTip(10000, L.T("Spotify API unavailable", "Spotify API недоступен"),
                CountryBlockedText(), ToolTipIcon.Warning);
        }

        if (dir == Native.ActionMute)
        {
            if (useApi) _spotify.ToggleMute();
            else MixerVolume.ToggleMuteAsync();
            return;
        }

        int delta = dir * _settings.StepPercent;
        if (useApi) _spotify.Nudge(delta);
        else MixerVolume.NudgeAsync(delta);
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
                _stats.Passed++;
                VolumeKeyHook.Inject(dir); // not from the knob: let Windows handle it as usual
            }
            else i++;
        }
        if (_pendingKeys.Count == 0) _timer.Stop();
        LogStatsIfDue();
    }

    // The knob sends Raw Input AND volume keys. Knob activity with no keys reaching the hook
    // means Windows dropped the hook (it does that silently after a timeout): install it again.
    private int _knobRawWithoutKeys;
    private long _lastReinstall = long.MinValue / 2;

    private void CheckHookAlive()
    {
        if (++_knobRawWithoutKeys < 4) return;
        long now = Environment.TickCount64;
        if (now - _lastReinstall < 3000) return;
        _lastReinstall = now;
        _knobRawWithoutKeys = 0;
        Log.Write("Knob is active but no volume keys reach the hook: reinstalling the keyboard hook");
        _hook.Reinstall();
    }

    private struct InputStats { public int Keys, KnobRaw, OtherRaw, Routed, Passed; }
    private InputStats _stats;
    private long _lastStatsLog;

    /// <summary>At most every 10 s: what came in and where it went (for diagnosing other keyboards).</summary>
    private void LogStatsIfDue()
    {
        long now = Environment.TickCount64;
        if (now - _lastStatsLog < 10_000 || (_stats.Keys == 0 && _stats.KnobRaw == 0)) return;
        if (_pendingKeys.Count > 0) return; // wait until pending keys are decided
        _lastStatsLog = now;
        Log.Write($"Input: keys={_stats.Keys} knobRaw={_stats.KnobRaw} otherRaw={_stats.OtherRaw} " +
                  $"toSpotify={_stats.Routed} toWindows={_stats.Passed}");
        _stats = default;
    }

    // ---- tray menu ----

    private void BuildMenu()
    {
        _menu.Items.Clear();

        _menu.Items.Add(new ToolStripMenuItem(L.T("Knob: ", "Крутилка: ") +
            (_settings.KnobName ?? L.T("turn it to detect", "покрутите её, чтобы определить"))) { Enabled = false });
        _menu.Items.Add(new ToolStripMenuItem(L.T("Volume: ", "Громкость: ") + RouteDescription()) { Enabled = false });
        _menu.Items.Add(new ToolStripSeparator());

        var devices = new ToolStripMenuItem(L.T("Knob device", "Устройство с крутилкой"));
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
        devices.DropDownItems.Add(Item(L.T("Detect again (turn the knob)", "Определить заново (покрутите крутилку)"), false, () =>
        {
            _settings.KnobKey = null;
            _settings.KnobName = null;
            _settings.Save();
            UpdateTooltip();
        }));
        _menu.Items.Add(devices);

        var mode = new ToolStripMenuItem(L.T("Mode", "Режим"));
        mode.DropDownItems.Add(Item(L.T("Inside Spotify (Web API, Premium), otherwise mixer",
                "Внутри Spotify (Web API, нужен Premium), иначе микшер"),
            _settings.Mode == Settings.ModeAuto, () => SetMode(Settings.ModeAuto)));
        mode.DropDownItems.Add(Item(L.T("Always Windows mixer", "Всегда микшер Windows"),
            _settings.Mode == Settings.ModeMixer, () => SetMode(Settings.ModeMixer)));
        _menu.Items.Add(mode);

        var step = new ToolStripMenuItem(L.T("Volume step", "Шаг громкости"));
        foreach (int s in new[] { 1, 2, 3, 4, 5, 10 })
            step.DropDownItems.Add(Item($"{s}%", _settings.StepPercent == s, () => { _settings.StepPercent = s; _settings.Save(); }));
        _menu.Items.Add(step);

        _menu.Items.Add(_spotify.IsConnected
            ? Item(L.T("Disconnect Spotify", "Отключить Spotify"), false, () => { _spotify.Disconnect(); UpdateTooltip(); })
            : Item(L.T("Connect Spotify…", "Подключить Spotify…"), false, ConnectSpotify));
        _menu.Items.Add(Item(string.IsNullOrEmpty(_settings.Proxy)
                ? L.T("Proxy for Spotify API…", "Прокси для Spotify API…")
                : L.T($"Proxy: {_settings.Proxy}…", $"Прокси: {_settings.Proxy}…"),
            !string.IsNullOrEmpty(_settings.Proxy), EditProxy));

        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(Item(L.T("Pause", "Пауза"), _paused, () => { _paused = !_paused; _hook.Enabled = !_paused; UpdateTooltip(); }));
        _menu.Items.Add(Item(L.T("Start with Windows", "Запускать вместе с Windows"), IsAutostart(), ToggleAutostart));
        _menu.Items.Add(Item(L.T("Update automatically", "Обновляться автоматически"), _settings.AutoUpdate, () =>
        {
            _settings.AutoUpdate = !_settings.AutoUpdate;
            _settings.Save();
        }));
        _menu.Items.Add(Item(L.T($"Check for updates (v{Updater.CurrentVersion})", $"Проверить обновления (v{Updater.CurrentVersion})"),
            false, async () => await CheckForUpdatesAsync(manual: true)));
        _menu.Items.Add(Item(L.T("Open settings folder", "Открыть папку настроек"), false,
            () => Process.Start(new ProcessStartInfo(Settings.Folder) { UseShellExecute = true })));
        _menu.Items.Add(Item(L.T("Exit", "Выход"), false, ExitApp));
    }

    private static ToolStripMenuItem Item(string text, bool isChecked, Action onClick)
    {
        var item = new ToolStripMenuItem(text) { Checked = isChecked };
        item.Click += (_, _) => onClick();
        return item;
    }

    private string RouteDescription()
    {
        if (_settings.Mode == Settings.ModeMixer) return L.T("Windows mixer", "микшер Windows");
        if (!_spotify.IsConnected) return L.T("Windows mixer (Spotify not connected)", "микшер Windows (Spotify не подключён)");
        if (_spotify.PremiumRequired) return L.T("Windows mixer (Web API needs Premium)", "микшер Windows (для Web API нужен Premium)");
        if (_spotify.TemporarilyUnavailable)
            return _spotify.CountryBlocked
                ? L.T("Windows mixer (Spotify API blocked in your country — use a VPN or proxy)",
                    "микшер Windows (Spotify API недоступен в вашей стране — нужен VPN или прокси)")
                : L.T("Windows mixer (Spotify API temporarily unavailable)",
                    "микшер Windows (Spotify API временно недоступен)");
        return L.T("inside Spotify (Web API)", "внутри Spotify (Web API)");
    }

    private void EditProxy()
    {
        using var form = new ProxyForm(_settings.Proxy);
        if (form.ShowDialog() != DialogResult.OK) return;
        _settings.Proxy = form.Proxy.Length == 0 ? null : form.Proxy;
        _settings.Save();
        _spotify.ApplyProxy();
        _countryHintShown = false;
        Log.Write("Proxy set: " + (_settings.Proxy ?? "(system)"));
    }

    private bool _countryHintShown;

    private string CountryBlockedText() => L.T(
        "Spotify's Web API is not available from your country, so the knob changes Spotify's volume " +
        "in the Windows mixer instead. To move the slider inside Spotify, let VolKnob go through your VPN " +
        "(enable it for all apps or add VolKnob.exe) or set your VPN client's local proxy in " +
        "\"Proxy for Spotify API…\".",
        "Spotify Web API недоступен из вашей страны, поэтому крутилка меняет громкость Spotify " +
        "в микшере Windows. Чтобы двигался ползунок внутри Spotify, пустите VolKnob через VPN " +
        "(включите VPN для всех программ или добавьте VolKnob.exe) или укажите локальный прокси " +
        "VPN-клиента в пункте «Прокси для Spotify API…».");

    private void SetMode(string mode)
    {
        _settings.Mode = mode;
        _settings.Save();
        UpdateTooltip();
    }

    private void UpdateTooltip()
    {
        string text = _paused
            ? L.T("VolKnob — paused", "VolKnob — пауза")
            : $"VolKnob: {_settings.KnobName ?? L.T("knob not detected yet", "крутилка не определена")} → Spotify";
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
            var (name, premium, countryBlocked) = await _spotify.ConnectAsync();
            if (premium && _settings.Mode != Settings.ModeAuto) SetMode(Settings.ModeAuto);
            if (countryBlocked)
            {
                _countryHintShown = true;
                MessageBox.Show(L.T("Spotify account connected, but:\n\n", "Аккаунт Spotify подключён, но:\n\n") +
                    CountryBlockedText(), "VolKnob", MessageBoxButtons.OK, MessageBoxIcon.Information);
                UpdateTooltip();
                return;
            }
            _icon.ShowBalloonTip(4000, L.T("Spotify connected", "Spotify подключён"), premium
                ? L.T($"Account {name}. The knob now moves Spotify's volume slider.",
                    $"Аккаунт {name}. Крутилка теперь двигает ползунок громкости в Spotify.")
                : L.T($"Account {name} has no Premium — Spotify doesn't allow volume control via the API, using the Windows mixer.",
                    $"Аккаунт {name} без Premium — Spotify не даёт менять громкость через API, использую микшер Windows."),
                ToolTipIcon.Info);
        }
        catch (Exception ex)
        {
            Log.Write("Connect failed: " + ex.Message);
            MessageBox.Show(L.T("Could not connect Spotify:\n\n", "Не удалось подключить Spotify:\n\n") + ex.Message, "VolKnob",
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

    private async Task CheckForUpdatesAsync(bool manual)
    {
        if (_updating) return;
        _updating = true;
        try
        {
            var release = await Updater.CheckAsync();
            if (release == null)
            {
                if (manual)
                    _icon.ShowBalloonTip(3000, "VolKnob",
                        L.T($"You have the latest version ({Updater.CurrentVersion}).",
                            $"У вас последняя версия ({Updater.CurrentVersion})."), ToolTipIcon.Info);
                return;
            }

            Log.Write($"Update available: {release.Tag}");
            if (!Updater.CanSelfUpdate)
            {
                _updateHintShown = true;
                _icon.ShowBalloonTip(8000, L.T("Update available", "Доступно обновление"),
                    L.T($"VolKnob {release.Tag} is available. Click to open the download page.",
                        $"Вышел VolKnob {release.Tag}. Нажмите, чтобы открыть страницу загрузки."), ToolTipIcon.Info);
                return;
            }

            string exe = await Updater.InstallAsync(release);
            Log.Write($"Installed {release.Tag}, restarting");
            Updater.Restart(exe, release.Version);
            ExitApp();
        }
        catch (Exception ex)
        {
            Log.Write("Update failed: " + ex.Message);
            if (manual)
            {
                _updateHintShown = true;
                _icon.ShowBalloonTip(8000, L.T("Update failed", "Не удалось обновиться"),
                    L.T("Click to open the download page. Details are in the log.",
                        "Нажмите, чтобы открыть страницу загрузки. Подробности — в журнале."), ToolTipIcon.Warning);
            }
        }
        finally { _updating = false; }
    }

    private static void OpenReleasesPage() =>
        Process.Start(new ProcessStartInfo(Updater.ReleasesUrl) { UseShellExecute = true });

    private void ExitApp()
    {
        _updateTimer.Dispose();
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
