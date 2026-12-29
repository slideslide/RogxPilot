using System.Drawing.Drawing2D;

namespace RogxPowerDaemon;

internal class OrbitButton : Button
{
    private readonly OrbitGlyph _glyph;
    private bool _selected, _hover, _pressed;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal float GlyphScale { get; set; } = 1;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal bool Selected
    {
        get => _selected;
        set
        {
            if (_selected == value) return;
            _selected = value;
            AccessibleDescription = value ? "当前已选" : null;
            Invalidate();
            if (IsHandleCreated) AccessibilityNotifyClients(AccessibleEvents.StateChange, -1);
        }
    }

    internal OrbitButton(OrbitGlyph glyph, string title)
    {
        DoubleBuffered = true;
        _glyph = glyph;
        AccessibleName = title;
        AccessibleRole = AccessibleRole.PushButton;
        Size = new Size(52, 52);
        Margin = Padding.Empty;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        TabStop = true;
        Cursor = Cursors.Hand;
        BackColor = Style.Bg;
    }

    internal void ResetInteraction() => _hover = _pressed = false;
    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hover = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = false; Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); _pressed = true; Invalidate(); }
    protected override void OnMouseCaptureChanged(EventArgs e) { base.OnMouseCaptureChanged(e); _pressed = false; Invalidate(); }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent?.BackColor ?? Style.Bg);
        int size = Math.Min(Width, Height);
        var center = new PointF(Width / 2f, Height / 2f);
        if (_hover && Enabled)
            OrbitArt.Dot(g, center, size * .41f, Color.FromArgb(_pressed ? 42 : 21, Style.Fg));
        float side = size * GlyphScale * (Selected ? .48f : .43f);
        Color ink = !Enabled ? Color.FromArgb(94, 98, 109) : Selected || _hover ? Style.Fg : Style.Dim;
        OrbitArt.Draw(g, _glyph, new RectangleF(center.X - side / 2, center.Y - side / 2, side, side), ink);
        if (Selected)
        {
            var dot = new PointF(center.X, Height - size * .09f);
            OrbitArt.Dot(g, dot, size * .085f, Color.FromArgb(34, 190, 222, 255));
            OrbitArt.Dot(g, dot, size * .038f, Color.FromArgb(224, 238, 255));
        }
        if (Focused && ShowFocusCues)
            OrbitArt.FocusArc(g, new RectangleF(center.X - size * .44f, center.Y - size * .44f, size * .88f, size * .88f), Style.Fg);
    }
}

internal readonly record struct BatteryFace(OrbitTheme Theme, float? Percent, int Light, int Limit, bool Charging)
{
    internal static BatteryFace Read()
    {
        var theme = DesktopStyle.Current.Theme;
        if (theme == OrbitTheme.Aurora)
            return new(theme, Readings.Battery, 0, Readings.External ? PilotState.GetInt("Diagnostics.ChargeLimit") : 0, Readings.ChargingWatts > 0);
        return new(theme, Readings.Battery, OrbitArt.HaloAlpha(Readings.HaloWatts(), theme == OrbitTheme.Silk), 0, false);
    }

    internal void Draw(Graphics g, RectangleF bounds, bool expanded)
    {
        if (Theme == OrbitTheme.Aurora) OrbitArt.Aurora(g, bounds, Percent, Limit, Charging, expanded);
        else OrbitArt.Disc(g, bounds, Percent, Readings.HaloWatts(), Theme == OrbitTheme.Silk);
        if (expanded) OrbitDiscView.DrawReadout(g, bounds);
    }
}

