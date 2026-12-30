using System.Drawing.Drawing2D;

namespace RogxPowerDaemon;

internal sealed class ChargeSlider : Control
{
    private readonly ActionButton _automatic;
    private readonly record struct Source(string Instance, string Revision, string Supply, int Setting)
    {
        internal static Source Read() => new(PilotState.Get("InstanceId"), PilotState.Get("ConfigRevision"),
            PilotState.Get("PowerSource"), PilotState.GetInt("Options.ChargeLimit", -1));
    }
    private Source _source;
    private int _target;
    private string _status = "";
    private int? _preview;
    private bool _pointer, _hover;
    private OrbitTheme _theme;
    private bool CanEdit => Readings.External && PilotClient.Writable && !PilotState.Sending;
    private int Target => _preview ?? _target;
    private int U(int dip) => UiScale.Units(this, dip);
    private int Start => U(14);
    private int Span => Math.Max(1, Width - 2 * Start);
    private int TopRow => Math.Max(U(44), Font.Height + U(6));
    private int RailY => Height / 2 + (TopRow - Font.Height - U(6)) / 2;
    private int ValueAt(int x) => 60 + (int)Math.Round(Math.Clamp((x - Start) / (double)Span, 0, 1) * 40);
    private bool OnRail(int y) => Math.Abs(y - RailY) <= U(22);

    internal ChargeSlider()
    {
        DoubleBuffered = ResizeRedraw = TabStop = true;
        BackColor = Style.Bg;
        Font = new Font("Microsoft YaHei UI", 9.5f);
        AccessibleName = "充电上限";
        AccessibleRole = AccessibleRole.Slider;
        _automatic = (ActionButton)Style.Button("恢复自动", () => Commit(0));
        _automatic.Font = new Font("Microsoft YaHei UI", 9);
        _automatic.Plain = true;
        _automatic.AutoSize = false;
        _automatic.Cursor = Cursors.Hand;
        _automatic.AccessibleName = "恢复自动充电上限";
        Controls.Add(_automatic);
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (_automatic == null) return;
        int width = Math.Max(U(74), TextRenderer.MeasureText(_automatic.Text, _automatic.Font).Width + U(14));
        _automatic.SetBounds(Width - width, 0, width, TopRow);
    }

    internal void RefreshSetting()
    {
        var next = Source.Read();
        if (!CanEdit || next != _source) CancelEdit();
        int target = Readings.ChargeTarget;
        string status = Readings.LimitAccepted && PilotState.Get("Diagnostics.ChargeStatus") != "idle"
            ? "" : Readings.ChargeStatus;
        var theme = DesktopStyle.Current.Theme;
        bool writable = CanEdit;
        if (_source == next && _target == target && _status == status && Enabled == writable && _theme == theme) return;
        _source = next;
        _target = target;
        _status = status;
        _theme = theme;
        Enabled = writable;
        _automatic.Enabled = next.Setting != 0;
        _automatic.Text = next.Setting == 0 ? "自动" : "恢复自动";
        _automatic.ForeColor = DesktopStyle.Accent;
        PerformLayout();
        UpdateReadout();
    }

    private string Caption => Target is >= 50 and <= 100 ? $"{Target}%" : "待确认";
    private void UpdateReadout()
    {
        string state = _preview != null ? "调整中" : Readings.ChargeStatus;
        AccessibleDescription = $"{Caption}，{state}，60% 至 100%，方向键每次调节 1%，Home 和 End 跳到两端，Esc 取消";
        Invalidate();
    }

    private void Preview(int value)
    {
        if (_preview == value) return;
        _preview = value;
        UpdateReadout();
    }

    internal bool CancelEdit()
    {
        if (_preview == null) return false;
        _preview = null;
        _pointer = false;
        UpdateReadout();
        return true;
    }

