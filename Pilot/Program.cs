using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RogxPowerDaemon;

internal static class Program
{
    [STAThread]
    private static async Task<int> Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        if (args.Length > 0 && args[0] == "--selftest") { await PilotState.Refresh(); return Render(args.Length > 1 ? args[1] : Path.Combine(AppContext.BaseDirectory, "selftest")); }
        if (args.Length >= 3 && args[0] == "--benchmark") return await Benchmark(args[1], args[2]);
        Application.Run(new TrayApp()); return 0;
    }
    private static int Render(string dir)
    {
        Directory.CreateDirectory(dir);
        using var center = new CenterForm(); using var widget = new WidgetForm();
        foreach (var (form, name) in new[] { ((Form)center, "center.png"), ((Form)widget, "widget.png") })
        { form.Size = name == "center.png" ? new Size(1080, 720) : new Size(430, 270); form.Opacity = 0; form.Show(); Application.DoEvents(); using var bmp = new Bitmap(form.Width, form.Height); form.DrawToBitmap(bmp, new Rectangle(Point.Empty, bmp.Size)); bmp.Save(Path.Combine(dir, name)); form.Hide(); }
        Console.WriteLine("Rendered center.png and widget.png to " + dir); return 0;
    }
    private static async Task<int> Benchmark(string mode, string count)
    {
        if (mode is not ("widget" or "center" or "hidden") || !int.TryParse(count, out var seconds) || seconds is < 1 or > 600) return 2;
        using Form form = mode == "widget" ? new WidgetForm() : new CenterForm(); form.CreateControl(); var sw = Stopwatch.StartNew(); var renders = 0;
        while (sw.Elapsed.TotalSeconds < seconds) { await PilotState.Refresh(); if (mode != "hidden") { using var bmp = new Bitmap(form.Width, form.Height); form.DrawToBitmap(bmp, new Rectangle(Point.Empty, bmp.Size)); renders++; } await Task.Delay(mode == "widget" ? 8000 : 1000); }
        Console.WriteLine($"mode={mode} seconds={seconds} renders={renders} cpu_ms={Process.GetCurrentProcess().TotalProcessorTime.TotalMilliseconds:0}"); return 0;
    }
}

internal static class PilotState
{
    private const string PathName = "C:/ProgramData/RogxPowerDaemon/state.json";
    public static JsonObject Data { get; private set; } = new();
    public static event Action? Changed;
    public static async Task Refresh()
    { try { if (!File.Exists(PathName)) return; var data = JsonNode.Parse(await File.ReadAllTextAsync(PathName, Encoding.UTF8)) as JsonObject; if (data is not null) { Data = data; Changed?.Invoke(); } } catch (IOException) { } catch (JsonException) { } catch (UnauthorizedAccessException) { } }
    public static string Get(string path, string fallback = "—") { JsonNode? n = Data; foreach (var p in path.Split('.')) n = n is JsonObject o && o.TryGetPropertyValue(p, out var x) ? x : null; return n?.ToString() is { Length: > 0 } s ? s : fallback; }
    public static async Task<string> Send(object patch)
    { try { using var p = new NamedPipeClientStream(".", "RogxPilot.v3", PipeDirection.InOut, PipeOptions.Asynchronous); using var c = new CancellationTokenSource(TimeSpan.FromSeconds(2)); await p.ConnectAsync(c.Token); using var rd = new StreamReader(p, Encoding.UTF8, false, 1024, true); using var wr = new StreamWriter(p, new UTF8Encoding(false), 1024, true) { AutoFlush = true }; await wr.WriteLineAsync(JsonSerializer.Serialize(patch)); return await rd.ReadLineAsync(c.Token) ?? "守护进程未返回结果"; } catch (Exception e) when (e is IOException or OperationCanceledException or UnauthorizedAccessException) { return "管道连接失败：" + e.Message; } }
}

internal static class Style
{
    public static readonly Color Bg = Color.FromArgb(16, 19, 25), Card = Color.FromArgb(32, 38, 48), Fg = Color.FromArgb(235, 239, 246), Dim = Color.FromArgb(151, 162, 179), Blue = Color.FromArgb(105, 181, 255);
    public static Label Label(string s, int size = 10, bool bold = false, Color? color = null) => new() { Text = s, AutoSize = true, ForeColor = color ?? Fg, Font = new Font("Microsoft YaHei UI", size, bold ? FontStyle.Bold : FontStyle.Regular), Margin = new Padding(5, 7, 5, 7) };
    public static Button Button(string s, Action click) { var b = new Button { Text = s, AutoSize = true, BackColor = Card, ForeColor = Fg, FlatStyle = FlatStyle.Flat, Font = new Font("Microsoft YaHei UI", 9), Padding = new Padding(8, 4, 8, 4), Margin = new Padding(4) }; b.FlatAppearance.BorderColor = Color.FromArgb(62, 72, 88); b.Click += (_, _) => click(); return b; }
    public static FlowLayoutPanel Row() => new() { AutoSize = true, Dock = DockStyle.Top, WrapContents = true, Margin = new Padding(0, 3, 0, 6) };
    public static async void Send(object patch) => MessageBox.Show(await PilotState.Send(patch), "ROGX Pilot");
}

