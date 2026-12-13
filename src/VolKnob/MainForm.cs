using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace VolKnob;

/// <summary>Dark, minimal colours of the VolKnob window.</summary>
internal static class Theme
{
    public static readonly Color Back = Color.FromArgb(15, 17, 21);
    public static readonly Color Surface = Color.FromArgb(23, 26, 32);
    public static readonly Color SurfaceHover = Color.FromArgb(29, 33, 41);
    public static readonly Color Selected = Color.FromArgb(30, 31, 58);
    public static readonly Color Border = Color.FromArgb(38, 42, 51);
    public static readonly Color Text = Color.FromArgb(231, 233, 238);
    public static readonly Color Sub = Color.FromArgb(138, 146, 163);
    public static readonly Color Accent = Color.FromArgb(99, 102, 241);
    public static readonly Color Accent2 = Color.FromArgb(168, 85, 247);
    public static readonly Color Track = Color.FromArgb(44, 48, 58);

    public static Color Mix(Color a, Color b, float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return Color.FromArgb(
            (int)(a.A + (b.A - a.A) * t), (int)(a.R + (b.R - a.R) * t),
            (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
    }

    private static string? _glyphFamily;
    /// <summary>"Segoe Fluent Icons" on Windows 11, "Segoe MDL2 Assets" on Windows 10.</summary>
    public static string GlyphFamily => _glyphFamily ??=
        FontFamily.Families.Any(f => f.Name == "Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";

    public static GraphicsPath Rounded(RectangleF r, float radius)
    {
        float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] private static extern int SetWindowTheme(IntPtr hwnd, string? app, string? idList);

    /// <summary>Dark title bar (Windows 10 2004+ / 11) and caption colour (Windows 11).</summary>
    public static void DarkTitleBar(IntPtr hwnd)
    {
        int on = 1;
        DwmSetWindowAttribute(hwnd, 20, ref on, 4); // DWMWA_USE_IMMERSIVE_DARK_MODE
        int caption = Back.R | Back.G << 8 | Back.B << 16;
        DwmSetWindowAttribute(hwnd, 35, ref caption, 4); // DWMWA_CAPTION_COLOR
    }

    /// <summary>Dark scrollbars for a scrollable control.</summary>
    public static void DarkScrollbars(Control control) => SetWindowTheme(control.Handle, "DarkMode_Explorer", null);
}

/// <summary>Something that moves a little on every animation frame.</summary>
internal interface IAnimated
{
    /// <returns>false once it has reached its target (then it stops getting frames).</returns>
    bool Animate(float seconds);
}

/// <summary>
/// One shared ~60 fps timer for all animations in the window. It only runs while something
/// is moving, so an idle window costs nothing.
/// </summary>
internal static class Animator
{
    private static readonly HashSet<IAnimated> Active = new();
    private static readonly System.Windows.Forms.Timer Timer = new() { Interval = 15 };
    private static long _last;

    static Animator() => Timer.Tick += (_, _) => Tick();

    public static void Start(IAnimated item)
    {
        if (!Active.Add(item) || Timer.Enabled) return;
        _last = Environment.TickCount64;
        Timer.Start();
    }

    private static void Tick()
    {
        long now = Environment.TickCount64;
        float dt = Math.Min(0.05f, (now - _last) / 1000f);
        _last = now;
        foreach (var item in Active.ToList())
            if (item is Control { IsDisposed: true } || !item.Animate(dt)) Active.Remove(item);
        if (Active.Count == 0) Timer.Stop();
    }

    /// <summary>Eases a value towards its target (exponential, frame-rate independent).</summary>
    public static float Approach(float current, float target, float seconds, float speed = 14f)
    {
        float next = current + (target - current) * (1f - MathF.Exp(-speed * seconds));
        return MathF.Abs(target - next) < 0.003f ? target : next;
    }
}

/// <summary>
/// The VolKnob window: Spotify, the master volume and every app in the Windows volume mixer.
/// Tick one or several of them: the knob changes all ticked ones by the same step.
/// Created when opened, disposed when closed.
/// </summary>
internal sealed class MainForm : Form, IAnimated
{
    private readonly TrayApp _app;
    private readonly FlowLayoutPanel _knobBar = new()
    {
        AutoSize = true, Dock = DockStyle.Top, WrapContents = true, Padding = new Padding(18, 2, 18, 2), BackColor = Theme.Back,
    };
    private readonly Label _hint = new() { AutoSize = true, Dock = DockStyle.Top, Padding = new Padding(20, 4, 20, 8), ForeColor = Theme.Sub };
    private readonly FlowLayoutPanel _rows = new()
    {
        Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true,
        Padding = new Padding(16, 2, 16, 8), BackColor = Theme.Back,
    };
    private readonly Label _spotifyStatus = new() { AutoSize = true, ForeColor = Theme.Sub, Margin = new Padding(0, 4, 6, 0) };
    private readonly LinkLabel _spotifyLink = new()
    {
        AutoSize = true, LinkColor = Color.FromArgb(165, 168, 255), ActiveLinkColor = Theme.Text,
        LinkBehavior = LinkBehavior.HoverUnderline, Margin = new Padding(0, 4, 0, 0),
    };
    private readonly Label _stepValue = new() { AutoSize = false, Width = 44, Height = 26, TextAlign = ContentAlignment.MiddleCenter, ForeColor = Theme.Text };
    private readonly ToggleSwitch _autostart = new() { Margin = new Padding(0, 3, 8, 0) };
    private readonly System.Windows.Forms.Timer _refresh = new() { Interval = 700 };
    private readonly Dictionary<string, TargetRow> _rowById = new();
    private readonly Dictionary<string, Image> _icons = new(StringComparer.OrdinalIgnoreCase);
    private readonly Bitmap _logo;
    private KnobConfig? _knob;
    private bool _refreshing;

    public MainForm(TrayApp app)
    {
        _app = app;
        _knob = app.Settings.Knobs.FirstOrDefault();
        using (var big = new Icon(AppIcon.Large, 256, 256)) _logo = big.ToBitmap();

        Text = "VolKnob";
        Icon = AppIcon.Large;
        Font = new Font("Segoe UI", 9.75f);
        AutoScaleDimensions = new SizeF(96f, 96f);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(470, 640);
        MinimumSize = new Size(420, 460);
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Theme.Back;
        ForeColor = Theme.Text;
        Opacity = 0; // fades in when shown

        var header = new HeaderPanel(_logo) { Dock = DockStyle.Top, Height = 88 };

        // ---- footer ----
        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, AutoSize = true, WrapContents = true, BackColor = Theme.Surface,
            Padding = new Padding(18, 12, 18, 14),
        };
        _spotifyLink.LinkClicked += (_, _) =>
        {
            if (app.Spotify.IsConnected) app.DisconnectSpotify(); else app.ConnectSpotifyFromWindow();
            UpdateFooter();
        };
        var spotifyLine = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, 10), BackColor = Theme.Surface };
        spotifyLine.Controls.AddRange(new Control[] { _spotifyStatus, _spotifyLink });
        footer.Controls.Add(spotifyLine);
        footer.SetFlowBreak(spotifyLine, true);

        var stepLabel = new Label { Text = L.T("Step", "Шаг"), AutoSize = true, ForeColor = Theme.Sub, Margin = new Padding(0, 5, 8, 0) };
        var minus = new FlatIconButton("−") { Margin = new Padding(0, 0, 0, 0) };
        var plus = new FlatIconButton("+") { Margin = new Padding(0, 0, 24, 0) };
        int[] steps = Settings.Steps;
        void SetStep(int dir)
        {
            int i = Array.IndexOf(steps, app.Settings.StepPercent);
            if (i < 0) i = 3;
            i = Math.Clamp(i + dir, 0, steps.Length - 1);
            app.Settings.StepPercent = steps[i];
            app.Settings.Save();
            _stepValue.Text = $"{steps[i]}%";
        }
        minus.Click += (_, _) => SetStep(-1);
        plus.Click += (_, _) => SetStep(+1);
        _stepValue.Text = $"{app.Settings.StepPercent}%";
        _stepValue.Margin = new Padding(2, 0, 2, 0);

        _autostart.Checked = app.Autostart;
        _autostart.CheckedChanged += (_, _) => app.Autostart = _autostart.Checked;
        var autostartLabel = new Label
        {
            Text = L.T("Start with Windows", "Запуск с Windows"), AutoSize = true, ForeColor = Theme.Sub,
            Margin = new Padding(0, 5, 0, 0), Cursor = Cursors.Hand,
        };
        autostartLabel.Click += (_, _) => _autostart.Checked = !_autostart.Checked;
        footer.Controls.AddRange(new Control[] { stepLabel, minus, _stepValue, plus, _autostart, autostartLabel });

        var line = new Panel { Dock = DockStyle.Bottom, Height = 1, BackColor = Theme.Border };

        // Dock order: the last added docks first.
        Controls.Add(_rows);
        Controls.Add(_hint);
        Controls.Add(_knobBar);
        Controls.Add(header);
        Controls.Add(line);
        Controls.Add(footer);

        _rows.Resize += (_, _) => FitRows();
        Resize += (_, _) => _hint.MaximumSize = new Size(Math.Max(100, ClientSize.Width), 0);
        _refresh.Tick += async (_, _) => await RefreshMixerAsync();
        app.KnobTurned += OnKnobTurned;
        app.KnobsChanged += OnKnobsChanged;

        BuildKnobBar();
        UpdateFooter();
        _ = RefreshMixerAsync();
        _refresh.Start();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.DarkTitleBar(Handle);
        Theme.DarkScrollbars(_rows);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        ActiveControl = null; // no focus rectangle on the first link
        Animator.Start(this);
    }

