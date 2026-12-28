using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace RogxPowerDaemon;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        if (args.Length >= 2 && args[0] == "--selftest")
        {
            if (Process.GetCurrentProcess().SessionId != 0) return 2;
            Directory.CreateDirectory(args[1]);
            PilotState.RefreshSync();
            foreach (var mode in new[] { "widget", "center", "quick" })
            {
                using Form form = mode == "widget" ? new WidgetForm() : new CenterForm(mode == "quick");
                if (form is WidgetForm widget)
                {
                    widget.Show();
                    widget.ToggleClickThrough();
                    widget.ToggleClickThrough();
                    using (var current = widget.Render(true)) current.Save(Path.Combine(args[1], "current.png"));
                    var original = PilotState.Data;
                    PilotState.Demo(342, 78);
                    foreach (string layout in new[] { "标准", "极简", "详细", "光弦" })
                    {
                        widget.SetTheme(layout == "光弦");
                        widget.SetLayout(layout == "光弦" ? "标准" : layout);
                        using var display = widget.Render(true);
                        display.Save(Path.Combine(args[1], layout + ".png"));
                    }
                    PilotState.Demo(738, 12);
                    widget.SetTheme(false);
                    widget.SetLayout("极简");
                    using (var low = widget.Render(true)) low.Save(Path.Combine(args[1], "low.png"));
                    PilotState.Restore(original);
                    continue;
                }
                using var bmp = Snapshot(form);
                bmp.Save(Path.Combine(args[1], mode + ".png"));
                var tabs = (CenterForm)form;
                for (int i = 1; i < tabs.TabCount; i++)
                {
                    tabs.SelectPage(i);
                    using var panel = Snapshot(form);
                    panel.Save(Path.Combine(args[1], mode + i + ".png"));
                }
            }
            return 0;
        }
        if (args.Length == 3 && args[0] == "--benchmark" && int.TryParse(args[2], out int seconds) && seconds is > 0 and <= 600)
        {
            using Form form = args[1] == "widget" ? new WidgetForm() : new CenterForm();
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed.TotalSeconds < seconds)
            {
                PilotState.RefreshSync();
                using var image = form is WidgetForm w ? w.Render(true) : Snapshot(form);
                Thread.Sleep(args[1] == "widget" ? 8000 : 1000);
            }
            return 0;
        }
        using var mutex = new Mutex(true, @"Local\RogxPilot.Tray", out var created);
        if (created) Application.Run(new TrayApp(args.SequenceEqual(new[] { "--compare" })));
        return 0;
    }

    private static Bitmap Snapshot(Form form)
    {
        // Render directly into a bitmap, including during non-interactive SSH checks.
        if (!form.Visible && Process.GetCurrentProcess().SessionId == 0)
        {
            form.ShowInTaskbar = false;
            form.StartPosition = FormStartPosition.Manual;
            form.Location = new Point(-20000, -20000);
            form.Opacity = 0;
            form.Show();
        }
        Application.DoEvents();
        form.PerformLayout();
        var bmp = new Bitmap(form.Width, form.Height);
        form.DrawToBitmap(bmp, new Rectangle(Point.Empty, bmp.Size));
        return bmp;
    }
}