internal sealed class TrayApp : ApplicationContext
{
    private readonly NotifyIcon icon;
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 1000 };
    private CenterForm? quickPanel;
    private CenterForm? controlCenter;
    private WidgetForm? widget;
    public TrayApp()
    {
        icon = new NotifyIcon { Text = "ROGX Pilot", Icon = SystemIcons.Application, Visible = true, ContextMenuStrip = new ContextMenuStrip() };
        icon.ContextMenuStrip.Items.Add("快捷控制", null, (_, _) => OpenQuick());
        icon.ContextMenuStrip.Items.Add("控制中心", null, (_, _) => OpenCenter());
        icon.ContextMenuStrip.Items.Add("显示桌面组件", null, (_, _) => ToggleWidget());
        icon.ContextMenuStrip.Items.Add("切换组件鼠标穿透", null, (_, _) => widget?.ToggleClickThrough());
        icon.ContextMenuStrip.Items.Add("退出", null, (_, _) => ExitThread());
        icon.DoubleClick += (_, _) => OpenQuick();
        timer.Tick += async (_, _) =>
        {
            var panelOpen = quickPanel?.Visible == true && quickPanel.WindowState != FormWindowState.Minimized || controlCenter?.Visible == true && controlCenter.WindowState != FormWindowState.Minimized;
            if (!panelOpen) { timer.Stop(); return; }
            await PilotState.Refresh();
        };
    }
    private void OpenQuick() { quickPanel ??= new CenterForm(true); quickPanel.FormClosed += (_, _) => quickPanel = null; quickPanel.Show(); quickPanel.BringToFront(); timer.Start(); _ = PilotState.Refresh(); }
    private void OpenCenter() { controlCenter ??= new CenterForm(); controlCenter.FormClosed += (_, _) => controlCenter = null; controlCenter.Show(); controlCenter.BringToFront(); timer.Start(); _ = PilotState.Refresh(); }
    private void ToggleWidget() { if (widget?.Visible == true) widget.Hide(); else { widget ??= new WidgetForm(); widget.FormClosed += (_, _) => widget = null; widget.Show(); } }
    protected override void ExitThreadCore() { timer.Stop(); icon.Visible = false; icon.Dispose(); quickPanel?.Close(); controlCenter?.Close(); widget?.Close(); base.ExitThreadCore(); }
}