    bool IAnimated.Animate(float seconds)
    {
        Opacity = Math.Min(1.0, Opacity + seconds / 0.18);
        return Opacity < 1.0;
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _refresh.Dispose();
        _app.KnobTurned -= OnKnobTurned;
        _app.KnobsChanged -= OnKnobsChanged;
        foreach (var image in _icons.Values) image.Dispose();
        _logo.Dispose();
        base.OnFormClosed(e);
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        UpdateFooter();
        _autostart.Checked = _app.Autostart;
    }

    // ---- knobs ----

    private void OnKnobTurned(KnobConfig knob)
    {
        if (_knob == knob) return;
        _knob = knob; // show the knob that was just turned
        BuildKnobBar();
        ApplySelection();
    }

    private void OnKnobsChanged()
    {
        if (_knob == null || !_app.Settings.Knobs.Contains(_knob)) _knob = _app.Settings.Knobs.LastOrDefault();
        BuildKnobBar();
        ApplySelection();
    }

    private void BuildKnobBar()
    {
        _knobBar.SuspendLayout();
        foreach (Control c in _knobBar.Controls.Cast<Control>().ToList()) c.Dispose();
        var knobs = _app.Settings.Knobs;
        foreach (var knob in knobs)
        {
            var chip = new Chip(knob.Name, knob == _knob) { Margin = new Padding(0, 0, 8, 6) };
            chip.Click += (_, _) => { _knob = knob; BuildKnobBar(); ApplySelection(); };
            _knobBar.Controls.Add(chip);
        }

        LinkLabel Link(string text, Color color)
        {
            var link = new LinkLabel
            {
                Text = text, AutoSize = true, LinkColor = color, ActiveLinkColor = Theme.Text,
                LinkBehavior = LinkBehavior.HoverUnderline, Margin = new Padding(2, 6, 12, 6),
            };
            return link;
        }

        if (knobs.Count > 0)
        {
            var add = Link(_app.LearningKnob ? L.T("Cancel", "Отмена") : L.T("+ Add a knob", "+ Добавить крутилку"),
                Color.FromArgb(165, 168, 255));
            add.LinkClicked += (_, _) => { _app.LearningKnob = !_app.LearningKnob; BuildKnobBar(); };
            _knobBar.Controls.Add(add);
        }
        if (_knob != null && !_app.LearningKnob)
        {
            var forget = Link(L.T("Forget", "Забыть"), Theme.Sub);
            forget.LinkClicked += (_, _) =>
            {
                if (MessageBox.Show(this, L.T($"Forget the knob \"{_knob.Name}\"? Its keys will change the system volume again.",
                        $"Забыть крутилку «{_knob.Name}»? Её клавиши снова будут менять громкость системы."),
                        "VolKnob", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK)
                    _app.RemoveKnob(_knob);
            };
            _knobBar.Controls.Add(forget);
        }
        _knobBar.ResumeLayout();

        _hint.Text = knobs.Count == 0
            ? L.T("Turn the volume knob on your keyboard — VolKnob will find it. Spotify is the default.",
                "Покрутите крутилку громкости на клавиатуре — VolKnob её найдёт. По умолчанию — Spotify.")
            : _app.LearningKnob
                ? L.T("Turn the knob you want to add…", "Покрутите крутилку, которую нужно добавить…")
                : _knob != null && _knob.Targets.Count == 0
                    ? L.T("Nothing ticked: the knob works as the keyboard maker intended.",
                        "Ничего не отмечено: крутилка работает как задумано производителем.")
                    : L.T("Tick one or more — the knob turns them together.",
                        "Отметьте одно или несколько — крутилка меняет их вместе.");
        _hint.ForeColor = knobs.Count == 0 || _app.LearningKnob ? Color.FromArgb(165, 168, 255) : Theme.Sub;
    }

    // ---- mixer rows ----

    private async Task RefreshMixerAsync()
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            var snapshot = await Task.Run(MixerVolume.Snapshot);
            if (IsDisposed) return;
            UpdateRows(snapshot.Apps, snapshot.Master, snapshot.MasterMuted);
        }
        catch (Exception ex) { Log.Write("Window refresh error: " + ex.Message); }
        finally { _refreshing = false; }
    }

    private void UpdateRows(List<MixerApp> apps, float? master, bool masterMuted)
    {
        foreach (var a in apps) _app.AppNames[a.ProcessName] = a.DisplayName;

        var spotify = apps.Find(a => a.ProcessName.Equals(MixerVolume.SpotifyProcess, StringComparison.OrdinalIgnoreCase));
        bool api = _app.Settings.Mode == Settings.ModeAuto && _app.Spotify.CanUse;
        var wanted = new List<(string Id, string Title, string Subtitle, float? Volume, bool Muted, Func<Image?> Icon)>
        {
            (Settings.TargetSpotify, "Spotify",
                api ? L.T("Slider inside Spotify (Web API)", "Ползунок внутри Spotify (Web API)")
                    : L.T("Spotify's slider in the Windows mixer", "Ползунок Spotify в микшере Windows")
                      + (spotify == null ? L.T(" · not playing", " · сейчас без звука") : ""),
                api ? null : spotify?.Volume, spotify?.Muted ?? false,
                () => spotify?.ExePath is { } p ? AppImage(p) : Glyph("")),
            (Settings.TargetSystem, L.T("Windows volume", "Громкость Windows"),
                L.T("All sounds of the computer", "Все звуки компьютера"), master, masterMuted, () => Glyph("")),
        };
        foreach (var a in apps)
        {
            if (a == spotify) continue;
            wanted.Add((Settings.AppPrefix + a.ProcessName, a.DisplayName, a.ProcessName + ".exe", a.Volume, a.Muted,
                () => a.ExePath is { } p ? AppImage(p) : Glyph("")));
        }
        // Chosen apps that aren't playing right now stay in the list.
        foreach (var target in _app.Settings.Knobs.SelectMany(k => k.Targets).Distinct())
        {
            if (KnobConfig.AppOf(target) is not { } name || wanted.Exists(w => w.Id == target)) continue;
            wanted.Add((target, _app.TargetName(target), name + ".exe" + L.T(" · not playing now", " · сейчас без звука"),
                null, false, () => Glyph("")));
        }

        bool sameOrder = wanted.Count == _rows.Controls.Count &&
                         wanted.Select(w => w.Id).SequenceEqual(_rows.Controls.Cast<TargetRow>().Select(r => r.TargetId));
        if (!sameOrder) _rows.SuspendLayout();
        var keep = new HashSet<string>();
        for (int i = 0; i < wanted.Count; i++)
        {
            var w = wanted[i];
            keep.Add(w.Id);
            if (!_rowById.TryGetValue(w.Id, out var row))
            {
                row = new TargetRow(w.Id) { Image = w.Icon() };
                row.Click += (_, _) => ToggleTarget(row.TargetId);
                _rowById[w.Id] = row;
            }
            bool changed = row.Title != w.Title || row.Subtitle != w.Subtitle || row.IsMuted != w.Muted;
            row.Title = w.Title;
            row.Subtitle = w.Subtitle;
            row.IsMuted = w.Muted;
            row.Volume = w.Volume; // animates by itself
            if (w.Id == Settings.TargetSpotify && spotify?.ExePath != null && !row.HasRealIcon)
            {
                row.Image = w.Icon();
                row.HasRealIcon = true;
                changed = true;
            }
            if (!sameOrder)
            {
                if (row.Parent != _rows) _rows.Controls.Add(row);
                _rows.Controls.SetChildIndex(row, i);
            }
            if (changed) row.Invalidate();
        }
        foreach (var id in _rowById.Keys.Where(k => !keep.Contains(k)).ToList())
        {
            _rows.Controls.Remove(_rowById[id]);
            _rowById[id].Dispose();
            _rowById.Remove(id);
        }
        if (!sameOrder) { FitRows(); _rows.ResumeLayout(); }
        ApplySelection();
    }

    private void ToggleTarget(string target)
    {
        if (_knob == null)
        {
            MessageBox.Show(this, L.T("First turn the volume knob on your keyboard so VolKnob can find it.",
                    "Сначала покрутите крутилку громкости на клавиатуре, чтобы VolKnob её нашёл."),
                "VolKnob", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        _app.ToggleKnobTarget(_knob, target);
        ApplySelection();
    }

    private void ApplySelection()
    {
        foreach (var row in _rowById.Values)
        {
            row.Selected = _knob != null && _knob.Targets.Contains(row.TargetId);
            row.Dimmed = _knob == null;
        }
    }

    private void FitRows()
    {
        int width = _rows.ClientSize.Width - _rows.Padding.Horizontal - 1;
        foreach (Control row in _rows.Controls) row.Width = Math.Max(200, width);
    }

    private void UpdateFooter()
    {
        _spotifyStatus.Text = "Spotify: " + _app.SpotifyRouteDescription();
        _spotifyLink.Text = _app.Spotify.IsConnected ? L.T("Disconnect", "Отключить") : L.T("Connect…", "Подключить…");
    }

    private Image? AppImage(string exePath)
    {
        if (_icons.TryGetValue(exePath, out var cached)) return cached;
        try
        {
            using var icon = Icon.ExtractAssociatedIcon(exePath);
            if (icon == null) return null;
            using var large = new Icon(icon, 32, 32);
            var bmp = large.ToBitmap();
            _icons[exePath] = bmp;
            return bmp;
        }
        catch { return null; }
    }

    /// <summary>A Segoe Fluent / MDL2 glyph on a dark circle, 64 px (speaker, music note…).</summary>
    private Image Glyph(string glyph)
    {
        string key = "glyph:" + glyph;
        if (_icons.TryGetValue(key, out var cached)) return cached;
        var bmp = new Bitmap(64, 64);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            using var bg = new LinearGradientBrush(new Rectangle(0, 0, 64, 64), Color.FromArgb(48, 50, 92), Color.FromArgb(30, 31, 58), 90f);
            g.FillEllipse(bg, 1, 1, 62, 62);
            using var font = new Font(Theme.GlyphFamily, 28f, GraphicsUnit.Pixel);
            using var fg = new SolidBrush(Color.FromArgb(190, 192, 255));
            var size = g.MeasureString(glyph, font);
            g.DrawString(glyph, font, fg, (64 - size.Width) / 2 + 1f, (64 - size.Height) / 2 + 1f);
        }
        _icons[key] = bmp;
        return bmp;
    }
}