internal sealed class OrbitDiscView : Control
{
    private bool _hover, _pinned;
    private BatteryFace _face;
    private string _readout = "";
    internal bool ShowReadings => _hover || _pinned || Focused && ShowFocusCues;
    internal OrbitDiscView()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        TabStop = true;
        Cursor = Cursors.Hand;
        BackColor = Style.Bg;
        AccessibleName = "电量与整机放电";
        AccessibleRole = AccessibleRole.PushButton;
        AccessibleDefaultActionDescription = "查看读数";
    }
    internal void RefreshReading()
    {
        var face = BatteryFace.Read();
        string readout = Readings.Readout;
        if (_face != face || ShowReadings && readout != _readout) Invalidate();
        _face = face;
        _readout = readout;
        AccessibleDescription = readout;
    }
    internal void ResetInteraction() => _hover = _pinned = false;
    internal bool Dismiss()
    {
        if (!_pinned) return false;
        _pinned = false;
        Invalidate();
        return true;
    }
    protected override void OnClick(EventArgs e) { _pinned = !_pinned; Invalidate(); base.OnClick(e); }
    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; _pinned = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnEnter(EventArgs e) { base.OnEnter(e); Invalidate(); }
    protected override void OnLeave(EventArgs e) { _pinned = false; base.OnLeave(e); Invalidate(); }
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData is not (Keys.Enter or Keys.Space)) return base.ProcessCmdKey(ref msg, keyData);
        OnClick(EventArgs.Empty);
        return true;
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        _face.Draw(g, ClientRectangle, ShowReadings);
        if (Focused && ShowFocusCues) OrbitArt.FocusArc(g, ClientRectangle, Style.Fg);
    }

    internal static void DrawReadout(Graphics g, RectangleF disc)
    {
        float side = Math.Min(disc.Width, disc.Height);
        float factor = Math.Clamp(side / 235f, .87f, 2.8f);
        float x = disc.Left + disc.Width / 2, y = disc.Top + disc.Height / 2;
        if (DesktopStyle.Current.Theme == OrbitTheme.Aurora)
        {
            y += side * .266f;
            factor = Math.Min(side / 182, factor);
        }
        using var title = new Font("Segoe UI", factor * 19, FontStyle.Regular, GraphicsUnit.Pixel);
        using var body = new Font("Microsoft YaHei UI", factor * 12, GraphicsUnit.Pixel);
        using var middle = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        using var secondary = new SolidBrush(Color.FromArgb(203, 213, 229));
        using var primary = new SolidBrush(Style.Fg);
        string first = Readings.Battery.HasValue ? Readings.Percent : "—";
        string second = !Readings.Connected ? PilotState.SnapshotStatus : Readings.BatteryMode ? Readings.Forecast : Readings.Supply;
        g.DrawString(first, title, primary, x, y - 15 * factor, middle);
        g.DrawString(second, body, secondary, x, y + 6 * factor, middle);
        if (Readings.BatteryMode) g.DrawString(Readings.Power, body, secondary, x, y + 24 * factor, middle);
    }
}

internal sealed class OrbitPanel : Panel
{
    private readonly OrbitDiscView _disc = new();
    private readonly Label _hint = Style.Label("", 9, false, Style.Dim);
    private readonly List<OrbitButton> _modes = new();
    private readonly List<OrbitButton> _tools = new();
    private string _hintText = "";
    private readonly bool _quick;
    private bool _keyboard;
    private readonly ToolTip _tips = new() { InitialDelay = 600, ShowAlways = true };
    internal bool Dismiss() => _disc.Dismiss();
    internal void RestoreFocus(int index) => _tools[index].Focus();

    internal OrbitPanel(bool quick, Action<int>? open = null)
    {
        _quick = quick;
        DoubleBuffered = true;
        BackColor = Style.Bg;
        AccessibleName = "电量与离电偏好";
        if (quick)
        {
            var commands = new[] { (OrbitGlyph.Timer, "限时释放"), (OrbitGlyph.Sliders, "运行设置"), (OrbitGlyph.Grid, "设备概览") };
            for (int i = 0; i < commands.Length; i++)
            {
                int index = i;
                var button = AddSymbol(commands[i].Item1, commands[i].Item2, () => open!(index));
                _tools.Add(button);
            }
        }
        Controls.Add(_disc);
        _disc.MouseEnter += (_, _) => ShowHint("");
        _disc.MouseLeave += (_, _) => ShowHint("");
        _disc.Enter += (_, _) => ShowHint("");
        _disc.Click += (_, _) => RefreshHint();
        _disc.Leave += (_, _) => ShowHint("");
        _hint.AutoSize = false;
        _hint.TextAlign = ContentAlignment.MiddleCenter;
        _hint.AutoEllipsis = true;
        Controls.Add(_hint);
        for (int i = 0; i < 3; i++)
        {
            int index = i;
            var label = new[] { "续航", "均衡", "性能" }[i] + "偏好";
            var button = AddSymbol(OrbitArt.Mode(i), label, () => Style.Send(new { Bias = (index - 1) * 2 }));
            _modes.Add(button);
        }
        RefreshReading();
    }

