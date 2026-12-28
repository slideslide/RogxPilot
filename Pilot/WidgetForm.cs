using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace RogxPowerDaemon;

internal sealed class WidgetForm : Form
{
    private string _layout = "标准";
    private bool _silk, _hover, _through, _moved, _pinned, _panelOpen;
    private int _zoom = 100, _focus, _boostMinutes;
    private string _boostStatus = "";
    private Point? _drag;
    private readonly Action? _openCenter;
    private string _last = "";
    private bool Small => _layout == "极简";
    private bool Detail => _layout == "详细";
    private bool ControlsShown => !_through && (_hover || ContainsFocus || _pinned || _panelOpen);
    private float ScaleFactor => DeviceDpi / 96f * _zoom / 100f;
    private static readonly string[] Preferences = { "续航", "均衡", "性能" };
    private static readonly Color Ink = Color.FromArgb(244,244,247), Dim = Color.FromArgb(161,165,176);
    public int Paints { get; private set; }
    protected override CreateParams CreateParams
    {
        get
        {
            var p = base.CreateParams;
            p.ExStyle |= 0x80000 | 0x80; // Layered tool window
            if (_through) p.ExStyle |= 0x20;
            return p;
        }
    }

    public WidgetForm(Action? openCenter = null)
    {
        _openCenter = openCenter;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TabStop = true;
        AccessibleName = "ROGX Pilot 桌面组件";
        AccessibleRole = AccessibleRole.Pane;
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.Manual;
        _focus = Math.Sign(PilotState.GetInt("Options.Bias")) + 1;
        SetLayout(_layout);
        var menu = Eclipse.Menu();
        foreach (var name in new[] { "极简", "标准", "详细" }) menu.Items.Add(name, null, (_, _) => SetLayout(name));
        menu.Items.Add("月蚀 · 35%", null, (_, _) => SetTheme(false));
        menu.Items.Add("光弦 · 38%", null, (_, _) => SetTheme(true));
        var sizes = new ToolStripMenuItem("缩放");
        foreach (int percent in new[] { 65, 80, 100, 115, 125, 150 })
            sizes.DropDownItems.Add(percent + "%", null, (_, _) => { _zoom = percent; SetLayout(_layout); });
        menu.Items.Add(sizes);
        menu.Items.Add("穿透鼠标 · 在托盘恢复", null, (_, _) => ToggleClickThrough());
        menu.Items.Add("控制中心", null, (_, _) => _openCenter?.Invoke());
        ContextMenuStrip = menu;
        DpiChanged += (_, _) => SetLayout(_layout);
        PilotState.Changed += RefreshData;
    }