/// <summary>Header: the 3D knob logo, the name and one line of help.</summary>
internal sealed class HeaderPanel : Control
{
    private static readonly Font TitleFont = new("Segoe UI Semibold", 17f);
    private static readonly Font SubFont = new("Segoe UI", 9.5f);
    private readonly Image _logo;

    public HeaderPanel(Image logo)
    {
        _logo = logo;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Back;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float s = DeviceDpi / 96f;
        float size = 56 * s, x = 18 * s, y = (Height - size) / 2 + 2 * s;
        g.DrawImage(_logo, new RectangleF(x, y, size, size));

        var title = TitleFont;
        var sub = SubFont;
        int tx = (int)(x + size + 14 * s);
        int th = TextRenderer.MeasureText(g, "Ag", title).Height, sh = TextRenderer.MeasureText(g, "Ag", sub).Height;
        int ty = (Height - th - sh) / 2 + (int)(2 * s);
        TextRenderer.DrawText(g, "VolKnob", title, new Point(tx, ty), Theme.Text, TextFormatFlags.NoPadding);
        TextRenderer.DrawText(g, L.T("What your volume knob controls", "Чем управляет крутилка громкости"), sub,
            new Point(tx + (int)(1 * s), ty + th), Theme.Sub, TextFormatFlags.NoPadding);
    }
}