    private void Commit(int value)
    {
        var original = _source;
        CancelEdit();
        PilotState.RefreshSync();
        if (!CanEdit || original != Source.Read() || !Visible) return;
        Style.Send(new { ChargeLimit = value });
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left || !OnRail(e.Y) || !CanEdit) return;
        // WinForms captures the pointer on left down and releases it after MouseUp.
        _pointer = true;
        Preview(ValueAt(e.X));
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_pointer) Preview(ValueAt(e.X));
        HoverRail(OnRail(e.Y));
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_pointer && e.Button == MouseButtons.Left) Commit(ValueAt(e.X));
    }
    private void HoverRail(bool hover)
    {
        if (_hover == hover) return;
        _hover = hover;
        Cursor = hover ? Cursors.Hand : Cursors.Default;
        Invalidate();
    }
    protected override void OnMouseLeave(EventArgs e) { HoverRail(false); base.OnMouseLeave(e); }
    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        if (_pointer && !Capture) CancelEdit();
        base.OnMouseCaptureChanged(e);
    }
    protected override void OnVisibleChanged(EventArgs e) { if (!Visible) CancelEdit(); base.OnVisibleChanged(e); }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { CancelEdit(); base.OnLostFocus(e); Invalidate(); }
    private static bool Adjusts(Keys key) => key is Keys.Left or Keys.Right or Keys.Up or Keys.Down or Keys.Home or Keys.End;
    protected override bool IsInputKey(Keys keyData) => Adjusts(keyData) || base.IsInputKey(keyData);
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!Adjusts(e.KeyData) || !CanEdit || _pointer) return;
        int current = Target is >= 60 and <= 100 ? Target : 80;
        Preview(e.KeyCode switch
        {
            Keys.Home => 60, Keys.End => 100,
            Keys.Left or Keys.Down => Math.Max(60, current - 1),
            _ => Math.Min(100, current + 1)
        });
        e.Handled = true;
    }
    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (!_pointer && Adjusts(e.KeyCode) && _preview is int value) Commit(value);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        Color accent = Enabled ? DesktopStyle.Accent : Style.Dim;
        bool active = _preview != null || _hover || Focused && ShowFocusCues;
        const TextFormatFlags flags = TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
        var header = new Rectangle(0, 0, Math.Max(0, _automatic.Left), TopRow);
        string label = _preview != null ? "调整上限" : Enabled || PilotState.Sending ? "充电上限" : "上限 · 只读";
        TextRenderer.DrawText(g, label, Font, header, Style.Dim, flags);
        header.X = TextRenderer.MeasureText(label, Font).Width + U(5);
        header.Width = Math.Max(0, _automatic.Left - header.X);
        bool pending = _preview == null && _status.Length > 0;
        string value = pending ? Caption + " · " + _status : Caption;
        if (TextRenderer.MeasureText(value, Font).Width > header.Width) value = Caption;
        TextRenderer.DrawText(g, value, Font, header, pending ? Style.Amber : accent, flags);

        int y = RailY;
        float x = Start + Span * Math.Clamp((Target - 60) / 40f, 0, 1);
        using var track = new Pen(Color.FromArgb(44, 49, 57), U(4)) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawLine(track, Start, y, Start + Span, y);
        using var gradient = new LinearGradientBrush(new Point(0, y), new Point(Width, y),
            Color.FromArgb(112, accent), accent);
        track.Brush = gradient;
        if (x > Start) g.DrawLine(track, Start, y, x, y);
        for (int i = 0; i <= 8; i++)
        {
            int tick = Start + (int)Math.Round(Span * i / 8d);
            if (i % 4 != 0)
            {
                OrbitArt.Dot(g, new PointF(tick, y), U(1), Color.FromArgb(120, tick < x ? Style.Bg : accent));
                continue;
            }
            int width = Width / 3;
            int left = Math.Clamp(tick - width / 2, 0, Width - width);
            var alignment = i == 0 ? TextFormatFlags.Left : i == 8 ? TextFormatFlags.Right : TextFormatFlags.HorizontalCenter;
            var bounds = new Rectangle(left, y + U(16), width, Font.Height + U(4));
            TextRenderer.DrawText(g, $"{60 + i * 5}%", Font, bounds, Style.Dim, alignment | flags);
        }
        if (Target is < 60 or > 100) return;
        var center = new PointF(x, y);
        OrbitArt.Dot(g, center, U(active ? 15 : 12), Color.FromArgb(active ? 50 : 30, accent));
        OrbitArt.Dot(g, center, U(active ? 10 : 8), accent);
        OrbitArt.Dot(g, center, U(active ? 5 : 4), Style.Bg);
    }
}
