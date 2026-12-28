using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace RogxPowerDaemon;

internal sealed class WidgetForm : Form
{
    private const int Expand = 3, Disc = 4, FirstDuration = 5, Cancel = 9;
    private static readonly int[] Durations = { 5, 15, 30, 60 };
    internal static readonly string[] Layouts = { "极简", "标准", "详细" };
    private static readonly int[] Zooms = { 65, 80, 100, 115, 125, 150 };
    private static readonly string[] Preferences = { "续航", "均衡", "性能" };
    private readonly Action? _openCenter;
    private readonly string? _positionFile;
    private bool _moved, _pinned, _panelOpen, _keyboard;
    private int _zoom = 100, _focus = Disc, _hot = -1;
    private Point? _drag;
    private readonly record struct PaintState(string Layout, bool Silk, bool Through, Size Size, int Highlight,
        bool Keyboard, bool Expanded, float? Battery, int Halo, int Preference, DateTimeOffset? Boost,
        bool Writable, bool Error, string Hint, string Readout, string Details);
    private PaintState? _last;
    private RectangleF[] _targets = Array.Empty<RectangleF>();
    private float _width, _hintY;
    private bool Detail => LayoutName == "详细";
    private float ScaleFactor => DeviceDpi / 96f * UiScale.PreviewFactor;
    private int Highlight => _keyboard ? _focus : _hot;
    private bool ShowReadout => !Through && (Highlight == Disc || _pinned || _panelOpen);
    private int Count => _panelOpen ? Cancel + 1 : FirstDuration;
    internal string LayoutName { get; private set; } = "标准";
    internal bool Silk { get; private set; }
    internal bool Through { get; private set; }
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal Func<bool>? CanRefresh { get; init; }
    public int Paints { get; private set; }
    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
        get
        {
            var p = base.CreateParams;
            p.ExStyle |= 0x80000 | 0x80; // WS_EX_LAYERED | WS_EX_TOOLWINDOW
            if (Through) p.ExStyle |= 0x20;
            else p.ExStyle &= ~0x20;
            return p;
        }
    }

    private sealed record Placement(string Layout, bool Silk, int Zoom, int X, int Y);

    public WidgetForm(Action? openCenter = null, bool remember = false)
    {
        _openCenter = openCenter;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TabStop = true;
        AccessibleName = "ROGX Pilot 桌面组件";
        AccessibleRole = AccessibleRole.Pane;
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.Manual;
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        if (remember && !PilotState.PreviewMode && Environment.UserInteractive)
        {
            _positionFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RogxPowerDaemon", "widget.json");
            try
            {
                if (File.Exists(_positionFile) && JsonSerializer.Deserialize<Placement>(File.ReadAllText(_positionFile)) is { } saved)
                {
                    if (Layouts.Contains(saved.Layout)) LayoutName = saved.Layout;
                    if (Zooms.Contains(saved.Zoom)) _zoom = saved.Zoom;
                    Silk = saved.Silk;
                    area = Screen.FromPoint(new Point(saved.X, saved.Y)).WorkingArea;
                    SetLayout(LayoutName);
                    Location = Within(area, new Point(saved.X, saved.Y));
                }
                else PlaceDefault(area);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { PlaceDefault(area); }
        }
        else PlaceDefault(area);
        var menu = Eclipse.Menu();
        foreach (var name in Layouts) menu.Items.Add(name, null, (_, _) => SetLayout(name));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("月蚀 · 35%", null, (_, _) => SetTheme(false));
        menu.Items.Add("光弦 · 38%", null, (_, _) => SetTheme(true));
        var sizes = new ToolStripMenuItem("缩放");
        foreach (int percent in Zooms)
            sizes.DropDownItems.Add(percent + "%", null, (_, _) => SetZoom(percent));
        menu.Items.Add(sizes);
        menu.Items.Add("穿透鼠标 · 从托盘恢复", null, (_, _) => ToggleClickThrough());
        menu.Items.Add("控制中心", null, (_, _) => _openCenter?.Invoke());
        menu.Opening += (_, _) =>
        {
            foreach (var item in menu.Items.OfType<ToolStripMenuItem>())
                item.Checked = item.Text == LayoutName || item.Text == (Silk ? "光弦 · 38%" : "月蚀 · 35%");
            foreach (ToolStripMenuItem item in sizes.DropDownItems) item.Checked = item.Text == _zoom + "%";
        };
        ContextMenuStrip = menu;
        DpiChanged += (_, _) => SetLayout(LayoutName);
        PilotState.Changed += RefreshData;
    }

    private Point Within(Rectangle area, Point point) => new(
        Math.Clamp(point.X, area.Left, Math.Max(area.Left, area.Right - Width)),
        Math.Clamp(point.Y, area.Top, Math.Max(area.Top, area.Bottom - Height)));

    private void PlaceDefault(Rectangle area)
    {
        SetLayout(LayoutName);
        Location = Within(area, new Point(area.Right - Width - 24, area.Top + 44));
    }

    private void Remember()
    {
        if (_positionFile == null || !Visible || _panelOpen) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_positionFile)!);
            File.WriteAllText(_positionFile + ".tmp", JsonSerializer.Serialize(new Placement(LayoutName, Silk, _zoom, Left, Top)));
            File.Move(_positionFile + ".tmp", _positionFile, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { PilotState.Notify("无法存储桌面位置", true); }
    }

    internal void SetTheme(bool silk)
    {
        if (Silk == silk) return;
        Silk = silk;
        Redraw();
        Remember();
    }

    internal void SetZoom(int zoom)
    {
        if (!Zooms.Contains(zoom)) return;
        _zoom = zoom;
        SetLayout(LayoutName);
    }

    internal void SetLayout(string layout)
    {
        if (!Layouts.Contains(layout)) return;
        LayoutName = layout;
        float zoom = _zoom / 100f;
        float side = Math.Max(140, (layout == "极简" ? 152 : Detail ? 264 : 220) * zoom);
        float target = Math.Max(44, 50 * zoom);
        float duration = Math.Max(44, 44 * zoom);
        float gap = 4 * zoom;
        var area = Screen.FromControl(this).WorkingArea;
        float rest = 40 + target + (Detail ? 52 : 0) + (_panelOpen ? duration + 30 : 0);
        side = Math.Min(side, Math.Max(126, area.Height / ScaleFactor - rest - 4));
        _width = Math.Max(side + 2 * target + 4, 5 * (duration + gap) + 8);
        if (Detail) _width = Math.Max(_width, 326);
        float cx = _width / 2, modeY = side + 10;
        _targets = new RectangleF[Count];
        _targets[Disc] = new RectangleF(cx - side / 2, 4, side, side);
        _targets[Expand] = new RectangleF(_width - target, 4, target, target);
        for (int i = 0; i < 3; i++)
            _targets[i] = new RectangleF(cx + (i - 1) * (target + 17 * zoom) - target / 2, modeY, target, target);
        _hintY = modeY + target + 14;
        float height = _hintY + 16;
        if (Detail) height += 52;
        if (_panelOpen)
        {
            for (int i = FirstDuration; i <= Cancel; i++)
                _targets[i] = new RectangleF(cx + (i - FirstDuration - 2) * (duration + gap) - duration / 2, height + 25, duration, duration);
            height += duration + 30;
        }
        int oldRight = Right;
        ClientSize = new Size((int)Math.Ceiling(_width * ScaleFactor), (int)Math.Ceiling(height * ScaleFactor));
        if (IsHandleCreated) Location = Within(area, new Point(oldRight - Width, Top));
        _hot = -1;
        Redraw();
        Remember();
    }

    internal void ToggleClickThrough()
    {
        Through = !Through;
        if (Through) Dismiss();
        if (!IsHandleCreated) return;
        UpdateStyles();
        Redraw();
    }

    private string ItemTitle(int index) => index switch
    {
        >= 0 and < Expand => Preferences[index] + "偏好",
        Expand => _panelOpen ? "收起限时释放" : "限时释放",
        Disc => Readings.Readout,
        Cancel => "取消限时释放",
        >= FirstDuration and < Cancel => $"限时释放 {Durations[index - FirstDuration]} 分钟",
        _ => ""
    };

    private bool Available(int index)
    {
        if (Through || index < 0 || index >= Count) return false;
        if (index is Disc or Expand) return true;
        if (!PilotClient.Writable || PilotState.Sending) return false;
        return index < Expand || (index == Cancel) == (Readings.BoostEnd != null);
    }

    private void InvokeItem(int index)
    {
        if (!Available(index)) return;
        _focus = index;
        if (index < Expand) Style.Send(new { Bias = (index - 1) * 2 });
        else if (index == Expand)
        {
            _panelOpen = !_panelOpen;
            _focus = !_panelOpen ? Expand : Readings.BoostEnd != null ? Cancel : FirstDuration;
            SetLayout(LayoutName);
            AccessibilityNotifyClients(AccessibleEvents.Reorder, -1);
        }
        else if (index == Disc) _pinned = !_pinned;
        else Style.Send(new { BoostMinutes = index == Cancel ? 0 : Durations[index - FirstDuration] });
        Redraw();
    }

    private void Dismiss()
    {
        _hot = -1;
        _pinned = _keyboard = false;
        if (_panelOpen)
        {
            _panelOpen = false;
            _focus = Expand;
            SetLayout(LayoutName);
            AccessibilityNotifyClients(AccessibleEvents.Reorder, -1);
        }
        else Redraw();
    }

    protected override AccessibleObject CreateAccessibilityInstance() => new WidgetAccessibleObject(this);
    private sealed class WidgetAccessibleObject : ControlAccessibleObject
    {
        private readonly WidgetForm _owner;
        public WidgetAccessibleObject(WidgetForm owner) : base(owner) => _owner = owner;
        public override int GetChildCount() => _owner.Count;
        public override AccessibleObject? GetChild(int index) => index >= 0 && index < _owner.Count
            ? new WidgetItemAccessibleObject(_owner, index) : null;
        public override AccessibleObject? GetFocused() => _owner._keyboard ? GetChild(_owner._focus) : null;
    }

    private sealed class WidgetItemAccessibleObject : AccessibleObject
    {
        private readonly WidgetForm _owner;
        private readonly int _index;
        public WidgetItemAccessibleObject(WidgetForm owner, int index) { _owner = owner; _index = index; }
        public override string? Name { get => _index == Disc ? "电量与整机放电" : _owner.ItemTitle(_index); set { } }
        public override AccessibleRole Role => AccessibleRole.PushButton;
        public override AccessibleObject? Parent => _owner.AccessibilityObject;
        public override string? DefaultAction => _index == Disc ? "显示或收起读数" : _owner.ItemTitle(_index);
        public override string? Description => _index == Disc ? Readings.Readout : _index >= FirstDuration ? Readings.Boost : null;
        public override AccessibleStates State => (_index < Expand && _index == Readings.Preference ? AccessibleStates.Selected : AccessibleStates.None) |
            (_owner._keyboard && _owner._focus == _index ? AccessibleStates.Focused : AccessibleStates.None) |
            (_owner.Available(_index) ? AccessibleStates.Focusable : AccessibleStates.Unavailable);
        public override Rectangle Bounds
        {
            get
            {
                if (_index >= _owner.Count || _owner.IsDisposed) return Rectangle.Empty;
                var rect = _owner._targets[_index];
                float scale = _owner.ScaleFactor;
                return _owner.RectangleToScreen(Rectangle.Round(new RectangleF(rect.X * scale, rect.Y * scale, rect.Width * scale, rect.Height * scale)));
            }
        }
        public override void DoDefaultAction() => _owner.InvokeItem(_index);
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        _last = null;
        if (Visible) { Redraw(); Remember(); }
        else Dismiss();
    }
    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        Dismiss();
    }
    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hot = -1;
        if (_drag == null && !ClientRectangle.Contains(PointToClient(Cursor.Position))) Dismiss();
        else Redraw();
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left || Through) return;
        _drag = e.Location;
        _moved = false;
        _keyboard = false;
        _hot = TargetAt(e.Location);
        Redraw();
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (Through) return;
        if (_drag is { } start && e.Button == MouseButtons.Left &&
            (_moved || Math.Abs(e.X - start.X) + Math.Abs(e.Y - start.Y) > 5 * ScaleFactor))
        {
            _moved = true;
            Location = new Point(Left + e.X - start.X, Top + e.Y - start.Y);
            return;
        }
        int next = TargetAt(e.Location);
        if (_hot == next && !_keyboard) return;
        _keyboard = false;
        _hot = next;
        Redraw();
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        var start = _drag;
        _drag = null;
        base.OnMouseUp(e);
        if (Through || e.Button != MouseButtons.Left || start == null) return;
        if (_moved)
        {
            Location = Within(Screen.FromControl(this).WorkingArea, Location);
            Remember();
        }
        else if (TargetAt(start.Value) == TargetAt(e.Location)) InvokeItem(TargetAt(e.Location));
    }
    private int TargetAt(Point p) => Array.FindIndex(_targets, target => target.Contains(p.X / ScaleFactor, p.Y / ScaleFactor));
    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && TargetAt(e.Location) == Disc)
        {
            _drag = null;
            _openCenter?.Invoke();
        }
        base.OnMouseDoubleClick(e);
    }
    protected override bool ProcessCmdKey(ref Message msg, Keys keys)
    {
        if (Through) return base.ProcessCmdKey(ref msg, keys);
        if (keys == Keys.Escape) { Dismiss(); return true; }
        if (keys is Keys.Enter or Keys.Space)
        {
            _keyboard = true;
            InvokeItem(_focus);
            return true;
        }
        if (keys is Keys.Tab or (Keys.Shift | Keys.Tab) or Keys.Right or Keys.Left or Keys.Down or Keys.Up)
        {
            bool previous = keys is Keys.Left or Keys.Up or (Keys.Shift | Keys.Tab);
            _keyboard = true;
            do { _focus = (_focus + (previous ? Count - 1 : 1)) % Count; } while (!Available(_focus));
            AccessibilityNotifyClients(AccessibleEvents.Focus, _focus + 1);
            Redraw();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keys);
    }

    private string Hint()
    {
        if (!Readings.Connected) return PilotState.SnapshotStatus;
        if (PilotState.Notice.Length > 0 && !Through) return PilotState.Notice;
        if (PilotState.GetBool("Diagnostics.ThermalHold")) return "温度保护中";
        if (Highlight is >= 0 and < Expand) return Preferences[Highlight] + "偏好  ·  离电开盖";
        if (Highlight == Disc || _pinned) return Readings.Age(Readings.BatteryMode ? "Energy.SampledUtc" : "UpdatedAt");
        if (Highlight >= 0) return ItemTitle(Highlight);
        if (Readings.BatteryMode && Readings.Battery is <= 15) return "电量偏低";
        return "";
    }

    private static string[] Details()
    {
        string Metric(string path, string unit, string format = "0.0") => Readings.Value(path) is double n ? n.ToString(format) + unit : "—";
        var cpu = Metric("Sensors.CoreWatts", " W", "0.00");
        var apu = Metric("Sensors.PackageWatts", " W");
        var temp = Metric("Sensors.Temp", " °C");
        var cc6 = Metric("Sensors.Cc6", "%");
        string tier = Readings.Tier(PilotState.Get("LoadTier"));
        return new[] { $"16 核 {cpu}    ·    APU FAST {apu}", $"{tier}    ·    Tctl {temp}    ·    CC6 {cc6}" };
    }

    internal void RefreshData()
    {
        if (!IsHandleCreated || IsDisposed || !Visible || CanRefresh?.Invoke() == false) return;
        Redraw();
    }
    private void Redraw()
    {
        if (!IsHandleCreated || IsDisposed || !Visible) return;
        // Hidden numbers do not affect the bitmap. Match the alpha actually used by the renderer.
        var signature = new PaintState(LayoutName, Silk, Through, Size, Highlight, _keyboard, _panelOpen,
            Readings.Battery, OrbitArt.HaloAlpha(Readings.HaloWatts(), Silk), Readings.Preference, Readings.BoostEnd,
            PilotClient.Writable && !PilotState.Sending, PilotState.Error, Hint(),
            ShowReadout ? Readings.Readout : "", ShowReadout && Detail ? string.Join('|', Details()) : "");
        if (signature == _last) return;
        using var surface = Render();
        Present(surface);
        _last = signature;
        Paints++;
    }
    internal Bitmap Render(bool preview = false)
    {
        var bmp = new Bitmap(Width, Height, PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(preview ? Color.Black : Color.Transparent);
        g.ScaleTransform(ScaleFactor, ScaleFactor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        if (!Through && !preview)
        {
            using var hitTest = new SolidBrush(Color.FromArgb(1, 0, 0, 0));
            // Keep pointer tracking across the transparent gaps leading to the duration row.
            if (_panelOpen) g.FillRectangle(hitTest, 0, 0, _width, Height / ScaleFactor);
            else g.FillRectangles(hitTest, _targets);
        }
        var disc = _targets[Disc];
        OrbitArt.Disc(g, disc, Readings.Battery, Readings.HaloWatts(), Silk);
        if (ShowReadout) OrbitDiscView.DrawReadout(g, disc);
        for (int i = 0; i < Count; i++)
        {
            var bounds = _targets[i];
            var center = new PointF(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
            if (_keyboard && _focus == i) OrbitArt.FocusArc(g, bounds, Style.Fg);
            if (i == Disc) continue;
            bool selected = i < Expand ? i == Readings.Preference : i == Expand && Readings.BoostEnd != null;
            bool active = selected || Highlight == i;
            Color ink = !Through && !Available(i) ? Color.FromArgb(97, 103, 115) : active ? Style.Fg : Style.Dim;
            if (i >= FirstDuration && i < Cancel)
                DrawText(g, Durations[i - FirstDuration].ToString(), center, ink, 14);
            else
            {
                var glyph = i < Expand ? OrbitArt.Mode(i) : i == Cancel ? OrbitGlyph.Cancel : OrbitGlyph.Timer;
                float side = bounds.Height * (selected ? .51f : .44f);
                OrbitArt.Draw(g, glyph, new RectangleF(center.X - side / 2, center.Y - side / 2, side, side), ink);
            }
            if (selected)
            {
                var point = new PointF(center.X, bounds.Bottom - 5);
                OrbitArt.Dot(g, point, 4.5f, Color.FromArgb(40, 200, 225, 255));
                OrbitArt.Dot(g, point, 2, Style.Fg);
            }
        }
        string hint = Hint();
        bool warning = !Readings.Connected || PilotState.Error || hint is "温度保护中" or "电量偏低";
        if (hint.Length > 0) DrawText(g, hint, new PointF(_width / 2, _hintY), warning ? Style.Amber : Style.Dim);
        if (ShowReadout && Detail)
        {
            string[] lines = Details();
            DrawText(g, lines[0], new PointF(_width / 2, _hintY + 26), Style.Fg);
            DrawText(g, lines[1], new PointF(_width / 2, _hintY + 49), Style.Dim);
        }
        if (_panelOpen)
        {
            var title = Readings.BoostEnd == null ? "限时释放  ·  分钟" : Readings.Boost;
            DrawText(g, title, new PointF(_width / 2, _targets[FirstDuration].Top - 13), Style.Fg);
        }
        return bmp;
    }

    private void DrawText(Graphics g, string text, PointF center, Color color, int size = 12)
    {
        using var font = new Font("Microsoft YaHei UI", size * Math.Max(1, _zoom / 100f), GraphicsUnit.Pixel);
        using var ink = new SolidBrush(color);
        using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
        float width = Math.Min(_width - 4, 2 * Math.Min(center.X, _width - center.X));
        var rect = new RectangleF(center.X - width / 2, center.Y - 15, width, 30);
        using var shadow = new SolidBrush(Color.FromArgb(205, Color.Black));
        var offset = rect;
        offset.Offset(0, 1);
        g.DrawString(text, font, shadow, offset, format);
        g.DrawString(text, font, ink, rect, format);
    }

    private void Present(Bitmap bitmap)
    {
        IntPtr dc=CreateCompatibleDC(IntPtr.Zero), handle=bitmap.GetHbitmap(Color.FromArgb(0));
        IntPtr previous=SelectObject(dc,handle);
        try
        {
            var origin=Point.Empty;
            var position=Location;
            var size=bitmap.Size;
            int blend=0x01FF0000; // AC_SRC_OVER, constant alpha 255, per-pixel alpha
            if (!UpdateLayeredWindow(Handle,IntPtr.Zero,ref position,ref size,dc,ref origin,0,ref blend,2))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }
        finally { SelectObject(dc,previous); DeleteObject(handle); DeleteDC(dc); }
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            PilotState.Changed -= RefreshData;
            ContextMenuStrip?.Dispose();
        }
        base.Dispose(disposing);
    }
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr source);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("user32.dll",SetLastError=true)] private static extern bool UpdateLayeredWindow(IntPtr window, IntPtr dest, ref Point point, ref Size size, IntPtr source, ref Point from, int key, ref int blend,int flags);
}