/// <summary>Rounded pill with a knob's name; filled when it's the knob being edited.</summary>
internal sealed class Chip : Control, IAnimated
{
    private readonly bool _active;
    private bool _hover;
    private float _hoverT;

    public Chip(string text, bool active)
    {
        Text = text;
        _active = active;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Cursor = Cursors.Hand;
    }

    protected override void OnCreateControl()
    {
        base.OnCreateControl();
        var size = TextRenderer.MeasureText(Text, Font);
        Size = new Size(size.Width + LogicalToDeviceUnits(26), size.Height + LogicalToDeviceUnits(10));
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Animator.Start(this); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Animator.Start(this); base.OnMouseLeave(e); }

    bool IAnimated.Animate(float seconds)
    {
        _hoverT = Animator.Approach(_hoverT, _hover ? 1 : 0, seconds);
        Invalidate();
        return _hoverT != (_hover ? 1 : 0);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using var path = Theme.Rounded(r, r.Height / 2);
        using var fill = new SolidBrush(_active ? Theme.Selected : Theme.Mix(Theme.Surface, Theme.SurfaceHover, _hoverT));
        g.FillPath(fill, path);
        using var pen = new Pen(_active ? Theme.Accent : Theme.Border, _active ? 1.4f : 1f);
        g.DrawPath(pen, path);
        TextRenderer.DrawText(g, Text, Font, ClientRectangle, _active ? Theme.Text : Theme.Sub,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
    }
}

/// <summary>Small round dark button with one character (− / +).</summary>
internal sealed class FlatIconButton : Control, IAnimated
{
    private static readonly Font GlyphFont = new("Segoe UI", 11f);
    private bool _hover, _down;
    private float _hoverT;

