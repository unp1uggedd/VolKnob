using System.Diagnostics;
using Microsoft.Win32;

namespace VolKnob;

/// <summary>
/// Tray application. Flow for each knob click:
///   1. Raw Input from the knob device moves everything the knob controls (apps in the
///      Windows mixer, Spotify via its Web API, the master volume).
///   2. The low-level hook swallows the matching Volume Up/Down key, and MasterGuard undoes
///      the master volume change where Windows handles the knob itself.
///   3. Volume keys from anything else (headset buttons, other keyboards, software) are
///      re-sent unchanged after a short wait, so they work as before.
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
    private VolumeKeyHook _hook;
    private readonly SpotifyClient _spotify;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 15 };
    private readonly List<(int Dir, long At)> _pendingKeys = new();  // hook saw a key, knob raw input not yet
    private long _lastKnobAt = long.MinValue / 2;
    private bool _paused;
    private string _lastRoute = "";

    private readonly System.Windows.Forms.Timer _updateTimer = new() { Interval = 30_000 }; // first check after 30 s
    private const int UpdateIntervalMs = 6 * 60 * 60 * 1000;                                 // then every 6 hours
    private bool _updating;
    private bool _updateHintShown;

    private readonly SynchronizationContext _ui;
    private readonly EventWaitHandle _showSignal;
    private readonly RegisteredWaitHandle _showWait;
    private MainForm? _window;

    /// <summary>Raised on the UI thread when a knob is turned (for the window's highlight).</summary>
    public event Action<KnobConfig>? KnobTurned;
    /// <summary>Raised when knobs are added, removed or re-targeted.</summary>
    public event Action? KnobsChanged;
    /// <summary>While true, the next unknown device that sends volume input is added as a knob.</summary>
    public bool LearningKnob { get; set; }

    internal Settings Settings => _settings;
    internal SpotifyClient Spotify => _spotify;

    public TrayApp(string? updatedTo = null, bool autostart = false)
    {
        _ui = SynchronizationContext.Current ?? throw new InvalidOperationException("Create on the UI thread");

        _spotify = new SpotifyClient(_settings)
        {
            Fallback = delta => MixerVolume.NudgeAsync(delta),
            MuteFallback = () => MixerVolume.ToggleMuteAsync(),
        };
        MixerVolume.MasterGuard.Start();
        _raw = new RawInputWindow();
        _raw.VolumeTurn += OnKnobActivity;
        _hook = new VolumeKeyHook { VolumeKeyDown = OnVolumeKey };
        _timer.Tick += (_, _) => FlushPending();

        _menu.Opening += (_, e) => { BuildMenu(); e.Cancel = false; };
        BuildMenu();

        _icon = new NotifyIcon { Icon = AppIcon.Small, ContextMenuStrip = _menu, Visible = true };
        UpdateTooltip();
        Log.Write($"Started v{Application.ProductVersion}. UI: {(L.IsRussian ? "ru" : "en")} " +
            $"({System.Globalization.CultureInfo.CurrentUICulture.Name}). Knobs: " +
            (_settings.Knobs.Count == 0 ? "not learned yet" : string.Join(", ", _settings.Knobs.Select(k => $"{k.Name} -> {string.Join("+", k.Targets)}"))));

        // A second launch (desktop shortcut, Start menu, exe) asks this instance to show its window.
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, Program.ShowEventName);
        _showWait = ThreadPool.RegisterWaitForSingleObject(_showSignal, (_, _) => _ui.Post(_ => ShowWindow(), null), null, -1, false);
        FixAutostartEntry();
        if (!_settings.DesktopShortcutOffered && Updater.CanSelfUpdate)
        {
            _settings.DesktopShortcutOffered = true;
            _settings.Save();
            DesktopShortcut.Create();
        }

        _icon.BalloonTipClicked += (_, _) =>
        {
            if (_updateHintShown) OpenReleasesPage();
            else if (_connectHintShown && !_spotify.IsConnected) ConnectSpotify();
            _connectHintShown = false;
            _updateHintShown = false;
        };
        _icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowWindow(); };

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
        if (updatedTo != null) return;
        if (!autostart) ShowWindow();
        else if (_settings.Knobs.Count == 0)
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
    // re-sent to Windows unchanged.
    //
    // The knob's Raw Input (one report per click) is what moves the chosen apps. The hook only
    // stops Windows from also moving the master volume. On recent Windows builds the knob's
    // volume reports never reach the hook at all (Windows handles them itself), so
    // MixerVolume.MasterGuard puts the master volume back instead.

    private void OnVolumeKey(int dir)
    {
        long now = Environment.TickCount64;
        _stats.Keys++;
        if (now - _lastKnobAt <= KnobRecentMs && _lastKnob != null)
        {
            // The knob's own key: the click was already routed from its Raw Input.
            if (_lastKnob.Targets.Count == 0) { _stats.Passed++; VolumeKeyHook.Inject(dir); }
            return;
        }
        _pendingKeys.Add((dir, now));
        _timer.Start();
    }

    private void OnKnobActivity(KnobDevice device, int dir)
    {
        if (_paused) return;

        var knob = _settings.Knobs.Find(k => k.Key == device.Key);
        if (knob == null && (_settings.Knobs.Count == 0 || LearningKnob))
        {
            bool first = _settings.Knobs.Count == 0;
            knob = new KnobConfig { Key = device.Key, Name = device.Name };
            _settings.Knobs.Add(knob);
            _settings.Save();
            LearningKnob = false;
            Log.Write($"Knob learned: {device.Name} [{device.Key}]");
            UpdateTooltip();
            KnobsChanged?.Invoke();
            if (_window != null) { /* the open window shows the new knob */ }
            else if (!first || _spotify.IsConnected)
                _icon.ShowBalloonTip(3000, "VolKnob",
                    L.T($"Knob found: {device.Name}", $"Крутилка найдена: {device.Name}"), ToolTipIcon.Info);
            else
                ShowConnectHint(L.T($"Knob found: {device.Name}. For now I change Spotify's volume in the Windows mixer.",
                    $"Крутилка найдена: {device.Name}. Пока меняю громкость Spotify в микшере Windows."));
        }
        if (knob == null) { _stats.OtherRaw++; return; } // not a knob: its keys get re-sent by FlushPending

        _lastKnob = knob;
        KnobTurned?.Invoke(knob);
        _stats.KnobRaw++;
        _lastKnobAt = Environment.TickCount64;

        if (knob.Targets.Count == 0)
        {
            // Nothing ticked: the knob works as the keyboard maker intended.
            foreach (var (pendingDir, _) in _pendingKeys) { _stats.Passed++; VolumeKeyHook.Inject(pendingDir); }
            _pendingKeys.Clear();
            LogStatsIfDue();
            return;
        }

        MixerVolume.MasterGuard.Protect(); // Windows may move the master volume by itself
        _pendingKeys.Clear();              // keys that arrived just before: the same click
        _stats.Routed++;
        Route(knob, dir);
        LogStatsIfDue();
    }

    private KnobConfig? _lastKnob;

    /// <summary>One knob click goes to everything the knob controls, by the same step.</summary>
    private void Route(KnobConfig knob, int dir)
    {
        var apps = new List<string>();
        bool master = false, spotifyApi = false;
        foreach (var target in knob.Targets)
        {
            if (target == Settings.TargetSystem) master = true;
            else if (KnobConfig.AppOf(target) is { } app) apps.Add(app);
            else if (target == Settings.TargetSpotify)
            {
                if (SpotifyUsesApi()) spotifyApi = true;
                else apps.Add(MixerVolume.SpotifyProcess);
            }
        }
        LogRoute(string.Join(", ", knob.Targets) + (spotifyApi ? " (spotify via api)" : ""));

        if (dir == Native.ActionMute)
        {
            if (spotifyApi) _spotify.ToggleMute();
            if (apps.Count > 0 || master) MixerVolume.ToggleMuteAsync(apps, master);
            return;
        }
        int delta = dir * _settings.StepPercent;
        if (spotifyApi) _spotify.Nudge(delta);
        if (apps.Count > 0 || master) MixerVolume.NudgeAsync(apps, master, delta);
    }

    private bool SpotifyUsesApi()
    {
        if (_spotify.CountryBlocked && _spotify.TemporarilyUnavailable && !_countryHintShown)
        {
            _countryHintShown = true; // once per session
            _icon.ShowBalloonTip(10000, L.T("Spotify API unavailable", "Spotify API недоступен"),
                CountryBlockedText(), ToolTipIcon.Warning);
        }
        return _settings.Mode == Settings.ModeAuto && _spotify.CanUse;
    }

    private void LogRoute(string route)
    {
        if (route != _lastRoute) { Log.Write("Knob route: " + route); _lastRoute = route; }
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
                  $"routed={_stats.Routed} toWindows={_stats.Passed} hookSeen={VolumeKeyHook.Seen}");
        _stats = default;
    }

    // ---- tray menu ----

    private void BuildMenu()
    {
        foreach (ToolStripItem old in _menu.Items.Cast<ToolStripItem>().ToList()) old.Dispose();
        _menu.Items.Clear();

        var open = Item(L.T("Open VolKnob", "Открыть VolKnob"), false, ShowWindow);
        open.Font = TrayMenu.BoldFont;
        open.Image = TrayMenu.Logo;
        _menu.Items.Add(open);
        _menu.Items.Add(new ToolStripMenuItem(KnobSummary()) { Enabled = false });
        _menu.Items.Add(new ToolStripSeparator());

        var mode = new ToolStripMenuItem(L.T("Spotify mode", "Режим Spotify"));
        mode.DropDownItems.Add(Item(L.T("Inside Spotify (Web API, Premium), otherwise mixer",
                "Внутри Spotify (Web API, нужен Premium), иначе микшер"),
            _settings.Mode == Settings.ModeAuto, () => SetMode(Settings.ModeAuto)));
        mode.DropDownItems.Add(Item(L.T("Always Windows mixer", "Всегда микшер Windows"),
            _settings.Mode == Settings.ModeMixer, () => SetMode(Settings.ModeMixer)));
        _menu.Items.Add(mode);

        var step = new ToolStripMenuItem(L.T("Volume step", "Шаг громкости"));
        foreach (int s in Settings.Steps)
            step.DropDownItems.Add(Item($"{s}%", _settings.StepPercent == s, () => { _settings.StepPercent = s; _settings.Save(); }));
        _menu.Items.Add(step);

        _menu.Items.Add(_spotify.IsConnected
            ? Item(L.T("Disconnect Spotify", "Отключить Spotify"), false, DisconnectSpotify)
            : Item(L.T("Connect Spotify…", "Подключить Spotify…"), false, ConnectSpotify));
        _menu.Items.Add(Item(string.IsNullOrEmpty(_settings.Proxy)
                ? L.T("Proxy for Spotify API…", "Прокси для Spotify API…")
                : L.T($"Proxy: {_settings.Proxy}…", $"Прокси: {_settings.Proxy}…"),
            !string.IsNullOrEmpty(_settings.Proxy), EditProxy));

        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(Item(L.T("Pause", "Пауза"), _paused, () => { _paused = !_paused; _hook.Enabled = !_paused; UpdateTooltip(); }));
        _menu.Items.Add(Item(L.T("Start with Windows", "Запускать вместе с Windows"), IsAutostart(), ToggleAutostart));
        _menu.Items.Add(Item(L.T("Desktop shortcut", "Ярлык на рабочем столе"), DesktopShortcut.Exists(), () =>
        {
            if (DesktopShortcut.Exists()) DesktopShortcut.Delete(); else DesktopShortcut.Create();
        }));
        _menu.Items.Add(Item(L.T("Update automatically", "Обновляться автоматически"), _settings.AutoUpdate, () =>
        {
            _settings.AutoUpdate = !_settings.AutoUpdate;
            _settings.Save();
        }));
        _menu.Items.Add(Item(L.T($"Check for updates (v{Updater.CurrentVersion})", $"Проверить обновления (v{Updater.CurrentVersion})"),
            false, async () => await CheckForUpdatesAsync(manual: true)));
        _menu.Items.Add(Item(L.T("Open settings folder", "Открыть папку настроек"), false,
            () => Process.Start(new ProcessStartInfo(Settings.Folder) { UseShellExecute = true })));
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(Item(L.T("Exit", "Выход"), false, ExitApp));
        TrayMenu.Style(_menu);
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
            : "VolKnob: " + KnobSummary();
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

    /// <summary>"Knob → Target" for the tray menu and tooltip.</summary>
    private string KnobSummary()
    {
        if (_settings.Knobs.Count == 0) return L.T("knob not detected yet — turn it", "крутилка не определена — покрутите её");
        return string.Join("; ", _settings.Knobs.Select(k => (_settings.Knobs.Count > 1 ? k.Name + " → " : "→ ") +
            (k.Targets.Count == 0 ? L.T("default (keyboard)", "по умолчанию (как у клавиатуры)")
                : string.Join(" + ", k.Targets.Select(TargetName)))));
    }

    /// <summary>Display names of mixer apps seen by the window, for menu / tooltip texts.</summary>
    internal readonly Dictionary<string, string> AppNames = new(StringComparer.OrdinalIgnoreCase);

    internal string TargetName(string target)
    {
        if (target == Settings.TargetSpotify) return "Spotify";
        if (target == Settings.TargetSystem) return L.T("Windows volume", "Громкость Windows");
        string app = target.StartsWith(Settings.AppPrefix) ? target[Settings.AppPrefix.Length..] : target;
        return AppNames.TryGetValue(app, out var name) ? name : app;
    }

    /// <summary>Ticks or unticks one target of a knob. No targets = the knob works as the keyboard intends.</summary>
    internal void ToggleKnobTarget(KnobConfig knob, string target)
    {
        if (!knob.Targets.Remove(target)) knob.Targets.Add(target);
        _settings.Save();
        Log.Write($"Knob {knob.Name} -> {(knob.Targets.Count == 0 ? "(keyboard default)" : string.Join(" + ", knob.Targets))}");
        UpdateTooltip();
        KnobsChanged?.Invoke();
    }

    internal void RemoveKnob(KnobConfig knob)
    {
        _settings.Knobs.Remove(knob);
        _settings.Save();
        if (_lastKnob == knob) _lastKnob = null;
        Log.Write($"Knob removed: {knob.Name}");
        UpdateTooltip();
        KnobsChanged?.Invoke();
    }

    internal void ConnectSpotifyFromWindow() => ConnectSpotify();
    internal void DisconnectSpotify() { _spotify.Disconnect(); UpdateTooltip(); }
    internal string SpotifyRouteDescription() => RouteDescription();
    internal bool Autostart { get => IsAutostart(); set { if (value != IsAutostart()) ToggleAutostart(); } }

    internal void ShowWindow()
    {
        if (_window == null || _window.IsDisposed)
        {
            _window = new MainForm(this);
            _window.FormClosed += (_, _) => { _window = null; LearningKnob = false; };
            _window.Show();
        }
        if (_window.WindowState == FormWindowState.Minimized) _window.WindowState = FormWindowState.Normal;
        _window.Activate();
    }

    private const string AutostartArg = "--autostart";

    /// <summary>Entries written before 0.6 have no --autostart, so the window would pop up at every boot.</summary>
    private static void FixAutostartEntry()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (key?.GetValue("VolKnob") is string value && !value.Contains(AutostartArg))
                key.SetValue("VolKnob", value.TrimEnd() + " " + AutostartArg); // keep whatever exe it points to
        }
        catch (Exception ex) { Log.Write("Autostart fix failed: " + ex.Message); }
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
        else key.SetValue("VolKnob", $"\"{Environment.ProcessPath}\" {AutostartArg}");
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
        _window?.Close();
        _showWait.Unregister(null);
        _showSignal.Dispose();
        _updateTimer.Dispose();
        _hook.Dispose();
        _raw.Dispose();
        _timer.Dispose();
        _icon.Visible = false;
        _icon.Dispose();
        ExitThread();
    }
}