internal sealed class CenterForm : Form
{
    private readonly FlowLayoutPanel content = new() { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(22, 8, 22, 20) };
    private readonly Dictionary<string, Label> liveSections = new();
    private readonly bool quick;
    public CenterForm(bool quick = false)
    {
        this.quick = quick; Text = quick ? "ROGX Pilot · 快捷控制" : "ROGX Pilot · 控制中心"; BackColor = Style.Bg; ForeColor = Style.Fg; Font = new Font("Microsoft YaHei UI", 9); MinimumSize = new Size(760, 540); Size = new Size(1080, 720); AutoScaleMode = AutoScaleMode.Dpi;
        var head = new Panel { Dock = DockStyle.Top, Height = 70, BackColor = Color.FromArgb(24, 29, 38), Padding = new Padding(22, 12, 10, 6) }; head.Controls.Add(Style.Label("ROGX Pilot", 20, true, Style.Blue)); Controls.Add(content); Controls.Add(head); head.BringToFront(); Build(); PilotState.Changed += RefreshState; FormClosed += (_, _) => PilotState.Changed -= RefreshState;
    }
    private void Build()
    {
        Section("overview", "实时概览", OverviewText());
        Section("decision", "智能决策", DecisionText());
        Section("sensors", "CPU / SoC / 图形", SensorsText());
        if (!quick) Section("cores", "逐核 CO 与休眠率", PerCoreSummary());
        var r = Style.Row();
        r.Controls.Add(Style.Button("自动", () => Style.Send(new { Enabled = true, Mode = "auto" })));
        r.Controls.Add(Style.Button("手动", () => Style.Send(new { Enabled = true, Mode = "manual" })));
        r.Controls.Add(Style.Button("暂停调档", () => Style.Send(new { Enabled = false })));
        foreach (var x in new[] { ("续航优先", -2), ("均衡", 0), ("性能优先", 2) })
            r.Controls.Add(Style.Button(x.Item1, () => Style.Send(new { Bias = x.Item2 })));
        content.Controls.Add(r);
        var settings = Style.Row(); settings.Controls.Add(Style.Label("目标续航")); var mins = new NumericUpDown { Minimum = 0, Maximum = 720, Width = 74 }; settings.Controls.Add(mins); settings.Controls.Add(Style.Button("保存", () => Style.Send(new { TargetMinutes = (int)mins.Value }))); settings.Controls.Add(Style.Label("充电上限")); var charge = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 72 }; charge.Items.AddRange(new object[] { "自动", "60%", "70%", "80%", "90%", "100%" }); charge.SelectedIndex = 0; settings.Controls.Add(charge); settings.Controls.Add(Style.Button("保存", () => Style.Send(new { ChargeLimit = charge.SelectedIndex == 0 ? 0 : 60 + (charge.SelectedIndex - 1) * 10 }))); settings.Controls.Add(Style.Label("刷新率")); foreach (var hz in new[] { 0, 60, 180 }) settings.Controls.Add(Style.Button(hz == 0 ? "自动刷新" : hz + " Hz", () => Style.Send(new { RefreshHz = hz }))); content.Controls.Add(settings);
        var tiers = Style.Row(); foreach (var tier in new[] { "Idle", "Light", "Work", "Compute", "Graphics" }) tiers.Controls.Add(Style.Button(tier, () => Style.Send(new { ManualTier = tier }))); foreach (var fps in new[] { 30, 60, 90, 120, 180 }) tiers.Controls.Add(Style.Button(fps + " FPS", () => Style.Send(new { TargetFps = fps }))); content.Controls.Add(tiers);
        if (quick) return;
        Section("apps", "应用策略与判断反馈", "反馈与当前 AppId 一起发送"); var apps = Style.Row(); foreach (var c in new[] { ("自动", "auto"), ("游戏", "game"), ("视频", "video"), ("浏览器", "browser"), ("开发", "development"), ("远程", "remote"), ("办公", "office"), ("其他", "other") }) apps.Controls.Add(Style.Button(c.Item1, () => Style.Send(new { Feedback = c.Item2, AppId = PilotState.Get("AppId", "unknown") }))); content.Controls.Add(apps);
        Section("scenes", "场景编辑", "选择场景后，点击偏置数值保存");
        var scenes = Style.Row();
        var selection = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 195 };
        foreach (var location in new[] { "Home", "Away" })
        foreach (var source in new[] { "AC", "PD", "BAT" })
        foreach (var lid in new[] { "Open", "Closed" })
            selection.Items.Add($"{location}_{source}_{lid}");
        selection.SelectedItem = PilotState.Get("ActiveScenario");
        if (selection.SelectedIndex < 0) selection.SelectedItem = "Home_BAT_Open";
        scenes.Controls.Add(selection);
        foreach (var bias in new[] { -2, -1, 0, 1, 2 })
            scenes.Controls.Add(Style.Button("场景偏置 " + bias, () => Style.Send(new { Scene = selection.Text, SceneBias = bias })));
        content.Controls.Add(scenes);
        var opts = Style.Row(); opts.Controls.Add(Style.Button("学习开", () => Style.Send(new { Learn = true }))); opts.Controls.Add(Style.Button("学习关", () => Style.Send(new { Learn = false }))); opts.Controls.Add(Style.Button("软调度开", () => Style.Send(new { SoftPlacement = true }))); opts.Controls.Add(Style.Button("软调度关", () => Style.Send(new { SoftPlacement = false }))); opts.Controls.Add(Style.Button("自适应帧率开", () => Style.Send(new { AdaptiveFrames = true }))); opts.Controls.Add(Style.Button("自适应帧率关", () => Style.Send(new { AdaptiveFrames = false }))); opts.Controls.Add(Style.Button("后台节能开", () => Style.Send(new { EcoBackground = true }))); opts.Controls.Add(Style.Button("后台节能关", () => Style.Send(new { EcoBackground = false }))); foreach (var n in new[] { 5, 15, 30, 60 }) opts.Controls.Add(Style.Button("限时释放 " + n + " 分钟", () => Style.Send(new { BoostMinutes = n }))); content.Controls.Add(opts);
        Section("history", "学习与历史", HistorySummary()); Section("diagnostics", "诊断与回退", DiagnosticsSummary()); content.Controls.Add(Style.Button("禁用逐核 CO（需确认）", () => { if (MessageBox.Show("发送 ResetPerCore 请求并禁用逐核功能？", "确认操作", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes) Style.Send(new { ResetPerCore = true }); }));
    }
    private void Section(string key, string title, string text)
    {
        var panel = new Panel { Width = 980, Height = 58, BackColor = Style.Card, Padding = new Padding(12, 4, 8, 4), Margin = new Padding(0, 5, 0, 5) };
        panel.Controls.Add(Style.Label(title, 10, true, Style.Blue));
        var value = Style.Label(text, 10);
        panel.Controls.Add(value);
        liveSections[key] = value;
        content.Controls.Add(panel);
    }
    private string OverviewText() => $"整机放电 {PilotState.Get("Energy.Watts")} W     预计 {PilotState.Get("MinutesLeft")} 分钟     电量 {PilotState.Get("Energy.RemainingWh")} / {PilotState.Get("Energy.FullWh")} Wh";
    private string DecisionText() => PilotState.Get("Decision", "等待守护进程状态") + "   ·   " + PilotState.Get("Category") + "   ·   " + PilotState.Get("AppId");
    private string SensorsText() => $"核心 {PilotState.Get("Sensors.CoreWatts")} W   封装 {PilotState.Get("Sensors.PackageWatts")} W   CC6 {PilotState.Get("Sensors.Cc6")}%   GPU {PilotState.Get("Sensors.GfxMHz")} MHz   温度 {PilotState.Get("Sensors.Temp")}°C";
    internal static string HistorySummary() => SummarizeJson(PilotState.Data["History"], "暂无学习历史");
    private static string DiagnosticsSummary() => SummarizeJson(PilotState.Data["Diagnostics"], "暂无诊断");
    private static string SummarizeJson(JsonNode? node, string empty)
    {
        if (node is null) return empty;
        if (node is JsonArray array) return array.Count == 0 ? empty : $"记录 {array.Count} 条，最近 {ShortValue(array[^1])}";
        if (node is JsonObject obj)
        {
            var count = obj["Count"]?.ToString();
            if (count is null && obj["Entries"] is JsonArray entries) count = entries.Count.ToString();
            var latest = obj["Latest"] ?? obj["Last"] ?? obj["Summary"];
            if (count is not null || latest is not null) return $"记录 {count ?? "—"} 条，最近 {ShortValue(latest)}";
            return string.Join(" · ", obj.Take(3).Select(pair => pair.Key + " " + ShortValue(pair.Value)));
        }
        return ShortValue(node);
    }
    private static string ShortValue(JsonNode? node)
    {
        var value = node?.ToString() ?? "—";
        return value.Length > 100 ? value[..100] + "…" : value;
    }
    private static string PerCoreSummary()
    {
        var cc6 = PilotState.Data["Sensors"]?["CoreCc6"] as JsonArray;
        var power = PilotState.Data["Sensors"]?["CorePower"] as JsonArray;
        var offsets = PilotState.Data["AppliedCoreOffsets"] as JsonArray;
        var count = Math.Max(offsets?.Count ?? 0, Math.Max(cc6?.Count ?? 0, power?.Count ?? 0));
        if (count == 0) return "逐核传感器数据暂不可用";
        static string Value(JsonArray? values, int i, string unit = "") =>
            values != null && i < values.Count && values[i] is JsonNode node ? node.ToString() + unit : "—";
        var items = new List<string>();
        for (var i = 0; i < count; i++)
            items.Add($"C{i}: CO {Value(offsets, i)} / {Value(power, i, " W")} / CC6 {Value(cc6, i, "%")}");
        return string.Join("    ", items);
    }
    private void RefreshState()
    {
        if (IsDisposed || !IsHandleCreated) return;
        BeginInvoke(() =>
        {
            liveSections["overview"].Text = OverviewText();
            liveSections["decision"].Text = DecisionText();
            liveSections["sensors"].Text = SensorsText();
            if (liveSections.TryGetValue("cores", out var cores)) cores.Text = PerCoreSummary();
            if (liveSections.TryGetValue("history", out var history)) history.Text = HistorySummary();
            if (liveSections.TryGetValue("diagnostics", out var diagnostics)) diagnostics.Text = DiagnosticsSummary();
        });
    }
}

