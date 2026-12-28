using System.Diagnostics;
using System.IO;
using System.Windows.Automation;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Text.Json;

namespace RogxPowerDaemon;
// Exercise only our own transparent, non-activating windows and generated snapshots.
// All UIA queries start from a handle owned by this process.
internal static class Inspect
{
    private static readonly BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly List<string> failures = new();
    private static readonly List<string> checks = new();
    private static readonly List<string> reports = new();
    private static string path = "";
    private static void Check(bool ok, string name)
    {
        if (ok) checks.Add(name);
        else if (!failures.Contains(name)) failures.Add(name);
    }
    private static T Field<T>(object c, string n) => (T)c.GetType().GetField(n, Private)!.GetValue(c)!;
    private static object? Call(object c, string method, params object[] args) => c.GetType().GetMethod(method, Private)!.Invoke(c, args);
    private static void Key(Control c, Keys k) => Call(c, "ProcessCmdKey", new Message(), k);
    private static IEnumerable<Control> Walk(Control c)
    {
        yield return c;
        foreach (Control child in c.Controls)
            foreach (Control nested in Walk(child)) yield return nested;
    }
    private static IEnumerable<Control> Visible(Control f) => Walk(f).Where(x => x.Visible);
    private static void Pump(Form f) { Application.DoEvents(); f.PerformLayout(); Application.DoEvents(); }
    private static void Snap(Form f, string name)
    {
        using var bmp = (Bitmap)typeof(Program).GetMethod("Snapshot", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, new object[] { f })!;
        bmp.Save(Path.Combine(path, name + ".png"), System.Drawing.Imaging.ImageFormat.Png);
    }
    private static void Capture(WidgetForm widget, string name)
    {
        using var bmp = widget.Render(true);
        bmp.Save(Path.Combine(path, name + ".png"), System.Drawing.Imaging.ImageFormat.Png);
    }
    private static void InspectLayout(CenterForm form, string name)
    {
        Pump(form);
        int Min(int d) => UiScale.Units(form, d) - 1;
        var durations = Visible(form).Where(c => c.AccessibleName?.StartsWith("释放 ") == true || c.AccessibleName == "取消释放").ToArray();
        if (durations.Length > 0) Check(durations.Length == 5 && durations.All(c => c.Top == durations[0].Top), name + " boost in one row " + string.Join(',', durations.Select(c => c.Top)));
        foreach (var c in Visible(form))
        {
            if (c is FlowLayoutPanel page && page.AutoScroll)
            {
                Check(!page.HorizontalScroll.Visible, name + " scroll-x width=" + page.Width + " virtual=" + page.DisplayRectangle.Width);
                if (page.HorizontalScroll.Visible) File.WriteAllLines(Path.Combine(path, name + "-layout.txt"), Walk(page).Select(c => $"{c.GetType().Name} {c.Bounds} client {c.ClientSize} min {c.MinimumSize} max {c.MaximumSize} visible {c.Visible} margin {c.Margin} {(c is FlowLayoutPanel flow ? flow.FlowDirection.ToString() : c.AccessibleName)}"));
            }
            if (c.Parent is not { } parent) continue;
            if (c is OrbitButton or ActionButton or QuietSwitch or NumberField)
            {
                var id = c.AccessibleName ?? c.Text;
                Check(c.Width >= Min(44) && c.Height >= Min(44), name + " target=" + id + " " + c.Size);
                Check(parent is ScrollableControl { AutoScroll: true } || c.Right <= parent.ClientSize.Width + 1 && c.Bottom <= parent.ClientSize.Height + 1, name + " outside=" + id + " " + c.Bounds + " in " + parent.ClientSize);
            }
            if (c is DataGridView grid)
            {
                Check(grid.Rows.Count == 16, name + " 16 rows");
                Check(grid.Rows.Cast<DataGridViewRow>().Sum(r => r.Height) + grid.ColumnHeadersHeight <= grid.Height + 1, name + " clipped grid " + grid.Size);
                Check(parent.Bottom <= parent.Parent!.Height, name + " clipped parent " + parent.Bounds);
                Check(!grid.Rows.Cast<DataGridViewRow>().Any(row => row.Cells.Cast<DataGridViewCell>().Any(cell => (cell.Value?.ToString()?.Length ?? 0) > 18)), name + " precision");
            }
            if (c is Label { AutoSize: true } l && parent is FlowLayoutPanel)
                Check(l.Right <= parent.ClientSize.Width + 1, name + " label=" + l.Text + " " + l.Bounds + " in " + parent.ClientSize);
            if (c is Label { AccessibleRole: AccessibleRole.StaticText, AutoSize: true } reading && reading.AccessibleName != null)
            {
                var caption = TextRenderer.MeasureText(reading.AccessibleName, reading.Font, Size.Empty,
                    TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
                Check(reading.Padding.Left >= caption.Width || reading.Padding.Top >= caption.Height,
                    name + " overlap " + reading.AccessibleName);
                Check(reading.AccessibleDescription == reading.Text && reading.Text.Length > 0,
                    name + " value " + reading.AccessibleName);
                Check(reading.ClientSize.Height >= reading.Font.Height + reading.Padding.Vertical - 1,
                    name + " label height " + reading.AccessibleName);
            }
            if (c is OrbitDiscView disc)
                Check(disc.Width >= Min(120) && Math.Abs(disc.Width - disc.Height) < 2, name + " orbit=" + disc.Size);
        }
    }
    private static void Display(Form f)
    {
        f.Opacity = 0;
        f.StartPosition = FormStartPosition.Manual;
        f.ShowInTaskbar = false;
        f.Location = new Point(-20000, -20000);
        f.Show();
        Pump(f);
    }
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
    static void AutomationChecks(CenterForm form, string page)
    {
        var items = Visible(form).Where(c => c is OrbitButton or OrbitDiscView or QuietSwitch || c.AccessibleRole == AccessibleRole.ComboBox)
            .Select(c => (Handle: c.Handle, Name: c.AccessibleName, Enabled: c.Enabled, Role: c.AccessibleRole.ToString())).ToArray();
        var inspect = Task.Run(() =>
        {
            var cache = new CacheRequest { TreeScope = TreeScope.Element };
            cache.Add(AutomationElement.ProcessIdProperty);
            cache.Add(AutomationElement.NameProperty);
            cache.Add(AutomationElement.ControlTypeProperty);
            cache.Add(AutomationElement.IsEnabledProperty);
            using var active = cache.Activate();
            return items.Select(c =>
            {
                var a = AutomationElement.FromHandle(c.Handle).Cached;
                var host = a.ProcessId == Environment.ProcessId;
                return (intended: c.Name, real: a.Name, expected: c.Role, role: a.ControlType.ProgrammaticName, enabled: a.IsEnabled == c.Enabled, host);
            }).ToArray();
        });
        var wait = Stopwatch.StartNew();
        // UIA on the target can take ~0.75s per element with an inactive display.
        var maxWaitMs = Math.Max(12000, items.Length * 1500);
        while (!inspect.IsCompleted && wait.ElapsedMilliseconds < maxWaitMs) { Application.DoEvents(); Thread.Sleep(1); }
        File.AppendAllText(Path.Combine(path, "uia-time.csv"), $"{page},{items.Length},{wait.ElapsedMilliseconds},{inspect.IsCompleted}\n");
        Check(inspect.IsCompleted, "UIA timeout " + page);
        if (!inspect.IsCompleted) return;
        foreach (var x in inspect.GetAwaiter().GetResult())
        {
            File.AppendAllText(Path.Combine(path, "uia.tsv"), $"{page}\t{x.intended}\t{x.real}\t{x.expected}\t{x.role}\t{x.enabled}\n");
            var expected = x.expected switch { "PageTab" => "TabItem", "PushButton" => "Button", "CheckButton" => "CheckBox", _ => x.expected };
            Check(x.role == "ControlType." + expected && x.host && x.enabled && x.intended == x.real && !string.IsNullOrWhiteSpace(x.real), $"UIA {page} {x.intended} {x.real} enabled={x.enabled}");
        }
    }
    private static void TestWindow(bool quick)
    {
        using var form = new CenterForm(quick);
        form.SimulateScale(UiScale.PreviewFactor);
        Display(form);
        var start = form.ClientSize;
        int captionResult = DwmGetWindowAttribute(form.Handle, 35, out var color, sizeof(int));
        int darkResult = DwmGetWindowAttribute(form.Handle, 20, out var dark, sizeof(int));
        File.AppendAllLines(Path.Combine(path, "window.csv"), new[] {
            $"{(quick ? "quick" : "center")},{Process.GetCurrentProcess().SessionId},{form.DeviceDpi},{UiScale.PreviewFactor:F3},{form.Width},{form.Height},{start.Width},{start.Height},{darkResult},{dark},{captionResult},{color},{Environment.Version}"
        });
        Check(form.ShowInTaskbar == false && form.Opacity == 0, "isolated preview");
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) && !SystemInformation.HighContrast)
            Check(darkResult == 0 && dark == 1 && (captionResult == unchecked((int)0x80070057) || captionResult == 0 && color == 0), $"native caption dark {darkResult} {dark} {captionResult} {color}");
        int intendedWidth = UiScale.Units(form, quick ? 392 : 1072), intendedHeight = UiScale.Units(form, quick ? 418 : 686);
        // Windows caps a synthetic large window at the physical track size of the lab display.
        Size limit = SystemInformation.MaxWindowTrackSize - (form.Size - start);
        Check(Math.Abs(start.Width - Math.Min(intendedWidth, limit.Width)) <= 2 && Math.Abs(start.Height - Math.Min(intendedHeight, limit.Height)) <= 2,
            $"client size {quick} {start}, requested {intendedWidth}x{intendedHeight}, system limit {limit}");
        int U(int d) => UiScale.Units(form, d);
        foreach (var kind in new[] { "default", "narrow", "mid", "wide", "default2" })
        {
            if (kind == "mid" && quick) continue;
            form.ClientSize = kind switch { "narrow" => new Size(U(quick ? 320 : 362), U(420)), "mid" => new Size(U(710), U(700)), "wide" => new Size(U(quick ? 608 : 1224), U(690)), _ => start };
            for (int i = 0; i < form.TabCount; i++)
            {
                form.SelectPage(i);
                string name = (quick ? "quick" : "center") + i + "-" + kind;
                InspectLayout(form, name);
                if (kind == "default" && (UiScale.Units(form, 100) == 175 || UiScale.PreviewFactor == 1)) AutomationChecks(form, name);
                if (kind is "narrow" or "default" || kind == "mid" && i == 0) Snap(form, name);
                if (!quick && i == 4 && kind is "default" or "narrow")
                {
                    var ask = Field<Button>(form, "_exportAsk");
                    var confirm = Field<FlowLayoutPanel>(form, "_exportConfirm");
                    ask.PerformClick();
                    Pump(form);
                    Check(confirm.Visible, "open export");
                    InspectLayout(form, "export-" + kind);
                    Check(confirm.Controls[0].Width + confirm.Controls[0].Margin.Horizontal <= confirm.ClientSize.Width, "export scope fits " + kind);
                    Snap(form, "export-" + kind);
                    Key(form, Keys.Escape);
                    Check(!confirm.Visible && !form.IsDisposed, "export Esc");
                    ask.PerformClick();
                    ((Button)confirm.Controls[2]).PerformClick();
                    Check(!confirm.Visible && PilotState.Notice.Contains("预览"), "preview export");
                    PilotState.Notify("");
                    Visible(form).OfType<FlowLayoutPanel>().First(p => p.AutoScroll).AutoScrollPosition = Point.Empty;
                }
                if (!quick && i == 4 && kind == "default")
                {
                    var grid = Visible(form).OfType<DataGridView>().Single();
                    var page = Visible(form).OfType<FlowLayoutPanel>().First(p => p.AutoScroll);
                    page.AutoScrollPosition = new Point(0, U(368));
                    grid.CurrentCell = grid[2, 6];
                    Pump(form);
                    var scroll = page.AutoScrollPosition;
                    PilotState.Notify("");
                    Pump(form);
                    Check(grid.CurrentRow?.Index == 6 && page.AutoScrollPosition == scroll, "retain grid selection & scroll");
                    Snap(form, "grid-scroll");
                    var ask = Field<Button>(form, "_rollbackAsk");
                    var check = Field<Control>(form, "_rollbackConfirm");
                    ask.PerformClick();
                    Check(check.Visible, "inline confirm");
                    page.AutoScrollPosition = new Point(0, page.VerticalScroll.Maximum);
                    Snap(form, "confirm");
                    Key(form, Keys.Escape);
                    Check(!check.Visible && !form.IsDisposed, "Escape cancels");
                    ask.PerformClick();
                    form.SelectPage(2);
                    form.SelectPage(4);
                    Check(!check.Visible, "switch cancels");
                    page.AutoScrollPosition = Point.Empty;
                }
                if (kind == "narrow" && i == (quick ? 1 : 0))
                {
                    Field<Button>(form, "_detailsButton").PerformClick();
                    string slug = quick ? "quick-details-narrow" : "details-narrow";
                    InspectLayout(form, slug);
                    Snap(form, slug);
                    Visible(form).OfType<Button>().Single(b => b.AccessibleName == "返回概览").PerformClick();
                    Check(Field<Button>(form, "_detailsButton").Visible, "detail back arrow");
                }
                if (i == 0 && kind == "default")
                {
                    var disc = Visible(form).OfType<OrbitDiscView>().Single();
                    Call(disc, "OnMouseEnter", EventArgs.Empty);
                    Snap(form, quick ? "quick-hover" : "orbit-hover");
                    Check(disc.ShowReadings, "orbit hover reveals values");
                    Call(disc, "OnMouseLeave", EventArgs.Empty);
                    Check(!disc.ShowReadings, "mouse leaves orbit");
                    var modes = Visible(form).OfType<OrbitButton>().Where(b => (b.AccessibleName ?? "").EndsWith("偏好")).ToArray();
                    Check(modes.Length == 3, "three modes");
                    var before = disc.AccessibleDescription;
                    form.Hide();
                    PilotState.Data["BatteryPercent"] = 53;
                    PilotState.Data["Options"]!["Bias"] = 2;
                    PilotState.Notify("");
                    Check(disc.AccessibleDescription == before && !modes[2].Selected, "hidden panel ignores samples");
                    Display(form);
                    Check(disc.AccessibleDescription == Readings.Readout && modes[2].Selected, "resume reads newest state");
                    var boost = Field<List<(int Minutes, Button Button)>>(form, "_boostButtons").ToDictionary(x => x.Minutes, x => x.Button);
                    form.SelectPage(quick ? 2 : 1);
                    Check(boost[5].Enabled, "visible boost enabled");
                    form.SelectPage(0);
                    PilotState.Data["Options"]!["BoostUntilUtc"] = DateTime.UtcNow.AddMinutes(5).ToString("O");
                    PilotState.Notify("");
                    Check(boost[5].Enabled, "inactive page ignores samples");
                    form.SelectPage(quick ? 2 : 1);
                    Check(!boost[5].Enabled && boost[0].Enabled, "selected page reads latest boost");
                    form.SelectPage(0);
                    PilotState.InitializePreview();
                    modes[0].PerformClick();
                    Check(modes[0].Selected && Readings.Preference == 0, "preview bias");
                    modes[1].PerformClick();
                    PilotState.Notify("");
                    if (quick)
                    {
                        foreach (var (label, p) in new[] { ("限时释放", 2), ("运行设置", 3), ("设备概览", 1) })
                        {
                            var open = Visible(form).OfType<OrbitButton>().Single(b => b.AccessibleName == label);
                            open.PerformClick();
                            Check(form.CurrentPage == p, label + " page");
                            if (p == 1)
                            {
                                Field<Button>(form, "_detailsButton").PerformClick();
                                Pump(form);
                                Check(!Field<Button>(form, "_detailsButton").Visible, "quick details replace dashboard");
                                InspectLayout(form, "quick-details");
                                Snap(form, "quick-details");
                                Key(form, Keys.Escape);
                                Check(form.CurrentPage == p && Field<Button>(form, "_detailsButton").Visible, "quick Esc returns to dashboard");
                            }
                            Key(form, Keys.Escape);
                            Check(form.CurrentPage == 0, label + " Escape");
                        }
                    }
                    else
                    {
                        var graph = Visible(form).OfType<HistoryGraph>().Single();
                        Call(graph, "OnKeyDown", new KeyEventArgs(Keys.Left));
                        Call(graph, "OnKeyDown", new KeyEventArgs(Keys.Left));
                        Check(graph.AccessibleDescription!.Contains("W"), "trend cursor");
                        var detail = Field<Button>(form, "_detailsButton");
                        detail.PerformClick();
                        Pump(form);
                        Check(Field<Control>(form, "_sourceDetails").Visible, "data details");
                        Check(!graph.Visible, "sources have their own viewport");
                        var powerLabel = Visible(form).Single(c => c.AccessibleName == "整机放电" && c is Label);
                        Check(form.ClientRectangle.Contains(form.PointToClient(powerLabel.PointToScreen(Point.Empty))), "power is in first viewport");
                        InspectLayout(form, "details");
                        Snap(form, "details");
                        Key(form, Keys.Escape);
                        Check(!Field<Control>(form, "_sourceDetails").Visible, "return details");
                    }
                }
            }
        }
        form.SelectPage(0);
        Key(form, Keys.Control | Keys.Tab);
        Check(form.CurrentPage == 1, "Ctrl Tab");
        Key(form, Keys.Control | Keys.Shift | Keys.Tab);
        Check(form.CurrentPage == 0, "Ctrl Shift Tab");
        if (!quick)
        {
            TestActions(form);
            form.SelectPage(2);
            var scenes = Field<Dictionary<string, OrbitButton>>(form, "_sceneButtons");
            foreach (var pair in scenes)
            {
                pair.Value.PerformClick();
                Check(pair.Value.Selected && scenes.Values.Count(b => b.Selected) == 1, pair.Key + " selection");
                string Preview(string name) => Visible(form).OfType<Label>().Single(label => label.AccessibleName == name).Text;
                if (pair.Key.EndsWith("_BAT_Open")) Check(Preview("调节范围").Contains("动态"), pair.Key + " dynamic");
                else Check(Preview("功率目标").Contains("W") && Preview("调节范围").Contains("固定"), pair.Key + " fixed");
                if (pair.Key == "Home_AC_Open") Snap(form, "scene-ac");
            }
            form.SelectPage(0);
            PilotState.Data["PowerSource"] = "AC";
            PilotState.Data["ActiveScenario"] = "Home_AC_Open";
            PilotState.Data["Energy"]!["ChargeWatts"] = 18.1;
            Check(Readings.ExternalFlow.Contains("待确认"), "conflicting charge");
            PilotState.Data["Energy"]!["Watts"] = null;
            PilotState.Data["Decision"] = "交流供电 · 充电上限生效";
            PilotState.Data["LoadTier"] = "Fixed";
            PilotState.Data["LastAction"] = "Applied Home_AC_Open Fixed";
            Check(Readings.ExternalFlow.Contains("18.1 W") && Readings.Watts == null, "charge only");
            PilotState.Data.Remove("History");
            PilotState.Notify("");
            Snap(form, "ac");
            PilotState.Data["PowerSource"] = "PD";
            PilotState.Data["Energy"]!["Watts"] = 1.2;
            PilotState.Data["Energy"]!["ChargeWatts"] = 0;
            PilotState.Data["Decision"] = "USB-C 供电";
            Check(Readings.ExternalFlow.Contains("辅助供电 1.2 W"), "PD supplement");
            PilotState.Notify("");
            Snap(form, "pd");
        }
        PilotState.InitializePreview();
        PilotState.Data["MinutesLeft"] = 147;
        PilotState.Data["Energy"]!["Watts"] = 20.1;
        PilotState.Data["ComputeBusyPercent"] = 40.54;
        PilotState.Data["Sensors"]!["PackageWatts"] = 12.4;
        PilotState.Data["Sensors"]!["CoreWatts"] = 1.1;
        PilotState.Data["History"]!.AsArray()[12]!["Watts"] = null;
        PilotState.Data["History"]!.AsArray()[27]!["Watts"] = 20.1;
        PilotState.Notify("");
        Snap(form, quick ? "quick-event" : "compute");
        PilotState.Notify("参数无效或无法保存配置", true);
        Snap(form, quick ? "quick-error" : "center-error");
        PilotState.Notify("");
        CallStatic("SetUnavailable", SnapshotAgeState.Stale, null!);
        Snap(form, quick ? "quick-stale" : "center-stale");
        Check(!Readings.Connected && Readings.Preference == -1, "disconnected");
        PilotState.InitializePreview();
        Check(Readings.Connected, "recovered");
        form.SelectPage(1);
        Call(form, "OnDeactivate", EventArgs.Empty);
        Check(form.Visible, "retain settings during deactivation");
        form.SelectPage(0);
        var orbit = Visible(form).OfType<OrbitDiscView>().Single();
        Call(orbit, "OnMouseEnter", EventArgs.Empty);
        Call(orbit, "OnClick", EventArgs.Empty);
        Call(form, "OnDeactivate", EventArgs.Empty);
        Check(form.Visible != quick, "collapse only quick orbit");
        if (quick)
        {
            Display(form);
            Check(!orbit.ShowReadings, "reopening clears hover and pin without mouse leave");
            var mode = Visible(form).OfType<OrbitButton>().First(b => b.AccessibleName == "性能偏好");
            Call(mode, "OnMouseEnter", EventArgs.Empty);
            Call(form, "OnDeactivate", EventArgs.Empty);
            Display(form);
            Check(!Field<bool>(mode, "_hover") && Field<string>(orbit.Parent!, "_hintText") == "", "reopening clears hover hint");
        }
    }
    static void CallStatic(string name, params object[] parameters) => typeof(PilotState).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, parameters);
    static void Widget()
    {
        using var w = new WidgetForm();
        _ = w.Handle;
        float factor = w.DeviceDpi / 96f * UiScale.PreviewFactor;
        var root = w.AccessibilityObject;
        foreach (var name in WidgetForm.Layouts)
            foreach (var zoom in new[] { 65, 80, 100, 115, 125, 150 })
            {
                w.SetZoom(zoom);
                w.SetLayout(name);
                root.GetChild(3)!.DoDefaultAction();
                Check(root.GetChildCount() == 10, "expanded");
                string key = name + "-" + zoom;
                for (int i = 0; i < 10; i++)
                {
                    var item = root.GetChild(i)!;
                    var r = item.Bounds;
                    Check(item.Name?.Length > 0 && item.Role == AccessibleRole.PushButton, key + " ax=" + i);
                    Check(r.Width >= 44 * factor - 1 && r.Height >= 44 * factor - 1, key + " touch=" + i + " " + r);
                    Check(Rectangle.Inflate(w.Bounds, 1, 1).Contains(r), key + " target inside " + i);
                    for (int j = 0; j < i; j++) Check(!r.IntersectsWith(root.GetChild(j)!.Bounds), key + " overlap " + i + " " + j);
                }
                if (zoom is 65 or 100 or 150) Capture(w, key);
                Key(w, Keys.Escape);
                Check(root.GetChildCount() == 5, "collapse");
            }
        w.SetZoom(100);
        w.SetLayout("标准");
        root.GetChild(3)!.DoDefaultAction();
        root.GetChild(6)!.DoDefaultAction();
        var until = Readings.BoostEnd;
        Check(until != null, "boost on");
        root.GetChild(8)!.DoDefaultAction();
        Check(Readings.BoostEnd == until, "avoid extension");
        root.GetChild(9)!.DoDefaultAction();
        Check(Readings.BoostEnd == null, "boost off");
        Key(w, Keys.Escape);
        PilotState.Notify("");
        root.GetChild(1)!.DoDefaultAction();
        Key(w, Keys.Right);
        Check(root.GetFocused()?.Name == "性能偏好" && Readings.Preference == 1, "focus independent");
        PilotState.Notify("");
        Capture(w, "keyboard");
        Key(w, Keys.Enter);
        Check(Readings.Preference == 2, "Enter chooses");
        w.ToggleClickThrough();
        root.GetChild(0)!.DoDefaultAction();
        Check(Readings.Preference == 2, "through cannot click");
        w.ToggleClickThrough();
        root.GetChild(1)!.DoDefaultAction();
        PilotState.Notify("");
        Check(Readings.Preference == 1, "through restored");
        PilotState.Data.Remove("BatteryPercent");
        PilotState.Data.Remove("Energy");
        Capture(w, "missing");
        PilotState.Data["BatteryPercent"] = 0;
        Capture(w, "zero");
        PilotState.Data["BatteryPercent"] = 100;
        Capture(w, "full");
        PilotState.InitializePreview();
    }
    static void MenuTests()
    {
        static void CaptureMenu(ToolStripDropDown menu, string name)
        {
            using var font = new Font(SystemFonts.MenuFont!.FontFamily, SystemFonts.MenuFont.Size * UiScale.PreviewFactor);
            menu.Font = font;
            _ = menu.Handle;
            Eclipse.LayoutMenu(menu);
            menu.PerformLayout();
            menu.Size = menu.GetPreferredSize(Size.Empty);
            File.AppendAllLines(Path.Combine(path, "menu-geometry.txt"), menu.Items.OfType<ToolStripMenuItem>().Select(x => $"{name}, {menu.Size}, {x.Bounds}, {x.Padding}, {x.Font.Height}, {x.Text}"));
            foreach (var entry in menu.Items.OfType<ToolStripMenuItem>())
            {
                Check(entry.Height >= UiScale.Units(menu, 44) - 1, "menu hit " + name + " " + entry.Text + " " + entry.Height);
                Check(entry.Bounds.Right <= menu.Width, "menu width " + entry.Text);
            }
            using var bmp = new Bitmap(menu.Width, menu.Height);
            menu.DrawToBitmap(bmp, new Rectangle(Point.Empty, menu.Size));
            bmp.Save(Path.Combine(path, name + ".png"), System.Drawing.Imaging.ImageFormat.Png);
        }
        using (var app = new TrayApp(false))
        {
            var tray = Field<NotifyIcon>(app, "_icon");
            Check(!tray.Visible, "isolated tray");
            var menu = tray.ContextMenuStrip!;
            Call(menu, "OnOpening", new System.ComponentModel.CancelEventArgs());
            Check(!menu.Items[4].Enabled, "through gated while hidden");
            Check(menu.Items.Count == 11, "tray entry count " + menu.Items.Count);
            CaptureMenu(menu, "tray");
            CaptureMenu(((ToolStripMenuItem)menu.Items[5]).DropDown, "tray-layout");
            var tasks = (ToolStripMenuItem)menu.Items[9];
            Call(tasks.DropDown, "OnOpening", new System.ComponentModel.CancelEventArgs());
            Check(!tasks.DropDownItems[0].Enabled && !tasks.DropDownItems[1].Enabled && !tasks.DropDownItems[2].Enabled, "tray unavailable task actions");
            CaptureMenu(tasks.DropDown, "tray-tasks");
            app.ExitThread();
        }
        using var widget = new WidgetForm();
        var widgetMenu = widget.ContextMenuStrip!;
        Call(widgetMenu, "OnOpening", new System.ComponentModel.CancelEventArgs());
        Check(widgetMenu.Items.OfType<ToolStripMenuItem>().Count(x => x.Checked) == 2, "layout theme checked");
        CaptureMenu(widgetMenu, "widget-menu");
        using var controls = new CenterForm(false);
        var choice = Field<Control>(controls, "_tier");
        using var picker = (ContextMenuStrip)Call(choice, "CreateMenu")!;
        CaptureMenu(picker, "picker");
        Check(picker.Items.OfType<ToolStripMenuItem>().Count(x => x.Checked) == 1, "one tier selected");
        picker.Items[4].PerformClick();
        Check(choice.Text == "图形", "dropdown action");
    }
    static void TestActions(CenterForm form)
    {
        OrbitButton Symbol(string title) => Visible(form).OfType<OrbitButton>().Single(x => x.AccessibleName == title);
        void Click(string name) { var b = Symbol(name); Check(b.Enabled, "enabled " + name); b.PerformClick(); Pump(form); }
        void TestFrames(string title, bool observe, bool feedback)
        {
            Click(title);
            Check(Symbol(title).Selected && PilotState.GetBool("Options.ObserveFrames") == observe &&
                PilotState.GetBool("Options.AdaptiveFrames") == feedback, "frame state " + title);
        }
        bool Measuring() => PilotState.GetBool("Diagnostics.Learning.Measuring");
        int Samples() => PilotState.GetInt("Diagnostics.Learning.Completions");
        FlowLayoutPanel Confirm() => Field<FlowLayoutPanel>(form, "_clearConfirm");
        form.SelectPage(1);
        var minutes = Field<NumberField>(form, "_minutes");
        var fps = Field<NumberField>(form, "_fps");
        minutes.Value = 165;
        PilotState.Data["Options"]!["TargetFps"] = 75;
        PilotState.Notify("");
        Check(fps.Value == 75 && minutes.Value == 165, "sync another window without replacing unrelated draft");
        PilotState.Data["Options"]!["TargetMinutes"] = 270;
        PilotState.Notify("");
        Check(minutes.Value == 270, "external field change supersedes stale draft");
        TestFrames("仅观察，不调档", true, false);
        TestFrames("按显示帧时间调档", false, true);
        TestFrames("关闭游戏帧采集", false, false);
        PilotState.Data["Version"] = "3.0";
        PilotState.Data.Remove("Protocol");
        PilotState.Data["Options"]!.AsObject().Remove("ObserveFrames");
        PilotState.Notify("");
        Check(!Symbol("仅观察，不调档").Enabled, "legacy cannot observe");
        TestFrames("按显示帧时间调档", false, true);
        TestFrames("关闭游戏帧采集", false, false);
        PilotState.InitializePreview();
        Click("应用所选手动档位");
        form.SelectPage(3);
        var learn = Visible(form).OfType<QuietSwitch>().Single(x => x.AccessibleName == "启用学习");
        Check(!learn.Checked && !Symbol("开始计量").Enabled, "learning opt in");
        Call(learn, "OnClick", EventArgs.Empty);
        Check(learn.Checked && Symbol("开始计量").Enabled, "learning enabled");
        Click("仅观察建议");
        Check(PilotState.Get("Options.LearnMode") == "observe", "observe suggestions");
        Click("冻结已有样本");
        Check(!Symbol("开始计量").Enabled && Readings.TaskHint.Contains("冻结"), "frozen protects samples");
        Click("学习并用于调度");
        var group = Visible(form).Single(x => x.AccessibleName == "同一工作量");
        var index = group.GetType().GetProperty("SelectedIndex")!;
        foreach (int g in new[] { 1, 2, 0 })
        {
            index.SetValue(group, g);
            Check(Symbol("切换工作量分组").Enabled && !Symbol("开始计量").Enabled, "edited group " + g);
            Click("切换工作量分组");
            Check(!Symbol("切换工作量分组").Enabled && PilotState.GetInt("Options.TaskSeries") == g + 1, "saved group " + g);
        }
        Click("开始计量");
        Check(Measuring() && !group.Enabled && !Symbol("开始计量").Enabled, "measuring lock");
        Click("放弃这次样本");
        Check(!Measuring() && Samples() == 4 && group.Enabled, "cancel task");
        Click("开始计量");
        Click("完成一次任务");
        Check(!Measuring() && Samples() == 5, "complete once");
        Click("开始计量");
        Click("暂停或恢复此应用的学习");
        Check(Readings.AppPaused && !Measuring() && Samples() == 5 && !Symbol("开始计量").Enabled, "paused app");
        Click("暂停或恢复此应用的学习");
        Check(!Readings.AppPaused && Symbol("开始计量").Enabled, "resumed app");
        string app = PilotState.Get("AppId");
        string erase = "删除此应用的学习记录";
        Click(erase);
        var confirm = Confirm();
        Check(confirm.Visible, "delete confirmation");
        InspectLayout(form, "erase");
        Snap(form, "erase");
        Key(form, Keys.Escape);
        Check(!confirm.Visible && Samples() == 5, "cancel delete");
        Click(erase);
        PilotState.Data["AppId"] = new string('b', 32);
        PilotState.Notify("");
        Check(!confirm.Visible && Samples() == 5, "changed app cancels delete");
        PilotState.Data["AppId"] = app;
        PilotState.Notify("");
        Click(erase);
        ((Button)Confirm().Controls[2]).PerformClick();
        Check(!confirm.Visible && Samples() == 0, "confirmed delete");
        form.SelectPage(4);
        Click("清除放电历史");
        var history = Confirm();
        InspectLayout(form, "clear-history");
        Key(form, Keys.Escape);
        Check(!history.Visible && PilotState.Data["History"]!.AsArray().Count == 28, "cancel history");
        Click("清除放电历史");
        ((Button)Confirm().Controls[2]).PerformClick();
        Check(!history.Visible && PilotState.Data["History"]!.AsArray().Count == 0 && !Symbol("清除放电历史").Enabled, "cleared history");
        PilotState.Demo(80, 70);
        Check(PilotState.Send(new { Bias = 2 }).GetAwaiter().GetResult() != null, "incomplete preview");
        PilotState.InitializePreview();
        PilotState.Notify("");
    }
    static void ProtocolTests()
    {
        Guid instance = Guid.NewGuid(), request = Guid.NewGuid();
        var data = PilotState.Data;
        var meter = data["Energy"]!;
        meter["Quality"] = "invalid";
        meter["Reason"] = "waiting_for_rate";
        Check(Readings.Watts == null && Readings.Power.Contains("等待电池"), "invalid meter reason");
        meter["Quality"] = "valid";
        var source = data["Sensors"]!;
        Check(Readings.Domain("Gpu").Contains("映射冲突") && Readings.Domain("Soc").Contains("尚未确认"), "ambiguous domains");
        source["GpuWatts"] = 0;
        Check(!Readings.Domain("Gpu").Contains(" W"), "unverified zero cannot become power");
        source["GpuQuality"] = "valid";
        source["GpuSource"] = "Fixture";
        Check(Readings.Domain("Gpu").Contains("0.00 W") && Readings.Domain("Gpu").EndsWith("Fixture"), "known zero with source");
        source["GpuQuality"] = "denied";
        Check(Readings.Domain("Gpu").Contains("权限"), "sensor access denied");
        var state = JsonSerializer.SerializeToNode(new
        {
            InstanceId = instance,
            ConfigRevision = 8,
            OwnerMode = "DaemonOwned",
            PowerSource = "BAT",
            LidOpen = true,
            BatteryPercent = 78,
            Options = new { Enabled = true, Mode = "auto" },
            Diagnostics = new { ThermalHold = false },
            LastCommand = new { InstanceId = instance, RequestId = request, ConfigRevision = 8, Ok = true, Status = "accepted", Fields = new[] { "Bias" } }
        })!.AsObject();
        SettingResult? Receive() => PilotClient.CheckReceipt(state, instance, request, 8);
        Check(Receive()?.Notice == "服务已确认设置", "matched response");
        state["PowerSource"] = "UNKNOWN";
        Check(Receive()?.Notice?.Contains("供电") == true, "unknown supply");
        state["PowerSource"] = "BAT";
        state["LidKnown"] = false;
        Check(Receive()?.Notice?.Contains("开合盖") == true, "unknown lid");
        state["LidKnown"] = true;
        state["BatteryPercent"] = -1;
        Check(Receive()?.Notice?.Contains("等待电量") == true, "unknown battery");
        state["BatteryPercent"] = 10;
        Check(Receive()?.Notice?.Contains("低电量") == true, "low battery");
        state["BatteryPercent"] = 78;
        state["Diagnostics"]!["ThermalHold"] = true;
        Check(Receive()?.Notice?.Contains("温度保护") == true, "temperature override");
        state["Diagnostics"]!["ThermalHold"] = false;
        state["Options"]!["Mode"] = "manual";
        Check(Receive()?.Notice?.Contains("恢复自动") == true, "defer in manual");
        state["Options"]!["Enabled"] = false;
        Check(Receive()?.Notice?.Contains("暂停") == true, "pause");
        state["OwnerMode"] = "AcActive";
        Check(Receive()?.Notice?.Contains("奥创") == true, "owner changed");
        state["ConfigRevision"] = 7;
        Check(Receive() == null, "await fresh state");
        state["ConfigRevision"] = 9;
        Check(Receive()?.Error != null, "superseded");
        state["ConfigRevision"] = 8;
        state["LastCommand"]!["Ok"] = false;
        Check(Receive()?.Error != null, "rejected");
        state["LastCommand"]!["Ok"] = true;
        state["LastCommand"]!["RequestId"] = Guid.NewGuid();
        Check(Receive()?.Error != null, "other request");
        state["InstanceId"] = Guid.NewGuid();
        Check(Receive()?.Error?.Contains("重启") == true, "new service instance");
        data["Diagnostics"]!["PptMatched"] = true;
        data["Diagnostics"]!["PptReadUtc"] = DateTime.UtcNow.AddSeconds(-31).ToString("O");
        Check(Readings.PptStatus.Contains("过期"), "expired PPT");
        data["WifiSsid"] = "do-not-export";
        data["LastAction"] = "do-not-export";
        data["AppId"] = "do-not-export";
        data["Diagnostics"]!["ProbeVersion"] = "do-not-export";
        data["AppliedCoStatus"] = "do-not-export";
        data["History"]![0]!["Tier"] = "do-not-export";
        byte[] bytes = LocalReport.Create();
        Check(bytes.Length < 65536 && !System.Text.Encoding.UTF8.GetString(bytes).Contains("do-not-export"), "white list report");
        Check(JsonNode.Parse(bytes)!["Trend"]!.AsArray().Count == 28, "trend count");
        File.WriteAllBytes(Path.Combine(path, "synthetic-report.json"), bytes);
        PilotState.InitializePreview();
    }
    static void SourceTests()
    {
        var file = Path.Combine(path, "fake.json");
        var now = DateTimeOffset.UtcNow;
        int generation = 0;
        void Read() => PilotState.RefreshFile(file, now);
        void Write(string value)
        {
            File.WriteAllText(file, value);
            File.SetLastWriteTimeUtc(file, now.UtcDateTime.AddMilliseconds(++generation));
            Read();
        }
        var data = PilotState.Data;
        data["UpdatedAt"] = now.AddSeconds(-19).ToString("O");
        Write(data.ToJsonString());
        Check(!Readings.Connected, "fresh file stale content");
        Write("{bad}");
        Check(!Readings.Connected, "corrupted");
        data["UpdatedAt"] = now.AddSeconds(10).ToString("O");
        Write(data.ToJsonString());
        Check(!Readings.Connected, "future");
        data["UpdatedAt"] = now.ToString("O");
        data["Energy"]!["SampledUtc"] = now.AddSeconds(-25).ToString("O");
        Write(data.ToJsonString());
        Check(Readings.Connected && Readings.Watts == null && Readings.Node("Sensors") != null && Readings.Value("MinutesLeft") == null, "source degrade");
        data["Energy"]!["SampledUtc"] = now.ToString("O");
        Write(data.ToJsonString());
        Check(Readings.Watts != null, "source restore");
        File.SetLastWriteTimeUtc(file, now.UtcDateTime.AddMinutes(1));
        using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Read();
            Check(Readings.Connected && Readings.Watts != null, "transient sharing conflict keeps fresh data");
        }
        data["Energy"]!["SampleMs"] = Environment.TickCount64 - 19000;
        Write(data.ToJsonString());
        Check(Readings.Connected && Readings.Watts == null && Readings.Node("Sensors") != null,
            "wall time cannot renew an old monotonic sample");
        data["Energy"]!["SampleMs"] = Environment.TickCount64 + 200000;
        Write(data.ToJsonString());
        Check(Readings.Watts == null && PilotState.Get("EnergyState") == "Future", "previous boot monotonic sample");
        data["Energy"]!["SampleMs"] = Environment.TickCount64 - 4000;
        data["Energy"]!["ValidMs"] = 2500;
        Write(data.ToJsonString());
        Check(Readings.Watts == null, "shorter source validity");
        data["Energy"]!["ValidMs"] = 18000;
        Write(data.ToJsonString());
        Check(Readings.Watts != null, "valid monotonic sample");
        now = now.AddSeconds(19);
        Read();
        Check(!Readings.Connected, "unchanged file expiration");
        PilotState.InitializePreview();
    }
    private static void DeliveryTests()
    {
        string file = Path.Combine(path, "delivery.json");
        var instance = Guid.NewGuid();
        var modified = DateTime.UtcNow;
        int delivered = 0, invalid = 0;
        void Replace(int revision)
        {
            File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(new
            {
                UpdatedAt = DateTime.UtcNow, InstanceId = instance, Revision = revision, PowerSource = "AC"
            }));
            // Replacements on coarse filesystems can share the same modification timestamp.
            File.SetLastWriteTimeUtc(file + ".tmp", modified);
            if (File.Exists(file)) File.Replace(file + ".tmp", file, null);
            else File.Move(file + ".tmp", file);
        }
        void Wait(int revision)
        {
            var elapsed = Stopwatch.StartNew();
            while (elapsed.ElapsedMilliseconds < 2000 && PilotState.GetInt("Revision") != revision)
            {
                Application.DoEvents();
                Thread.Sleep(5);
            }
            Check(PilotState.GetInt("Revision") == revision, $"coalesced publication {revision}");
        }
        Replace(1);
        PilotState.RefreshFile(file, DateTimeOffset.UtcNow, notified: true);
        using var context = new WindowsFormsSynchronizationContext();
        using (var changes = new SnapshotSubscription(file, context, () =>
        {
            delivered++;
            bool read = PilotState.RefreshFile(file, DateTimeOffset.UtcNow, notified: true);
            if (!Readings.Connected) invalid++;
            return read;
        }))
        {
            Replace(2);
            Wait(2);
            for (int revision = 3; revision <= 12; revision++) Replace(revision);
            Wait(12);
            Check(delivered is >= 2 and <= 4 && invalid == 0, "control burst preserves final state without flicker");
            Replace(13);
        }
        Application.DoEvents();
        Check(PilotState.GetInt("Revision") == 12, "no refresh after panel closes");
        // Hold a replacement through its first notification. Releasing a read handle emits no change.
        int attempted = 0;
        FileStream? locked = null;
        using (var retry = new SnapshotSubscription(file, context, () =>
        {
            attempted++;
            bool read = PilotState.RefreshFile(file, DateTimeOffset.UtcNow, notified: true);
            locked?.Dispose();
            locked = null;
            return read;
        }))
        {
            Replace(14);
            using (locked = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None)) Wait(14);
            Check(attempted == 2, "one deferred retry on sharing violation");
        }
        Replace(9);
        PilotState.RefreshFile(file, DateTimeOffset.UtcNow, notified: true);
        Check(PilotState.GetInt("Revision") == 14, "same instance ignores an older revision");
        instance = Guid.NewGuid();
        Replace(1);
        PilotState.RefreshFile(file, DateTimeOffset.UtcNow, notified: true);
        Check(PilotState.GetInt("Revision") == 1, "new service instance restarts numbering");
        PilotState.InitializePreview();
    }
    [DllImport("user32.dll")] private static extern uint GetGuiResources(IntPtr process, uint flag);
    private static void Stress()
    {
        using var proc = Process.GetCurrentProcess();
        var clock = Stopwatch.StartNew();
        using var perf = new StreamWriter(Path.Combine(path, "latency.csv"));
        perf.WriteLine("cycle,quick_ms,click_ms,center_ms,switch_ms,widget_ms,allocated,gc0,gc1,gc2");
        for (int i = 0; i <= 100; i++)
        {
            if (i > 0)
            {
                long before = GC.GetTotalAllocatedBytes();
                var watch = Stopwatch.StartNew();
                using var quick = new CenterForm(true);
                Display(quick);
                double openQuick = watch.Elapsed.TotalMilliseconds;
                var label = i % 2 == 1 ? "续航偏好" : "均衡偏好";
                var button = Visible(quick).OfType<OrbitButton>().Single(b => b.AccessibleName == label);
                watch.Restart();
                button.PerformClick();
                Pump(quick);
                double feedback = watch.Elapsed.TotalMilliseconds;
                Check(button.Selected && Readings.Preference == (i % 2 == 1 ? 0 : 1), $"cycle {i} selection");
                watch.Restart();
                using var panel = new CenterForm();
                Display(panel);
                double openPanel = watch.Elapsed.TotalMilliseconds;
                watch.Restart();
                panel.SelectPage(i % 5);
                Pump(panel);
                double page = watch.Elapsed.TotalMilliseconds;
                quick.SelectPage(i % 4);
                watch.Restart();
                using var widget = new WidgetForm();
                using var frame = widget.Render(true);
                double render = watch.Elapsed.TotalMilliseconds;
                long allocation = GC.GetTotalAllocatedBytes() - before;
                perf.WriteLine(FormattableString.Invariant($"{i},{openQuick:F3},{feedback:F3},{openPanel:F3},{page:F3},{render:F3},{allocation},{GC.CollectionCount(0)},{GC.CollectionCount(1)},{GC.CollectionCount(2)}"));
            }
            if (i % 10 == 0 || i == 1)
            {
                Application.DoEvents();
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                proc.Refresh();
                reports.Add(FormattableString.Invariant($"{i},{clock.ElapsedMilliseconds},{proc.TotalProcessorTime.TotalMilliseconds:F1},{proc.HandleCount},{GetGuiResources(proc.Handle, 0)},{GetGuiResources(proc.Handle, 1)},{proc.WorkingSet64},{proc.PrivateMemorySize64},{GC.GetTotalMemory(false)}"));
                File.WriteAllLines(Path.Combine(path, "stress.csv"), new[] { "cycles,wall_ms,cpu_ms,handles,gdi,user,workingSet,private,managed" }.Concat(reports));
            }
        }
    }
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length is < 2 or > 3 || args[1] is not ("100" or "125" or "150" or "175" or "200" or "native") ||
            args.Length == 3 && args[2] is not ("stress" or "menu"))
        {
            Console.Error.WriteLine("Inspect <new-directory> 100|125|150|175|200|native [stress|menu]");
            return 2;
        }
        path = Path.GetFullPath(args[0]);
        if (Directory.Exists(path) || File.Exists(path)) return 2;
        Directory.CreateDirectory(path);
        ApplicationConfiguration.Initialize();
        PilotState.InitializePreview();
        using var basis = new Form();
        UiScale.PreviewFactor = args[1] == "native" ? 1f : int.Parse(args[1]) * 96f / (100 * basis.DeviceDpi);
        try
        {
            if (args.Length > 2 && args[2] == "stress") Stress();
            else if (args.Length > 2 && args[2] == "menu") { MenuTests(); ProtocolTests(); }
            else { TestWindow(true); TestWindow(false); Widget(); SourceTests(); DeliveryTests(); ProtocolTests(); MenuTests(); }
        }
        catch (Exception ex) { failures.Add(ex.ToString()); }
        File.WriteAllLines(Path.Combine(path, "checks.txt"), checks);
        File.WriteAllLines(Path.Combine(path, "issues.txt"), failures);
        Console.WriteLine($"scale={args[1]} checks={checks.Count} failures={failures.Count}");
        foreach (var line in failures.Take(6)) Console.WriteLine(line);
        return failures.Count == 0 ? 0 : 1;
    }
}