    private OrbitButton AddSymbol(OrbitGlyph glyph, string name, Action onClick)
    {
        var button = new OrbitButton(glyph, name);
        button.Click += (_, _) => onClick();
        string tip = glyph is OrbitGlyph.Leaf or OrbitGlyph.Waves or OrbitGlyph.Bolt ? name + "  ·  离电开盖" : name;
        button.MouseEnter += (_, _) => { _keyboard = false; ShowHint(tip); };
        button.MouseLeave += (_, _) => ShowHint("");
        button.Enter += (_, _) => { if (_keyboard || ShowFocusCues && ContainsFocus) ShowHint(tip); };
        button.Leave += (_, _) => ShowHint("");
        Controls.Add(button);
        return button;
    }

    internal void ResetInteraction()
    {
        _keyboard = false;
        _hintText = "";
        _disc.ResetInteraction();
        foreach (var button in _tools) button.ResetInteraction();
        foreach (var button in _modes) button.ResetInteraction();
    }

    private void ShowHint(string hint)
    {
        _hintText = hint;
        RefreshHint();
    }
    private void RefreshHint()
    {
        string message = _hintText;
        if (!Readings.Connected) message = PilotState.SnapshotStatus;
        else if (_quick && PilotState.Notice.Length > 0) message = PilotState.Notice;
        else if (message == "" && _disc.ShowReadings)
            message = Readings.Age(Readings.BatteryMode ? "Energy.SampledUtc" : "UpdatedAt");
        else if (message == "" && PilotState.GetBool("Diagnostics.ThermalHold")) message = "温度保护中";
        else if (message == "" && Readings.BatteryMode && Readings.Battery is <= 15) message = "电量偏低";
        else if (message == "" && _quick && Readings.BoostEnd != null) message = Readings.Boost;
        _hint.Text = message;
        _hint.ForeColor = PilotState.Error || !Readings.Connected || message is "电量偏低" or "温度保护中" ? Style.Amber : Style.Dim;
        if (_hint.AutoEllipsis && _tips.GetToolTip(_hint) != message) _tips.SetToolTip(_hint, message);
    }
    internal void RefreshReading()
    {
        _disc.RefreshReading();
        for (int i = 0; i < _modes.Count; i++)
        {
            _modes[i].Selected = Readings.Preference == i;
            _modes[i].Enabled = PilotClient.Writable && !PilotState.Sending;
        }
        if (_tools.Count > 0) _tools[0].Selected = Readings.BoostEnd != null;
        RefreshHint();
    }
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        _keyboard = true;
        if (keyData is Keys.Left or Keys.Right or Keys.Up or Keys.Down)
        {
            bool next = keyData is Keys.Right or Keys.Down;
            SelectNextControl(Controls.Cast<Control>().FirstOrDefault(x => x.Focused), next, true, true, true);
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }
    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (_modes.Count != 3 || Width < 1 || Height < 1) return;
        int U(int dip) => UiScale.Units(this, dip);
        int button = U(52), minGap = U(8), hint = Math.Max(_hint.Font.Height + U(6), U(26));
        int top = _quick ? button + minGap : 0;
        int side = Math.Max(1, Math.Min(Math.Min(Width - U(12), U(_quick ? 338 : 322)), Height - top - button - hint - U(16)));
        int y = Math.Max(0, (Height - (top + side + button + hint)) / 2);
        void Position(List<OrbitButton> row, int centerY, int spacing)
        {
            for (int i = 0; i < row.Count; i++)
                row[i].SetBounds((Width - button) / 2 + (i - 1) * spacing, centerY, button, button);
        }
        int stride = Math.Min(U(86), (Width - button) / 3);
        Position(_tools, y, stride);
        _disc.SetBounds((Width - side) / 2, y + top, side, side);
        Position(_modes, _disc.Bottom + minGap, stride);
        _hint.SetBounds(U(4), _modes[0].Bottom, Width - U(8), hint);
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing) _tips.Dispose();
        base.Dispose(disposing);
    }
}

internal static class UiScale
{
    internal static float PreviewFactor { get; set; } = 1;
    internal static int Units(Control control, int dip) => (int)Math.Round(dip * (control.DeviceDpi / 96f) * PreviewFactor);
}
