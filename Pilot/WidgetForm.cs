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
    private bool _silk, _hover, _through, _moved;
    private int _zoom = 100, _focus;
    private Point? _drag;
    private readonly ContextMenuStrip _preferences = Eclipse.Menu();
    private readonly Action? _openCenter;
    private readonly Dictionary<string, Bitmap> _assets = new();
    private Bitmap? _art;
    private string _artKey = "", _last = "";
    private bool Small => _layout == "极简";
    private bool Detail => _layout == "详细";
    private bool ControlsShown => !_through && (_hover || ContainsFocus || _preferences.Visible);
    private float ScaleFactor => DeviceDpi / 96f * _zoom / 100f;
    private static readonly string[] Preferences = { "续航", "均衡", "性能" };
    private static readonly Color Ink = Color.FromArgb(244,244,247), Dim = Color.FromArgb(161,165,176);
    public int Paints { get; private set; }
    protected override bool ShowWithoutActivation => true;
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
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.Manual;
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
        foreach (var name in Preferences) _preferences.Items.Add(name, null, (_, _) => Choose(Array.IndexOf(Preferences, name)));
        _preferences.Closed += (_, _) => Redraw();
        DpiChanged += (_, _) => SetLayout(_layout);
        PilotState.Changed += RefreshData;
    }

    private void Choose(int index) => Style.Send(new { Bias = (index - 1) * 2 });
    public void SetTheme(bool silk) { _silk = silk; Redraw(); }
    public void SetLayout(string layout)
    {
        _layout = layout;
        _focus = Math.Sign(PilotState.GetInt("Options.Bias")) + 1;
        int w = Small ? 374 : 736, h = Small ? 198 : Detail ? 512 : 420;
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
        if (Small ? x > 318 && y < 55 : x > 608 && y < 75) SetLayout(Small ? "标准" : "极简");
        else if (Small && x > 278 && y > 126 || _silk && !Small && x is > 318 and < 425 && y is > 325 and < 387)
            _preferences.Show(this, e.Location);
        else if (!Small && !_silk && x is >= 36 and < 252 && y is > 338 and < 391) Choose((int)(x-36)/72);
    }
    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left) { _moved = true; _openCenter?.Invoke(); }
        base.OnMouseDoubleClick(e);
    }
    protected override bool ProcessCmdKey(ref Message msg, Keys keys)
    {
        if (keys == Keys.Escape) { _preferences.Close(); SetLayout("极简"); return true; }
        if (keys == Keys.Enter) { if (_focus == 3) SetLayout(Small ? "标准" : "极简"); else Choose(_focus); return true; }
        if (keys is Keys.Tab or Keys.Right or Keys.Left)
        {
            _focus = (_focus + (keys == Keys.Left ? 3 : 1)) % 4;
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
            Number("Energy.ChargeWatts") > 0, PilotState.Get("PowerSource"), PilotState.Get("Options.Bias"),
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
    // The selected references already include the 35% / 38% exposure. Use only their art regions.
    private Bitmap Artwork(double? battery, double? watts)
    {
        string asset = _silk ? "silk" : Small ? "eclipse-compact" : "eclipse";
        int load = (int)Math.Clamp(Math.Round((watts ?? 10)/2), 0, 16);
        string key = $"{asset}:{battery}:{load}";
        if (_art != null && _artKey == key) return _art;
        if (!_assets.TryGetValue(asset, out var png))
        {
            using var stream = typeof(WidgetForm).Assembly.GetManifestResourceStream($"RogxPowerDaemon.design.{asset}.png");
            using var image = Image.FromStream(stream!);
            _assets[asset] = png = new Bitmap(image);
        }
        var bounds = _silk ? new Rectangle(0,184,736,135) : Small ? new Rectangle(176,0,198,189) : new Rectangle(290,0,446,420);
        _art?.Dispose();
        _art = png.Clone(bounds, PixelFormat.Format32bppArgb);
        var data = _art.LockBits(new Rectangle(Point.Empty, _art.Size), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
        var pixels = new int[data.Width * data.Height];
        Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
        for (int i = 0; i < pixels.Length; i++)
        {
            int x = i % data.Width + bounds.X, y = i / data.Width + bounds.Y;
            if (!_silk && (Small ? x > 330 && y < 35 || x > 290 && y > 144 : x > 630 && y > 34 && y < 54)) { pixels[i]=0; continue; }
            double exposure = 1 + (load-5)*0.035;
            if (!_silk && battery.HasValue)
            {
                double angle = Math.Atan2(y - (Small ? 86 : 210), x - (Small ? 276 : 533)) + .72;
                double width = 0.2 + battery.Value * .017;
                exposure *= .14 + .86 * Math.Clamp((width + .35 - Math.Abs(angle)) / .7, 0, 1);
            }
            int color = pixels[i];
            int r = Math.Min(255,(int)Math.Round(((color>>16)&255)*exposure));
            int g = Math.Min(255,(int)Math.Round(((color>>8)&255)*exposure));
            int b = Math.Min(255,(int)Math.Round((color&255)*exposure));
            int alpha = Math.Max(r,Math.Max(g,b));
            pixels[i] = alpha == 0 ? 0 : (alpha<<24) | ((255*r/alpha)<<16) | ((255*g/alpha)<<8) | (255*b/alpha);
        }
        Marshal.Copy(pixels, 0, data.Scan0, pixels.Length);
        _art.UnlockBits(data);
        _artKey = key;
        return _art;
    }

    internal Bitmap Render(bool preview = false)
    {
        var bmp = new Bitmap(Width, Height, PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(preview ? Color.Black : Color.FromArgb(1,0,0,0));
        g.ScaleTransform(ScaleFactor, ScaleFactor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        var battery = Battery();
        bool dc = PilotState.Get("PowerSource") == "BAT";
        double? watts = dc ? SmoothedWatts() : null;
        var art = Artwork(battery, watts);
        if (_silk)
        {
            float h = (float)(135 * Math.Clamp(.7+(watts ?? 10)*.03,.7,1.25));
            if (Small) g.DrawImage(art, 170, 85-h*.33f, 204, h*.66f);
            else g.DrawImage(art, 0, 251-h/2, 736,h);
        }
        else g.DrawImage(art, Small ? 176 : 290, 0, art.Width, art.Height);
        void TextAt(string value, float x, float y, float size, Color color, string family = "Microsoft YaHei UI", FontStyle style = FontStyle.Regular)
        {
            using var font = new Font(family, size, style, GraphicsUnit.Pixel);
            using var brush = new SolidBrush(color);
            g.DrawString(value, font, brush, x, y, StringFormat.GenericTypographic);
        }
        using var pen = new Pen(Dim, 1.25f);
        using var bold = new Pen(Ink, 1.8f);
        bool show = ControlsShown || preview;
        if (!Small)
        {
            using var brush = new SolidBrush(Color.Gainsboro);
            foreach (int x in new[] { 52,59 }) g.FillPolygon(brush,new Point[] {new(x,51),new(x+9,37),new(x+14,37),new(x+5,51)});
            g.FillPolygon(brush,new Point[] {new(67,51),new(71,45),new(75,51)});
            TextAt("P I L O T",85,36,12,Color.Gainsboro,"Segoe UI",FontStyle.Bold);
        }
        if (show)
        {
            int x = Small ? 346 : 641, y = Small ? 23 : 44;
            foreach (int dx in new[] {-1,1}) foreach(int dy in new[] {-1,1})
            {
                int a=Small ? 7 : 2, b=Small ? 3 : 7;
                g.DrawLines(pen,new Point[]{new(x+dx*b,y+dy*a), new(x+dx*a,y+dy*a), new(x+dx*a,y+dy*b)});
            }
            if (!Small) TextAt("常驻",658,35,12,Dim);
            if (ContainsFocus && _focus == 3) g.DrawRectangle(pen,x-13,y-13,Small ? 26:63,26);
        }
        int left=Small ? 21 : _silk ? 333 : 52, top=Small ? 36 : _silk ? 65 : 107;
        string caption = dc ? "预计续航" : PilotState.Get("PowerSource") is "AC" or "PD" ? "外接供电" : "等待遥测";
        if (battery <= 20 && dc) caption += "  ·  低电量";
        if (PilotState.GetBool("Diagnostics.ThermalHold")) caption += "  ·  温度保护";
        TextAt(caption, left,top,Small ? 13:15,Color.Silver);
        int start=Small ? 19 : _silk ? 288 : 53, baseline=Small ? 108 : _silk ? 163 : 228;
        float digit=Small ? 54 : _silk ? 74:98;
        if (dc && Number("MinutesLeft") is >= 0 and < 6000)
        {
            int minutes = (int)Number("MinutesLeft")!.Value;
            if (minutes >= 600) digit *= .79f;
            float hWidth = digit * (minutes >= 600 ? 1.08f : .54f);
            void Digit(string value, float x, float size, Color color) => TextAt(value,x,baseline-size*1.08f,size,color,"Segoe UI Light");
            Digit((minutes/60).ToString(),start,digit,Ink);
            Digit("h",start+hWidth,digit*.34f,Dim);
            Digit((minutes%60).ToString("00"),start+hWidth+digit*.31f,digit,Ink);
            Digit("m",start+hWidth+digit*1.39f,digit*.34f,Dim);
        }
        else
        {
            string label = dc || PilotState.Get("PowerSource") is not ("AC" or "PD") ? "—" : Number("Energy.ChargeWatts") > 0 ? "充电中" : "已接电";
            TextAt(label,start,baseline-digit*.8f,digit*.56f,Ink);
        }
        int bx=Small ? 23 : _silk ? 221:53, by=Small ? 150 : _silk ? 348:283;
        g.DrawRectangle(pen,bx,by,17,10);
        g.DrawLine(pen,bx+20,by+3,bx+20,by+7);
        if (battery.HasValue) g.FillRectangle(Brushes.Silver,bx+2,by+2,(float)battery.Value*.13f,6);
        TextAt(battery.HasValue ? $"{battery:0}%" : "—",bx+27,by-6,Small ? 15:17,Color.Gainsboro,"Segoe UI");
        int px=Small ? 96 : _silk ? 454 : 141;
        g.DrawLines(pen, new Point[] {new(px+7,by-3),new(px,by+6),new(px+6,by+6),new(px+4,by+13),new(px+11,by+3),new(px+6,by+3),new(px+7,by-3)});
        TextAt(dc && Number("Energy.Watts") is double power ? $"{power:0.0} W" : "—", px+19,by-6,Small ? 15:17,Color.Gainsboro,"Segoe UI");
        int selected = Math.Sign(PilotState.GetInt("Options.Bias"))+1;
        if (show && (Small || _silk))
        {
            int x = Small ? 305 : 344;
            TextAt(Preferences[ContainsFocus && _focus < 3 ? _focus : selected]+"  ﹀",x,by-5,14,Ink);
            if (ContainsFocus && _focus < 3) g.DrawRectangle(pen,x-6,by-8,62,27);
        }
        else if (show) for (int i=0;i<3;i++)
        {
            int x=52+i*72;
            TextAt(Preferences[i],x,353,15,i==selected ? Ink:Dim,"Microsoft YaHei UI",i==selected ? FontStyle.Bold:FontStyle.Regular);
            if (i==selected) g.DrawLine(bold,x+8,385,x+24,385);
            if (ContainsFocus && _focus==i) g.DrawRectangle(pen,x-5,350,42,32);
        }
        if (Detail) DrawDetails(g);
        return bmp;
    }
    private static void DrawDetails(Graphics g)
    {
        using var font = new Font("Microsoft YaHei UI",14,GraphicsUnit.Pixel);
        string Metric(string path) => Number(path)?.ToString("F1") ?? "—";
        g.DrawString($"核心 {Metric("Sensors.CoreWatts")} W     APU {Metric("Sensors.PackageWatts")} W     {Metric("Sensors.Temp")} °C     CC6 {Metric("Sensors.Cc6")} %",font, Brushes.Gainsboro,50,425);
        g.DrawString(PilotState.Get("ActiveScenarioLabel") + "   ·   " + PilotState.Get("LoadTier"),font,Brushes.Silver,50,455);
        if (PilotState.Data["History"] is not JsonArray history) return;
        var values = history.Select(s => s?["Watts"]?.GetValue<double>()).OfType<double>().ToArray();
        if(values.Length < 2) return;
        double min=values.Min(), range=Math.Max(.5,values.Max()-min);
        g.DrawLines(Pens.Silver,values.Select((w,i) => new PointF(495+184f*i/(values.Length-1),475-(float)(45*(w-min)/range))).ToArray());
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
            _preferences.Dispose();
            _art?.Dispose();
            foreach (var asset in _assets.Values) asset.Dispose();
        }
        base.Dispose(disposing);
    }
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr source);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("user32.dll",SetLastError=true)] private static extern bool UpdateLayeredWindow(IntPtr window, IntPtr dest, ref Point point, ref Size size, IntPtr source, ref Point from, int key, ref int blend,int flags);
}