    private void Choose(int index) => Style.Send(new { Bias = (index - 1) * 2 });
    private async Task SendBoostAsync(int minutes)
    {
        string? error = await PilotState.Send(new { BoostMinutes = minutes });
        if (IsDisposed) return;
        _boostStatus = error ?? "";
        if (error is null) _boostMinutes = minutes;
        Redraw();
    }
    public void SetTheme(bool silk) { _silk = silk; Redraw(); }
    public void SetLayout(string layout)
    {
        _layout = layout;
        int w = Small ? 374 : 736, h = Small ? 198 + (_panelOpen ? 82 : 0) : Detail ? 512 : 420;
        var area = Screen.FromPoint(IsHandleCreated ? Location : Cursor.Position).WorkingArea;
        int right = IsHandleCreated ? Right : area.Right - 24;
        ClientSize = new Size((int)Math.Round(w * ScaleFactor), (int)Math.Round(h * ScaleFactor));
        Location = new Point(Math.Clamp(right - Width, area.Left, Math.Max(area.Left, area.Right - Width)),
            Math.Clamp(IsHandleCreated ? Top : area.Top + 44, area.Top, Math.Max(area.Top, area.Bottom - Height)));
        Redraw();
    }
    public void ToggleClickThrough()
    {
        _through = !_through;
        _hover = false;
        if (IsHandleCreated) { UpdateStyles(); Redraw(); }
    }
    protected override void OnVisibleChanged(EventArgs e) { base.OnVisibleChanged(e); Redraw(); }
    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hover = true; Redraw(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = false; Redraw(); }
    protected override void OnActivated(EventArgs e) { base.OnActivated(e); Redraw(); }
    protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); Redraw(); }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && !_through) Focus();
        if (e.Button == MouseButtons.Left) { _drag = e.Location; _moved = false; }
        base.OnMouseDown(e);
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_drag is { } start && e.Button == MouseButtons.Left && (Math.Abs(e.X-start.X)+Math.Abs(e.Y-start.Y)>4 || _moved))
        {
            _moved = true;
            Location = new Point(Left + e.X - start.X, Top + e.Y - start.Y);
        }
        base.OnMouseMove(e);
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        _drag = null;
        base.OnMouseUp(e);
        if (_moved || e.Button != MouseButtons.Left) return;
        float x = e.X / ScaleFactor, y = e.Y / ScaleFactor;
        RectangleF expand = ExpandBounds();
        if (expand.Contains(x, y))
        {
            _panelOpen = !_panelOpen;
            _focus = _panelOpen ? 4 : 3;
            _hover = true;
            SetLayout(_layout);
            return;
        }
        RectangleF disc = DiscBounds();
        if (disc.Contains(x, y)) { _pinned = !_pinned; Redraw(); return; }
        RectangleF[] modes = ModeBounds();
        for (int i = 0; i < modes.Length; i++)
            if (modes[i].Contains(x, y)) { Choose(i); _focus = i; Redraw(); return; }
        if (_panelOpen)
        {
            int[] durations = { 5, 15, 30, 60 };
            RectangleF[] buttons = BoostBounds();
            for (int i = 0; i < buttons.Length; i++)
                if (buttons[i].Contains(x, y))
                {
                    int requested = _boostMinutes == durations[i] ? 0 : durations[i];
                    _ = SendBoostAsync(requested);
                    return;
                }
        }
    }
    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left) { _moved = true; _openCenter?.Invoke(); }
        base.OnMouseDoubleClick(e);
    }
    protected override bool ProcessCmdKey(ref Message msg, Keys keys)
    {
        if (keys == Keys.Escape) { _panelOpen = _pinned = false; Redraw(); return true; }
        if (keys == Keys.Enter)
        {
            if (_focus == 3)
            {
                _panelOpen = !_panelOpen;
                _focus = _panelOpen ? 4 : 3;
                SetLayout(_layout);
            }
            else if (_focus >= 4) _ = SendBoostAsync(new[] { 5, 15, 30, 60 }[_focus - 4]);
            else Choose(_focus);
            Redraw();
            return true;
        }
        if (keys is Keys.Tab or Keys.Right or Keys.Left)
        {
            int count = _panelOpen ? 8 : 4;
            _focus = (_focus + (keys == Keys.Left ? count - 1 : 1)) % count;
            Redraw();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keys);
    }

    private static double? Number(string path) => double.TryParse(PilotState.Get(path), NumberStyles.Float,
        CultureInfo.InvariantCulture, out double n) && double.IsFinite(n) ? n : null;
    private static double? Battery()
    {
        double? full = Number("Energy.FullWh"), left = Number("Energy.RemainingWh");
        if (full > 0 && left >= 0 && left <= full) return Math.Round(left.Value * 100 / full.Value);
        return Number("BatteryPercent") is >= 0 and <= 100 ? Number("BatteryPercent") : null;
    }
    private static double? SmoothedWatts()
    {
        if (Number("Energy.Watts") is not > 0) return null;
        if (PilotState.Data["History"] is JsonArray samples)
        {
            var recent = samples.Reverse().Take(5).TakeWhile(s => s?["Watts"] != null).Select(s => s!["Watts"]!.GetValue<double>()).ToArray();
            if (recent.Length > 0) return recent.Average();
        }
        return Number("Energy.Watts");
    }
    private void RefreshData()
    {
        if (!Visible) return;
        string signature = string.Join('|', Battery(), Number("Energy.Watts")?.ToString("F1"), Number("MinutesLeft"),
            Number("Energy.ChargeWatts") > 0, PilotState.Get("PowerSource"), PilotState.Get("Options.Bias"), PilotState.Get("Options.BoostUntilUtc"),
            PilotState.Get("Diagnostics.ThermalHold"), Detail ? PilotState.Get("UpdatedAt") : "");
        if (_last == signature) return;
        _last = signature;
        Redraw();
    }
    private void Redraw()
    {
        if (!IsHandleCreated || !Visible || IsDisposed) return;
        using var surface = Render();
        Present(surface);
        Paints++;
    }
    private RectangleF DiscBounds() => Small ? new RectangleF(119, 4, 136, 136) : new RectangleF(274, 20, 188, 188);
    private RectangleF ExpandBounds() => Small ? new RectangleF(312, 8, 50, 50) : new RectangleF(640, 12, 52, 52);
    private RectangleF[] ModeBounds() => Small
        ? new[] { new RectangleF(103, 142, 52, 52), new RectangleF(161, 142, 52, 52), new RectangleF(219, 142, 52, 52) }
        : new[] { new RectangleF(276, 226, 52, 52), new RectangleF(342, 226, 52, 52), new RectangleF(408, 226, 52, 52) };
    private RectangleF[] BoostBounds() => new[]
    {
        new RectangleF(Width / ScaleFactor / 2 - 104, Small ? 216 : 288, 44, 44),
        new RectangleF(Width / ScaleFactor / 2 - 52, Small ? 216 : 288, 44, 44),
        new RectangleF(Width / ScaleFactor / 2 + 8, Small ? 216 : 288, 44, 44),
        new RectangleF(Width / ScaleFactor / 2 + 60, Small ? 216 : 288, 44, 44)
    };

    internal Bitmap Render(bool preview = false)
    {
        var bmp = new Bitmap(Width, Height, PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(preview ? Color.Black : Color.FromArgb(1, 0, 0, 0));
        g.ScaleTransform(ScaleFactor, ScaleFactor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var battery = Battery();
        bool dc = PilotState.Get("PowerSource") == "BAT";
        double? watts = dc ? SmoothedWatts() : null;
        RectangleF disc = DiscBounds();
        OrbitArt.Disc(g, disc, battery is double b ? (float)b : null, watts is double w ? (float)w : null, _silk);

        int selected = Math.Clamp(Math.Sign(PilotState.GetInt("Options.Bias")) + 1, 0, 2);
        OrbitGlyph[] glyphs = { OrbitArt.Mode(0), OrbitArt.Mode(1), OrbitArt.Mode(2) };
        RectangleF[] modes = ModeBounds();
        for (int i = 0; i < modes.Length; i++)
        {
            RectangleF bounds = modes[i];
            var center = new PointF(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);
            if (i == selected) OrbitArt.Dot(g, new PointF(center.X, bounds.Bottom - 5), 2.1f, Ink);
            if (ContainsFocus && _focus == i) OrbitArt.FocusArc(g, bounds, Color.FromArgb(150, 210, 226, 255));
            OrbitArt.Draw(g, glyphs[i], new RectangleF(center.X - 12, center.Y - 12, 24, 24), i == selected ? Ink : Dim);
        }

        RectangleF expand = ExpandBounds();
        OrbitArt.Draw(g, OrbitGlyph.Sliders, new RectangleF(expand.X + 14, expand.Y + 14, 22, 22), ControlsShown ? Ink : Dim);
        if (ContainsFocus && _focus == 3) OrbitArt.FocusArc(g, expand, Color.FromArgb(150, 210, 226, 255));
        Point mouse = PointToClient(Cursor.Position);
        bool showReadout = _pinned || _hover && disc.Contains(mouse.X / ScaleFactor, mouse.Y / ScaleFactor);
        if (showReadout) DrawReadout(g, disc, battery, watts, dc);
        if (ContainsFocus && _focus < 3) DrawMessage(g, Preferences[_focus], Small ? 164 : 347, Small ? 126 : 281);
        else if (_hover && modes.Any(bounds => bounds.Contains(mouse.X / ScaleFactor, mouse.Y / ScaleFactor)))
        {
            int index = Array.FindIndex(modes, bounds => bounds.Contains(mouse.X / ScaleFactor, mouse.Y / ScaleFactor));
            DrawMessage(g, Preferences[index], Small ? 164 : 347, Small ? 126 : 281);
        }
        else if (ContainsFocus && _focus == 3) DrawMessage(g, "快捷控制", Small ? 292 : 628, Small ? 58 : 64);
        else if (ContainsFocus && _focus >= 4) DrawMessage(g, $"限时释放 {new[] { 5, 15, 30, 60 }[_focus - 4]} 分钟", Small ? 130 : 300, Small ? 204 : 278);
        else if (_hover && expand.Contains(mouse.X / ScaleFactor, mouse.Y / ScaleFactor))
            DrawMessage(g, "快捷控制", Small ? 292 : 628, Small ? 58 : 64);
        if (_panelOpen) DrawBoost(g);
        if (Detail && showReadout) DrawDetails(g);
        return bmp;
    }

    private void DrawReadout(Graphics g, RectangleF disc, double? battery, double? watts, bool dc)
    {
        using var font = new Font("Microsoft YaHei UI", 12, GraphicsUnit.Pixel);
        string percent = battery.HasValue ? $"{battery:0}%" : "电量未知";
        string power = watts.HasValue ? $"{watts:0.0} W" : "功率未知";
        double? minutesLeft = Number("MinutesLeft");
        string time = dc && minutesLeft is >= 0 and < 6000
            ? $"{(int)minutesLeft.Value / 60} 小时 {(int)minutesLeft.Value % 60} 分"
            : PilotState.GetBool("Diagnostics.ThermalHold") ? "温度保护" : "";
        string readout = string.Join("   ·   ", new[] { percent, time, power }.Where(value => !string.IsNullOrWhiteSpace(value)));
        SizeF size = g.MeasureString(readout, font);
        g.DrawString(readout, font, Brushes.Gainsboro, disc.Left + (disc.Width - size.Width) / 2, disc.Bottom - 28);
    }

    private void DrawBoost(Graphics g)
    {
        float center = Width / ScaleFactor / 2;
        OrbitArt.Draw(g, OrbitGlyph.Timer, new RectangleF(center - 140, Small ? 226 : 298, 24, 24), Dim);
        int[] durations = { 5, 15, 30, 60 };
        RectangleF[] bounds = BoostBounds();
        using var font = new Font("Segoe UI", 13, GraphicsUnit.Pixel);
        for (int i = 0; i < durations.Length; i++)
        {
            RectangleF box = bounds[i];
            string value = durations[i].ToString(CultureInfo.InvariantCulture);
            SizeF size = g.MeasureString(value, font);
            g.DrawString(value, font, _boostMinutes == durations[i] ? Brushes.White : Brushes.Silver,
                box.X + (box.Width - size.Width) / 2, box.Y + (box.Height - size.Height) / 2);
            if (_boostMinutes == durations[i]) OrbitArt.Dot(g, new PointF(box.Right - 5, box.Top + 5), 2, Ink);
            if (ContainsFocus && _focus == i + 4) OrbitArt.FocusArc(g, box, Color.FromArgb(150, 210, 226, 255));
        }
        if (_boostStatus.Length > 0) DrawMessage(g, _boostStatus, center - 85, Small ? 258 : 348);
        else if (_boostMinutes > 0) DrawMessage(g, $"限时释放 {_boostMinutes} 分钟", center - 70, Small ? 258 : 348);
    }

    private static void DrawDetails(Graphics g)
    {
        using var font = new Font("Microsoft YaHei UI", 13, GraphicsUnit.Pixel);
        string Metric(string path) => Number(path)?.ToString("F1") ?? "—";
        g.DrawString($"CPU {Metric("Sensors.CoreWatts")} W   SoC {Metric("Sensors.PackageWatts")} W   {Metric("Sensors.Temp")} °C   CC6 {Metric("Sensors.Cc6")} %", font, Brushes.Gainsboro, 50, 425);
        DrawMessage(g, PilotState.Get("ActiveScenarioLabel") + "   ·   " + PilotState.Get("LoadTier"), 50, 455);
    }

    private static void DrawMessage(Graphics g, string message, float x, float y)
    {
        using var font = new Font("Microsoft YaHei UI", 12, GraphicsUnit.Pixel);
        g.DrawString(message, font, Brushes.Gainsboro, x, y);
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
        }
        base.Dispose(disposing);
    }
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr source);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("user32.dll",SetLastError=true)] private static extern bool UpdateLayeredWindow(IntPtr window, IntPtr dest, ref Point point, ref Size size, IntPtr source, ref Point from, int key, ref int blend,int flags);
}