internal sealed class WidgetForm : Form
{
    private readonly Label main = Style.Label("读取状态中…", 15, true);
    private readonly Label detail = Style.Label("", 10, false, Style.Dim);
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 8000 };
    private int view;
    private bool clickThrough;
    private long originalExtendedStyle;
    private bool styleCaptured;
    public WidgetForm()
    {
        Text = "ROGX Pilot Widget"; FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true; BackColor = Style.Bg; Opacity = .94; Size = new Size(430, 300); AutoScaleMode = AutoScaleMode.Dpi;
        var stack = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(18), BackColor = Style.Bg };
        Controls.Add(stack); stack.Controls.Add(Style.Label("ROGX  PILOT", 10, true, Style.Blue)); stack.Controls.Add(main); stack.Controls.Add(detail);
        var buttons = Style.Row(); buttons.Controls.Add(Style.Button("切换布局", () => { view = (view + 1) % 3; UpdateData(); })); buttons.Controls.Add(Style.Button("鼠标穿透", ToggleClickThrough)); buttons.Controls.Add(Style.Button("控制中心", () => { using var c = new CenterForm(); c.ShowDialog(this); })); stack.Controls.Add(buttons);
        Point origin = Point.Empty; bool moving = false; MouseDown += (_, e) => { if (!clickThrough && e.Button == MouseButtons.Left) { moving = true; origin = e.Location; } }; MouseMove += (_, e) => { if (moving) Location = new Point(Left + e.X - origin.X, Top + e.Y - origin.Y); }; MouseUp += (_, _) => moving = false;
        timer.Tick += async (_, _) => { if (!PresentationVisible()) { timer.Stop(); return; } await PilotState.Refresh(); UpdateData(); };
        Shown += async (_, _) => { CaptureWindowStyle(); await PilotState.Refresh(); UpdateData(); timer.Start(); };
        VisibleChanged += (_, _) => { if (Visible) timer.Start(); else timer.Stop(); };
        FormClosed += (_, _) => timer.Dispose();
    }
    public void ToggleClickThrough()
    {
        if (!IsHandleCreated) return;
        CaptureWindowStyle();
        clickThrough = !clickThrough;
        var current = GetWindowLong(Handle, -20).ToInt64();
        var next = clickThrough ? current | 0x20L : (current & ~0x20L) | (originalExtendedStyle & 0x20L);
        SetWindowLong(Handle, -20, new IntPtr(next));
    }
    private void CaptureWindowStyle()
    {
        if (styleCaptured || !IsHandleCreated) return;
        originalExtendedStyle = GetWindowLong(Handle, -20).ToInt64();
        styleCaptured = true;
    }
    private void UpdateData()
    {
        main.Text = PilotState.Get("Energy.Watts") + " W    ·    " + PilotState.Get("MinutesLeft") + " 分钟";
        var trend = CenterForm.HistorySummary();
        var overview = "场景 " + PilotState.Get("Category");
        var standard = overview + Environment.NewLine + "近期 " + trend + Environment.NewLine + "核心 " + PilotState.Get("Sensors.CoreWatts") + " W   封装 " + PilotState.Get("Sensors.PackageWatts") + " W";
        var detailed = standard + Environment.NewLine + "GPU " + PilotState.Get("Sensors.GfxMHz") + " MHz   温度 " + PilotState.Get("Sensors.Temp") + "°C" + Environment.NewLine + "CC6 " + PilotState.Get("Sensors.Cc6") + "%   充电功率 " + PilotState.Get("Energy.ChargeWatts") + " W";
        detail.Text = view == 0 ? overview : view == 1 ? standard : detailed;
        Height = view == 0 ? 165 : view == 1 ? 235 : 300;
    }
    private bool PresentationVisible() => Visible && WindowState != FormWindowState.Minimized && IsOnDefaultDesktop() && !CoveredByForegroundWindow();
    private bool CoveredByForegroundWindow()
    {
        var foreground = GetForegroundWindow();
        if (foreground == IntPtr.Zero || foreground == Handle) return false;
        if (!GetWindowRect(foreground, out var rect)) return false;
        return rect.Left <= Left && rect.Top <= Top && rect.Right >= Right && rect.Bottom >= Bottom;
    }
    private static bool IsOnDefaultDesktop()
    {
        var desktop = OpenInputDesktop(0, false, 0x0001);
        if (desktop == IntPtr.Zero) return false;
        try
        {
            var name = new System.Text.StringBuilder(128);
            return GetUserObjectInformation(desktop, 2, name, name.Capacity * 2, out _) && name.ToString().Equals("Default", StringComparison.OrdinalIgnoreCase);
        }
        finally { CloseDesktop(desktop); }
    }
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)] private struct WindowRect { public int Left, Top, Right, Bottom; }
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLong(IntPtr h, int i);
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLong(IntPtr h, int i, IntPtr v);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out WindowRect r);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool CloseDesktop(IntPtr desktop);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)] private static extern bool GetUserObjectInformation(IntPtr h, int index, System.Text.StringBuilder info, int length, out int needed);
}