    public FlatIconButton(string text)
    {
        Text = text;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Cursor = Cursors.Hand;
        Size = new Size(26, 26);
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Animator.Start(this); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = _down = false; Animator.Start(this); base.OnMouseLeave(e); }

    bool IAnimated.Animate(float seconds)
    {
        _hoverT = Animator.Approach(_hoverT, _hover ? 1 : 0, seconds);
        Invalidate();
        return _hoverT != (_hover ? 1 : 0);
    }
    protected override void OnMouseDown(MouseEventArgs e) { _down = true; Invalidate(); base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var fill = new SolidBrush(_down ? Theme.Selected : Theme.Mix(Theme.Back, Theme.Track, _hoverT));
        g.FillEllipse(fill, 0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using var pen = new Pen(Theme.Border);
        g.DrawEllipse(pen, 0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        TextRenderer.DrawText(g, Text, GlyphFont, ClientRectangle, Theme.Text,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }
}

/// <summary>iOS-style on/off switch.</summary>
internal sealed class ToggleSwitch : Control, IAnimated
{
    private bool _checked;
    private float _t; // 0 = off, 1 = on (animated)
    public event EventHandler? CheckedChanged;

    public bool Checked
    {
        get => _checked;
        set
        {
            if (_checked == value) return;
            _checked = value;
            if (!IsHandleCreated) _t = value ? 1 : 0; else Animator.Start(this);
            CheckedChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public ToggleSwitch()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Cursor = Cursors.Hand;
        Size = new Size(38, 20);
    }

    protected override void OnClick(EventArgs e) { Checked = !Checked; base.OnClick(e); }

    bool IAnimated.Animate(float seconds)
    {
        _t = Animator.Approach(_t, _checked ? 1 : 0, seconds, 16f);
        Invalidate();
        return _t != (_checked ? 1 : 0);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using (var path = Theme.Rounded(r, r.Height / 2))
        {
            using (var off = new SolidBrush(Theme.Track)) g.FillPath(off, path);
            if (_t > 0)
            {
                using var on = new LinearGradientBrush(r, Theme.Mix(Theme.Track, Theme.Accent, _t), Theme.Mix(Theme.Track, Theme.Accent2, _t), 0f);
                g.FillPath(on, path);
            }
        }
        float d = r.Height - 6 * (DeviceDpi / 96f), pad = (r.Height - d) / 2;
        float x = r.X + pad + (r.Width - 2 * pad - d) * _t;
        using var knob = new SolidBrush(Theme.Mix(Theme.Sub, Color.White, _t));
        g.FillEllipse(knob, x, r.Y + pad, d, d);
    }
}

/// <summary>One owner-drawn line: icon, name, volume bar and a tick box. Everything eases.</summary>
internal sealed class TargetRow : Control, IAnimated
{
    public string TargetId { get; }
    public string Title = "", Subtitle = "";
    public bool IsMuted, HasRealIcon;
    public Image? Image;
    private bool _hover, _dimmed, _selected;
    private float? _volume;
    private float _hoverT, _selT, _shownVolume = -1, _appearT;
    private Font? _titleFont, _subFont;

    public bool Selected
    {
        get => _selected;
        set { if (_selected != value) { _selected = value; Animator.Start(this); } }
    }

    public float? Volume
    {
        get => _volume;
        set
        {
            if (_volume == value) return;
            _volume = value;
            if (value is float v && _shownVolume < 0) _shownVolume = v;
            Animator.Start(this);
        }
    }

    public bool Dimmed
    {
        get => _dimmed;
        set { if (_dimmed != value) { _dimmed = value; Invalidate(); } }
    }

    public TargetRow(string id)
    {
        TargetId = id;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Cursor = Cursors.Hand;
        Margin = new Padding(0, 0, 0, 8);
        Height = 60;
    }

    protected override void OnCreateControl()
    {
        base.OnCreateControl();
        Height = LogicalToDeviceUnits(60);
        Animator.Start(this); // fade + slide in
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        Height = LogicalToDeviceUnits(60);
    }

    protected override void OnFontChanged(EventArgs e)
    {
        _titleFont?.Dispose(); _subFont?.Dispose();
        _titleFont = _subFont = null;
        base.OnFontChanged(e);
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Animator.Start(this); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Animator.Start(this); base.OnMouseLeave(e); }

    bool IAnimated.Animate(float seconds)
    {
        float hover = _hover && !_dimmed ? 1 : 0, sel = _selected ? 1 : 0;
        _hoverT = Animator.Approach(_hoverT, hover, seconds);
        _selT = Animator.Approach(_selT, sel, seconds, 16f);
        _appearT = Animator.Approach(_appearT, 1, seconds, 10f);
        bool volumeDone = true;
        if (_volume is float v)
        {
            _shownVolume = Animator.Approach(_shownVolume, v, seconds, 12f);
            volumeDone = _shownVolume == v;
        }
        Invalidate();
        return _hoverT != hover || _selT != sel || _appearT != 1 || !volumeDone;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _titleFont?.Dispose(); _subFont?.Dispose(); }
        base.Dispose(disposing);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        float s = DeviceDpi / 96f;
        if (_appearT < 1) g.TranslateTransform(0, (1 - _appearT) * 8 * s);

        var box = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using (var path = Theme.Rounded(box, 12 * s))
        {
            Color fill = Theme.Mix(Theme.Mix(Theme.Surface, Theme.SurfaceHover, _hoverT), Theme.Selected, _selT);
            using var brush = new SolidBrush(fill);
            g.FillPath(brush, path);
            using var pen = new Pen(Theme.Mix(Theme.Border, Theme.Accent, _selT), (1f + 0.5f * _selT) * s);
            g.DrawPath(pen, path);
        }

        float iconSize = 32 * s, x = 14 * s;
        if (Image != null)
            g.DrawImage(Image, new RectangleF(x, (Height - iconSize) / 2, iconSize, iconSize));

        // tick box
        float tick = 20 * s, tx = Width - 16 * s - tick, ty = (Height - tick) / 2;
        var tickRect = new RectangleF(tx, ty, tick, tick);
        using (var path = Theme.Rounded(tickRect, 6 * s))
        {
            using (var pen = new Pen(Color.FromArgb((int)(255 * (1 - _selT)), 75, 82, 96), 1.5f * s))
                g.DrawPath(pen, path);
            if (_selT > 0.01f)
            {
                // the box fills from the centre, then the check mark draws itself
                float grow = 0.55f + 0.45f * _selT;
                var filled = new RectangleF(tx + tick * (1 - grow) / 2, ty + tick * (1 - grow) / 2, tick * grow, tick * grow);
                using var fillPath = Theme.Rounded(filled, 6 * s * grow);
                using var brush = new LinearGradientBrush(tickRect,
                    Color.FromArgb((int)(255 * _selT), Theme.Accent), Color.FromArgb((int)(255 * _selT), Theme.Accent2), 45f);
                g.FillPath(brush, fillPath);
                var p1 = new PointF(tx + 5 * s, ty + 10.5f * s);
                var p2 = new PointF(tx + 8.6f * s, ty + 14 * s);
                var p3 = new PointF(tx + 15 * s, ty + 6.5f * s);
                float k = Math.Clamp((_selT - 0.35f) / 0.65f, 0, 1);
                if (k > 0)
                {
                    using var mark = new Pen(Color.White, 2.2f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
                    float a = Math.Min(1, k * 2), b = Math.Clamp(k * 2 - 1, 0, 1);
                    var mid = new PointF(p1.X + (p2.X - p1.X) * a, p1.Y + (p2.Y - p1.Y) * a);
                    if (b <= 0) g.DrawLine(mark, p1, mid);
                    else g.DrawLines(mark, new[] { p1, p2, new PointF(p2.X + (p3.X - p2.X) * b, p2.Y + (p3.Y - p2.Y) * b) });
                }
            }
        }

        // volume bar + percent
        float barW = 80 * s, barH = 4 * s, barRight = tx - 16 * s, barLeft = barRight - barW;
        float textLeft = x + iconSize + 12 * s;
        float textRight = Volume is null ? tx - 10 * s : barLeft - 50 * s;
        if (Volume is not null)
        {
            float v = Math.Clamp(_shownVolume, 0, 1);
            float by = Height / 2f - barH / 2;
            using (var track = new SolidBrush(Theme.Track))
            using (var path = Theme.Rounded(new RectangleF(barLeft, by, barW, barH), barH / 2)) g.FillPath(track, path);
            if (v > 0.001f)
            {
                var fillRect = new RectangleF(barLeft, by, Math.Max(barH, barW * v), barH);
                using var fill = IsMuted
                    ? (Brush)new SolidBrush(Color.FromArgb(75, 82, 96))
                    : new LinearGradientBrush(new RectangleF(barLeft - 1, by, barW + 2, barH), Theme.Accent, Theme.Accent2, 0f);
                using var path = Theme.Rounded(fillRect, barH / 2);
                g.FillPath(fill, path);
            }
            string pct = IsMuted ? L.T("muted", "выкл.") : $"{Math.Round(Volume.Value * 100)}%";
            var pr = new Rectangle((int)(barLeft - 50 * s), 0, (int)(42 * s), Height);
            TextRenderer.DrawText(g, pct, Font, pr, Theme.Sub,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        var titleFont = _titleFont ??= new Font("Segoe UI Semibold", Font.Size);
        var subFont = _subFont ??= new Font(Font.FontFamily, Font.Size * 0.86f);
        int titleH = TextRenderer.MeasureText(g, "Ag", titleFont).Height;
        int subH = TextRenderer.MeasureText(g, "Ag", subFont).Height;
        int top = (Height - titleH - subH) / 2;
        int width = (int)Math.Max(10, textRight - textLeft);
        var flags = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding;
        TextRenderer.DrawText(g, Title, titleFont, new Rectangle((int)textLeft, top, width, titleH),
            Dimmed ? Theme.Sub : Theme.Text, flags);
        TextRenderer.DrawText(g, Subtitle, subFont, new Rectangle((int)textLeft, top + titleH, width, subH), Theme.Sub, flags);

        if (_appearT < 1) // fade in: cover with the window colour, less and less
        {
            g.ResetTransform();
            using var veil = new SolidBrush(Color.FromArgb((int)(255 * (1 - _appearT)), Theme.Back));
            g.FillRectangle(veil, ClientRectangle);
        }
    }
}