internal static class PilotState
{
    private const string PathName = "C:/ProgramData/RogxPowerDaemon/state.json";
    public static JsonObject Data { get; private set; } = new();
    internal static void Demo(int minutes, int battery) => Data = new JsonObject
    {
        ["MinutesLeft"] = minutes, ["PowerSource"] = "BAT", ["BatteryPercent"] = battery,
        ["Energy"] = new JsonObject { ["Watts"] = 9.6 }, ["Options"] = new JsonObject { ["Bias"] = 0 }
    };
    internal static void Restore(JsonObject data) => Data = data;
    public static event Action? Changed;
    private static DateTime _read;
    public static void RefreshSync()
    {
        try
        {
            var modified = File.GetLastWriteTimeUtc(PathName);
            if (DateTime.UtcNow - modified > TimeSpan.FromSeconds(18))
            {
                if (Data.Count > 0) { Data = new(); Changed?.Invoke(); }
                return;
            }
            if (_read == modified) return;
            using var stream = File.Open(PathName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (JsonNode.Parse(stream) is not JsonObject data) return;
            Data = data;
            _read = modified;
            Changed?.Invoke();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
    }

    public static string Get(string path, string fallback = "—")
    {
        JsonNode? n = Data;
        foreach (var p in path.Split('.')) n = n is JsonObject o ? o[p] : null;
        return n?.ToString() is { Length: > 0 } s ? s : fallback;
    }

    public static int GetInt(string path, int fallback = 0) => int.TryParse(Get(path), out var n) ? n : fallback;
    public static bool GetBool(string path, bool fallback = false) => bool.TryParse(Get(path), out var b) ? b : fallback;

    public static async Task<string?> Send(object patch)
    {
        try
        {
            using var p = new NamedPipeClientStream(".", "RogxPilot.v3", PipeDirection.InOut, PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification);
            using var c = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await p.ConnectAsync(c.Token);
            await p.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(patch) + "\n"), c.Token);
            using var input = new StreamReader(p);
            var answer = JsonNode.Parse(await input.ReadLineAsync().WaitAsync(c.Token) ?? "{}");
            if (answer?["Ok"]?.GetValue<bool>() == true) return null;
            return answer?["Error"]?.ToString() ?? "未收到有效回复";
        }
        catch (Exception e) when (e is IOException or JsonException or OperationCanceledException or UnauthorizedAccessException)
        { return "守护服务暂时不可用，请稍后再试。"; }
    }
}

internal static class Style
{
    public static readonly Color Bg = Color.Black, Card = Color.FromArgb(14, 14, 16),
        Fg = Color.FromArgb(244, 244, 247), Dim = Color.FromArgb(164, 166, 173);
    public static Label Label(string s, int size = 10, bool bold = false, Color? color = null) => new()
    {
        Text = s, AutoSize = true, ForeColor = color ?? Fg,
        Font = new Font("Microsoft YaHei UI", size, bold ? FontStyle.Bold : FontStyle.Regular), Margin = new Padding(5, 7, 5, 7)
    };
    public static Button Button(string s, Action click)
    {
        var b = new ActionButton
        {
            Text = s, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(9, 8, 9, 8), Margin = new Padding(3), MinimumSize = new Size(54, 44)
        };
        b.Click += (_, _) => click();
        return b;
    }
    public static FlowLayoutPanel Row() => new() { AutoSize = true, Dock = DockStyle.Top, WrapContents = true, Margin = new Padding(0, 3, 0, 6) };
    public static async void Send(object patch)
    {
        var error = await PilotState.Send(patch);
        if (error != null) MessageBox.Show(error, "ROGX Pilot", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        else
        {
            await Task.Delay(450);
            PilotState.RefreshSync();
        }
    }
}

internal sealed class TrayApp : ApplicationContext
{
    private readonly NotifyIcon _icon;
    private readonly System.Windows.Forms.Timer _timer = new();
    private CenterForm? _quick, _center;
    private WidgetForm? _widget;
    private bool _locked;
    private readonly DisplayEvents _display = new();

    public TrayApp(bool compare)
    {
        var menu = Eclipse.Menu();
        var glyphImages = new List<Bitmap>();
        menu.Disposed += (_, _) => { foreach (var image in glyphImages) image.Dispose(); };
        ToolStripMenuItem Entry(OrbitGlyph glyph, string caption, EventHandler action)
        {
            var image = new Bitmap(20, 20);
            using (var graphics = Graphics.FromImage(image))
                OrbitArt.Draw(graphics, glyph, new RectangleF(2, 2, 16, 16), Style.Dim);
            glyphImages.Add(image);
            return new ToolStripMenuItem(caption, image, action);
        }
        _icon = new NotifyIcon { Text = "ROGX Pilot", Icon = TrayIcon(), Visible = true, ContextMenuStrip = menu };
        menu.Items.Add(Entry(OrbitGlyph.Sliders, "快捷控制", (_, _) => Open(true)));
        menu.Items.Add(Entry(OrbitGlyph.Home, "控制中心", (_, _) => Open(false)));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Entry(OrbitGlyph.Moon, "显示 / 隐藏桌面组件", (_, _) => ToggleWidget()));
        menu.Items.Add(Entry(OrbitGlyph.Eye, "切换鼠标穿透", (_, _) => _widget?.ToggleClickThrough()));
        var layouts = Entry(OrbitGlyph.Grid, "组件布局", (_, _) => { });
        foreach (var name in new[] { "极简", "标准", "详细" })
            layouts.DropDownItems.Add(name, null, (_, _) => { if (_widget == null) ToggleWidget(); _widget?.SetLayout(name); });
        menu.Items.Add(layouts);
        menu.Items.Add(Entry(OrbitGlyph.Moon, "月蚀 · 35%", (_, _) => { if (_widget == null) ToggleWidget(); _widget?.SetTheme(false); }));
        menu.Items.Add(Entry(OrbitGlyph.Waves, "光弦 · 38%", (_, _) => { if (_widget == null) ToggleWidget(); _widget?.SetTheme(true); }));
        var tasks = Entry(OrbitGlyph.Chart, "计量同一应用的重复任务", (_, _) => { });
        tasks.DropDownItems.Add(Entry(OrbitGlyph.Play, "开始 · 离电，开启学习，固定手动档", (_, _) => Style.Send(new { Task = "start" })));
        tasks.DropDownItems.Add(Entry(OrbitGlyph.Check, "完成一次 · 至少 30 秒", (_, _) => Style.Send(new { Task = "complete" })));
        tasks.DropDownItems.Add(Entry(OrbitGlyph.Cancel, "放弃样本", (_, _) => Style.Send(new { Task = "cancel" })));
        var status = tasks.DropDownItems.Add("状态");
        status.Enabled = false;
        tasks.DropDownOpening += (_, _) => { PilotState.RefreshSync(); status.Text = PilotState.Get("Diagnostics.TaskStatus"); };
        menu.Items.Add(tasks);
        menu.Items.Add(Entry(OrbitGlyph.Power, "退出托盘", (_, _) => ExitThread()));
        _icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) Open(true); };
        _timer.Tick += (_, _) =>
        {
            if (!CanDraw(_quick) && !CanDraw(_center) && !CanDraw(_widget)) return;
            PilotState.RefreshSync();
        };
        _display.Changed += UpdateTimer;
        SystemEvents.SessionSwitch += SessionChanged;
        if (compare) Application.Idle += BeginComparison;
    }

    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
    internal static Icon TrayIcon()
    {
        using var bitmap = new Bitmap(32,32);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        graphics.FillEllipse(Brushes.Black,0,0,32,32);
        DrawMark(graphics, bitmap.Width);
        var handle = bitmap.GetHicon();
        try { using var icon = Icon.FromHandle(handle); return (Icon)icon.Clone(); }
        finally { DestroyIcon(handle); }
    }

    internal static void DrawMark(Graphics graphics, int size)
    {
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        graphics.ScaleTransform(size / 32f, size / 32f);
        foreach (int x in new[] { 3, 11 })
            graphics.FillPolygon(Brushes.White, new Point[] { new(x, 23), new(x + 10, 8), new(x + 15, 8), new(x + 5, 23) });
        graphics.FillPolygon(Brushes.White, new Point[] { new(20, 23), new(24, 17), new(28, 23) });
    }

    private async void BeginComparison(object? sender, EventArgs args)
    {
        Application.Idle -= BeginComparison;
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RogxPowerDaemon", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        Directory.CreateDirectory(folder);
        using var proc = Process.GetCurrentProcess();
        var rows = new List<object>();
        try
        {
            foreach (string mode in new[] { "tray", "compact", "expanded", "compact", "tray", "expanded", "tray" })
            {
                PilotState.RefreshSync();
                if (PilotState.Get("PowerSource") != "BAT" || _locked || !_display.Lit || Visible(_center) || Visible(_quick)) break;
                if (mode == "tray") _widget?.Hide();
                else
                {
                    if (_widget == null)
                    {
                        _widget = new WidgetForm(() => Open(false));
                        _widget.ToggleClickThrough();
                    }
                    _widget.SetLayout(mode == "compact" ? "极简" : "标准");
                    _widget.Show();
                    using var shot = _widget.Render(true);
                    shot.Save(Path.Combine(folder, mode + ".png"));
                }
                UpdateTimer();
                await Task.Delay(8000);
                proc.Refresh();
                double cpu = proc.TotalProcessorTime.TotalMilliseconds;
                var start = DateTime.Now;
                int paints = _widget?.Paints ?? 0;
                await Task.Delay(32000);
                proc.Refresh();
                rows.Add(new { mode, start, end = DateTime.Now, cpuMs = proc.TotalProcessorTime.TotalMilliseconds-cpu,
                    renders = (_widget?.Paints ?? 0)-paints, visible = CanDraw(_widget), mb = proc.WorkingSet64/1048576.0 });
                File.WriteAllText(Path.Combine(folder,"comparison.json"),JsonSerializer.Serialize(rows));
            }
        }
        finally { ExitThread(); }
    }

    private void SessionChanged(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionLock) _locked = true;
        if (e.Reason == SessionSwitchReason.SessionUnlock) _locked = false;
        UpdateTimer();
    }

    private void Open(bool quick)
    {
        PilotState.RefreshSync();
        ref var panel = ref (quick ? ref _quick : ref _center);
        if (panel == null || panel.IsDisposed)
        {
            panel = new CenterForm(quick);
            panel.FormClosed += (_, _) => UpdateTimer();
            panel.Resize += (_, _) => UpdateTimer();
            panel.VisibleChanged += (_, _) => UpdateTimer();
            panel.Activated += (_, _) => PilotState.RefreshSync();
        }
        if (panel.WindowState == FormWindowState.Minimized) panel.WindowState = FormWindowState.Normal;
        panel.Show();
        panel.Activate();
        UpdateTimer();
    }

    private void ToggleWidget()
    {
        if (_widget == null || _widget.IsDisposed)
        {
            _widget = new WidgetForm(() => Open(false));
            _widget.FormClosed += (_, _) => UpdateTimer();
        }
        if (_widget.Visible) _widget.Hide();
        else { PilotState.RefreshSync(); _widget.Show(); }
        UpdateTimer();
    }

    private void UpdateTimer()
    {
        _timer.Stop();
        if (_locked || !_display.Lit) return;
        if (Visible(_quick) || Visible(_center)) _timer.Interval = 1000;
        else if (Visible(_widget)) _timer.Interval = 8000;
        else return;
        _timer.Start();
    }

    private static bool Visible(Form? form) => form is { Visible:true, IsDisposed:false } && form.WindowState != FormWindowState.Minimized;
    private static bool CanDraw(Form? f)
    {
        if (!Visible(f)) return false;
        var h = GetForegroundWindow();
        if (h == IntPtr.Zero || h == f!.Handle || !GetWindowRect(h, out var r)) return true;
        var name = new StringBuilder(64);
        GetClassName(h, name, name.Capacity);
        if (name.ToString() is "Progman" or "WorkerW") return true;
        return !Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom).Contains(f.Bounds);
    }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out Rect r);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern int GetClassName(IntPtr h,StringBuilder name,int max);
    protected override void ExitThreadCore()
    {
        SystemEvents.SessionSwitch -= SessionChanged;
        _quick?.Close();
        _center?.Close();
        _widget?.Close();
        _timer.Dispose();
        _display.Dispose();
        _icon.Visible = false;
        _icon.Dispose();
        base.ExitThreadCore();
    }
}

internal sealed class DisplayEvents : NativeWindow, IDisposable
{
    private readonly IntPtr _token;
    public bool Lit { get; private set; } = true;
    public event Action? Changed;
    public DisplayEvents()
    {
        CreateHandle(new CreateParams { Caption = "ROGX Pilot Power Events" });
        var display = new Guid("2b84c20e-ad23-4ddf-93db-05ffbd7efca5");
        _token = RegisterPowerSettingNotification(Handle, ref display, 0);
    }
    protected override void WndProc(ref Message message)
    {
        if (message.Msg == 0x218 && message.WParam == (IntPtr)0x8013 && message.LParam != IntPtr.Zero)
        {
            Lit = Marshal.ReadInt32(message.LParam, 20) != 0;
            Changed?.Invoke();
        }
        base.WndProc(ref message);
    }
    public void Dispose()
    {
        if (_token != IntPtr.Zero) UnregisterPowerSettingNotification(_token);
        DestroyHandle();
    }
    [DllImport("user32.dll")] private static extern IntPtr RegisterPowerSettingNotification(IntPtr h, ref Guid setting, uint flags);
    [DllImport("user32.dll")] private static extern bool UnregisterPowerSettingNotification(IntPtr token);
}
