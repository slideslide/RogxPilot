using System.Drawing.Drawing2D;
using System.Text.Json.Nodes;

namespace RogxPowerDaemon;

internal sealed class CenterForm : Form
{
    private sealed class ChoiceButton : ActionButton
    {
        private int _selected = -1;
        private static string Caption(object? item)
        {
            string value = item?.ToString() ?? "";
            return Scenes.Contains(value) ? SceneTitle(value) : TierName(value);
        }
        public List<object> Items { get; } = new();
        public event EventHandler? SelectedIndexChanged;
        public object? SelectedItem
        {
            get => _selected < 0 ? null : Items[_selected];
            set => SelectedIndex = value == null ? -1 : Items.IndexOf(value);
        }
        public int SelectedIndex
        {
            get => _selected;
            set
            {
                if (_selected == value) return;
                _selected = value;
                Text = Caption(SelectedItem) + "   ▾";
                SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public ChoiceButton()
        {
            Height = 44;
            Click += (_, _) =>
            {
                var menu = Eclipse.Menu();
                foreach (var item in Items)
                {
                    var entry = new ToolStripMenuItem(Caption(item)) { Checked = Equals(item, SelectedItem) };
                    entry.Click += (_, _) => SelectedItem = item;
                    menu.Items.Add(entry);
                }
                menu.Closed += (_, _) => { if (IsHandleCreated) BeginInvoke((Action)menu.Dispose); else menu.Dispose(); };
                menu.Show(this, 0, Height);
            };
        }
    }

    private static readonly string[] Tiers = { "Idle", "Light", "Work", "Compute", "Graphics" };
    private static readonly string[] Scenes =
    {
        "Home_AC_Open", "Home_AC_Closed", "Home_PD_Open", "Home_PD_Closed", "Home_BAT_Open", "Home_BAT_Closed",
        "Away_AC_Open", "Away_AC_Closed", "Away_PD_Open", "Away_PD_Closed", "Away_BAT_Open", "Away_BAT_Closed"
    };

    private readonly bool _quick;
    private readonly FlowLayoutPanel _navigation = new()
    {
        Dock = DockStyle.Top, Padding = new Padding(14, 0, 12, 10), AutoSize = true, BackColor = Style.Bg
    };
    private readonly Panel _body = new() { Dock = DockStyle.Fill };
    private readonly List<NavButton> _pages = new();
    private readonly Dictionary<string, Button> _sceneButtons = new();
    private readonly Dictionary<int, Button> _biasButtons = new();
    private int _selectedPage;
    private OrbitDiscView? _orbitDisc;
    internal int TabCount => _pages.Count;
    private readonly Dictionary<string, Label> _live = new(StringComparer.Ordinal);
    private readonly List<(string Key, Label View)> _readings = new();
    private readonly ToolTip _quickTips = new() { ShowAlways = true, InitialDelay = 450, ReshowDelay = 100, AutoPopDelay = 5000 };
    private readonly ChoiceButton _tier = new() { Width = 145 };
    private readonly NumberField _minutes = new(0, 720, 5, 0);
    private readonly ChoiceButton _charge = new() { Width = 145 };
    private readonly ChoiceButton _refresh = new() { Width = 145 };
    private readonly NumberField _fps = new(30, 180, 5, 60);
    private readonly NumberField _sceneBias = new(-2, 2, 1, 0);
    private readonly ChoiceButton _scene = new() { Width = 210 };
    private readonly TextBox _appId = new() { Width = 305, MaxLength = 32, PlaceholderText = "32 位本地 AppId" };
    private readonly Label _sceneCaption = Style.Label("", 9, false, Style.Dim);
    private readonly HistoryGraph _historyGraph = new() { Height = 176, Dock = DockStyle.Top, Margin = new Padding(4, 8, 4, 12) };
    private readonly DataGridView _coreGrid = new()
    {
        Dock = DockStyle.Top, Height = 330, ReadOnly = true, AllowUserToAddRows = false,
        AllowUserToDeleteRows = false, AllowUserToResizeRows = false, RowHeadersVisible = false,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, BackgroundColor = Style.Card,
        BorderStyle = BorderStyle.None, CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
        GridColor = Eclipse.Line, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        MultiSelect = false, EnableHeadersVisualStyles = false
    };

    public CenterForm(bool quick = false)
    {
        _quick = quick;
        Text = quick ? "ROGX Pilot · 快捷面板" : "ROGX Pilot · 控制中心";
        BackColor = Style.Bg;
        ForeColor = Style.Fg;
        Font = new Font("Microsoft YaHei UI", 10F, FontStyle.Regular, GraphicsUnit.Point);
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        MinimumSize = quick ? new Size(400, 430) : new Size(700, 510);
        Size = quick ? new Size(430, 460) : new Size(1040, 790);
        StartPosition = FormStartPosition.CenterScreen;

        var icon = TrayApp.TrayIcon();
        Icon = icon;
        Disposed += (_, _) => icon.Dispose();
        Disposed += (_, _) => _quickTips.Dispose();
        _appId.BackColor = Eclipse.Surface;
        _appId.ForeColor = Style.Fg;
        _appId.BorderStyle = BorderStyle.FixedSingle;
        _coreGrid.DefaultCellStyle.BackColor = Style.Card;
        _coreGrid.DefaultCellStyle.ForeColor = Style.Fg;
        _coreGrid.ColumnHeadersDefaultCellStyle.BackColor = Style.Bg;
        _coreGrid.ColumnHeadersDefaultCellStyle.ForeColor = Style.Dim;
        _coreGrid.ColumnHeadersDefaultCellStyle.SelectionBackColor = Style.Bg;
        _coreGrid.ColumnHeadersDefaultCellStyle.SelectionForeColor = Style.Fg;
        _coreGrid.DefaultCellStyle.SelectionBackColor = Eclipse.Hover;
        _coreGrid.DefaultCellStyle.SelectionForeColor = Style.Fg;
        _coreGrid.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None;
        _coreGrid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells;
        _coreGrid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize;
        Eclipse.DarkScroll(_coreGrid);
        ReadInitialOptions();
        BuildInterface();
        SelectPage(0);
        PilotState.Changed += StateChanged;
        Disposed += (_, _) => PilotState.Changed -= StateChanged;
    }

    private void ReadInitialOptions()
    {
        foreach (string tier in Tiers) _tier.Items.Add(tier);
        string initialTier = PilotState.Get("Options.ManualTier", "Work");
        _tier.SelectedItem = _tier.Items.Contains(initialTier) ? initialTier : "Work";
        _minutes.Value = Clamp(GetInt("Options.TargetMinutes", 0), 0, 720);
        _charge.Items.Add("自动");
        for (int limit = 60; limit <= 100; limit++) _charge.Items.Add($"{limit}%");
        int chargeLimit = GetInt("Options.ChargeLimit", 0);
        _charge.SelectedIndex = chargeLimit == 0 ? 0 : Math.Clamp(chargeLimit - 59, 1, 41);
        _refresh.Items.AddRange(new object[] { "自动", "60 Hz", "180 Hz" });
        int refreshHz = GetInt("Options.RefreshHz", 0);
        _refresh.SelectedIndex = refreshHz switch { 60 => 1, 180 => 2, _ => 0 };
        _fps.Value = Clamp(GetInt("Options.TargetFps", 60), 30, 180);

        foreach (string scene in Scenes) _scene.Items.Add(scene);
        string activeScene = PilotState.Get("ActiveScenario", Scenes[0]);
        _scene.SelectedItem = _scene.Items.Contains(activeScene) ? activeScene : Scenes[0];
        _scene.SelectedIndexChanged += (_, _) => { LoadSelectedSceneBias(); RefreshSceneCaption(); };
        LoadSelectedSceneBias();
        RefreshSceneCaption();
        _appId.Text = PilotState.Get("AppId", "");
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Eclipse.DarkCaption(Handle);
    }

    private void BuildInterface()
    {
        var header = new PilotHeader { Dock = DockStyle.Top, Height = 80 };
        var brand = Style.Label("ROGX Pilot", 16);
        brand.Location = new Point(60, 22);
        var logo = new Panel { Location = new Point(23, 23), Size = new Size(32, 32), BackColor = Style.Bg };
        logo.Paint += (_, e) => TrayApp.DrawMark(e.Graphics, logo.Width);
        var connection = Style.Label("等待状态", 9, false, Style.Fg);
        var updated = Style.Label("", 9, false, Style.Dim);
        _live["Connection"] = connection;
        _live["Updated"] = updated;
        brand.BackColor = connection.BackColor = updated.BackColor = Color.Transparent;
        header.Controls.AddRange(new Control[] { logo, brand, connection, updated });
        header.Layout += (_, _) =>
        {
            int right = header.ClientSize.Width - logo.Left;
            brand.Visible = header.ClientSize.Width >= header.Height * 6;
            connection.Location = new Point(right - connection.Width, header.Height / 5);
            updated.Location = new Point(right - updated.Width, header.Height / 2);
        };
        var footer = Style.Label("—", 9, false, Style.Dim);
        footer.Dock = DockStyle.Bottom;
        footer.AutoSize = false;
        footer.AutoEllipsis = true;
        footer.Height = 37;
        footer.TextAlign = ContentAlignment.MiddleLeft;
        footer.Padding = new Padding(24, 0, 10, 0);
        _live["Footer"] = footer;
        Controls.Add(_body);
        Controls.Add(footer);
        Controls.Add(_navigation);
        Controls.Add(header);
        if (_quick)
        {
            header.Visible = false;
            _navigation.Visible = false;
            footer.Visible = false;
        }

        if (_quick)
        {
            AddTab("快捷控制", BuildQuickControls());
            AddTab("概览", BuildOverview());
        }
        else
        {
            AddTab("概览", BuildOverview());
            AddTab("运行控制", BuildControls());
            AddTab("场景配置", BuildScenes());
            AddTab("应用策略", BuildApplications());
            AddTab("历史与诊断", BuildDiagnostics());
        }
    }

    private void AddTab(string title, Control content)
    {
        int index = TabCount;
        OrbitGlyph glyph = title switch
        {
            "快捷控制" => OrbitGlyph.Sliders,
            "概览" => OrbitGlyph.Home,
            "运行控制" => OrbitGlyph.Power,
            "场景配置" => OrbitGlyph.Sun,
            "应用策略" => OrbitGlyph.Apps,
            "历史与诊断" => OrbitGlyph.History,
            _ => OrbitGlyph.More
        };
        var button = new NavButton(title, glyph);
        button.Click += (_, _) => SelectPage(index);
        _pages.Add(button);
        _navigation.Controls.Add(button);
        content.Visible = false;
        _body.Controls.Add(content);
    }

    internal void SelectPage(int index)
    {
        _selectedPage = index;
        for (int i = 0; i < TabCount; i++)
        {
            _pages[i].SetActive(i == index);
            _body.Controls[i].Visible = i == index;
        }
        RefreshLiveState();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == (Keys.Control | Keys.Tab) || keyData == (Keys.Control | Keys.Shift | Keys.Tab) ||
            (_quick && (keyData == (Keys.Alt | Keys.Right) || keyData == (Keys.Alt | Keys.Left))))
        {
            int direction = keyData.HasFlag(Keys.Shift) || keyData == (Keys.Alt | Keys.Left) ? -1 : 1;
            SelectPage((_selectedPage + direction + TabCount) % TabCount);
            if (_quick) FirstFocusable(_body.Controls[_selectedPage])?.Focus();
            else _pages[_selectedPage].Focus();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private static Control? FirstFocusable(Control root)
    {
        if (root.Visible && root.Enabled && root.TabStop) return root;
        foreach (Control child in root.Controls)
            if (FirstFocusable(child) is { } target) return target;
        return null;
    }

    private Control BuildOverview()
    {
        var page = Page();
        if (_quick)
        {
            var back = new OrbitSymbolButton(OrbitGlyph.Back, "返回快捷控制")
            {
                Size = new Size(52, 52), Margin = new Padding(4, 2, 4, 8)
            };
            _quickTips.SetToolTip(back, "返回快捷控制。也可按 Alt+Left");
            back.Click += (_, _) => SelectPage(0);
            page.Controls.Add(back);
        }
        var state = Card("运行状态");
        AddLive(state, "Decision", "当前策略");
        AddLive(state, "Mode", "控制模式");
        AddLive(state, "Scenario", "活动场景");
        AddLive(state, "Owner", "功耗控制权");
        AddLive(state, "Tier", "当前负载档");
        AddLive(state, "Profile", "已应用配置");
        AddLive(state, "Input", "前台输入");
        AddLive(state, "Battery", "电池与供电");
        page.Controls.Add(state);

        var energy = Card("整机与处理器遥测");
        AddLive(energy, "WholePower", "整机电池放电");
        AddLive(energy, "Forecast", "续航估计");
        AddLive(energy, "BatteryEnergy", "剩余 / 满充电量");
        AddLive(energy, "CpuPower", "CPU 核心功率");
        AddLive(energy, "PackagePower", "APU 整包 FAST PPT");
        AddLive(energy, "SocPower", "SoC 独立功率");
        AddLive(energy, "GpuPower", "GPU 独立功率");
        AddLive(energy, "GpuLoad", "GPU / 计算 / 视频负载");
        AddLive(energy, "Temperature", "温度与风扇");
        page.Controls.Add(energy);

        var frames = Card("帧时间与短时性能");
        AddLive(frames, "FrameStatus", "帧采集状态");
        AddLive(frames, "FrameDecision", "帧控制建议");
        AddLive(frames, "Boost", "限时释放");
        AddLive(frames, "Wake", "最近唤醒来源");
        page.Controls.Add(frames);
        return page;
    }

    private Control BuildControls()
    {
        var page = Page();
        page.Controls.Add(ModeCard());

        var endurance = Card("续航与充电");
        AddLive(endurance, "ChargeStatus", "当前充电上限");
        endurance.Controls.Add(Row("目标使用时长", _minutes, Style.Label("分钟", 9, false, Style.Dim),
            Style.Button("保存目标", () => Style.Send(new { TargetMinutes = (int)_minutes.Value }))));
        endurance.Controls.Add(Row("电池充电上限", _charge,
            Style.Button("保存上限", () => Style.Send(new { ChargeLimit = ChargeLimitValue() }))));
        endurance.Controls.Add(Style.Label("充电策略由守护进程按当前供电场景执行。", 9, false, Style.Dim));
        page.Controls.Add(endurance);

        var display = Card("刷新率与帧时间");
        display.Controls.Add(Row("屏幕刷新率", _refresh,
            Style.Button("保存刷新率", () => Style.Send(new { RefreshHz = RefreshRateValue() }))));
        display.Controls.Add(Row("目标帧率", _fps, Style.Label("FPS", 9, false, Style.Dim),
            Style.Button("保存帧率", () => Style.Send(new { TargetFps = (int)_fps.Value }))));
        display.Controls.Add(SettingToggle("自适应帧率", "Options.AdaptiveFrames", "AdaptiveFrames"));
        display.Controls.Add(SettingToggle("后台节能", "Options.EcoBackground", "EcoBackground"));
        display.Controls.Add(SettingToggle("个性化学习", "Options.Learn", "Learn"));
        AddLive(display, "FrameStatus", "当前帧源");
        page.Controls.Add(display);

        var boost = Card("限时性能释放");
        AddLive(boost, "Boost", "释放状态");
        boost.Controls.Add(BoostRow());
        page.Controls.Add(boost);
        return page;
    }

    private Control BuildQuickControls()
    {
        var page = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, AutoScroll = true, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, Padding = new Padding(12, 8, 12, 12), BackColor = Color.Black,
            AccessibleName = "ROGX Pilot 快捷控制"
        };
        Eclipse.DarkScroll(page);
        var hero = new Panel { Width = 360, Height = 372, BackColor = Color.Black, Margin = new Padding(0, 0, 0, 8) };
        var disc = new OrbitDiscView
        {
            Size = new Size(190, 190), AccessibleName = "电量与功耗圆盘",
            AccessibleDescription = "显示电量、预计续航和整机放电。按 Enter 查看详情",
            AccessibleRole = AccessibleRole.Graphic, AccessibleDefaultActionDescription = "查看详情"
        };
        _orbitDisc = disc;
        disc.Location = new Point((hero.Width - disc.Width) / 2, 64);
        disc.SetReadings(() => ReadingNumber("Battery"), () => ReadingNumber("WholePower"));
        hero.Controls.Add(disc);
        var hint = Style.Label("", 9, false, Style.Dim);
        hint.AutoSize = false;
        hint.TextAlign = ContentAlignment.MiddleCenter;
        hint.Visible = false;
        hint.SetBounds(12, 252, hero.Width - 24, 30);
        void ShowHint(string text)
        {
            hint.Text = text;
            hint.Visible = true;
        }
        void HideHintWhenPointerLeavesHero()
        {
            bool pointerInside = hero.ClientRectangle.Contains(hero.PointToClient(Cursor.Position));
            if (!pointerInside && !hero.ContainsFocus)
            {
                hint.Text = "";
                hint.Visible = false;
            }
        }
        hero.MouseLeave += (_, _) => HideHintWhenPointerLeavesHero();
        void ShowDiscDetails()
        {
            PilotState.RefreshSync();
            string battery = PilotState.Get("BatteryPercent") is { } percent && percent != "—" ? $"{percent}%" : "电量未知";
            string minutes = PilotState.Get("MinutesLeft") is { } remaining && remaining != "—" ? $"{remaining} 分钟" : "续航未知";
            string power = PilotState.Get("PowerSource") switch
            {
                "BAT" => $"{PilotState.Get("Energy.Watts")} W",
                "PD" or "AC" => "外接供电",
                _ => "功率未知"
            };
            ShowHint($"{battery} · {minutes} · {power}");
        }
        disc.Click += (_, _) => ShowDiscDetails();
        disc.Enter += (_, _) => ShowDiscDetails();
        disc.MouseEnter += (_, _) => ShowDiscDetails();
        disc.MouseLeave += (_, _) => HideHintWhenPointerLeavesHero();
        disc.Leave += (_, _) => HideHintWhenPointerLeavesHero();
        hero.Controls.Add(hint);

        int selected = Math.Clamp(GetInt("Options.Bias", 0) + 1, 0, 2);
        var modes = new FlowLayoutPanel
        {
            AutoSize = false, WrapContents = false, FlowDirection = FlowDirection.LeftToRight,
            BackColor = Color.Black, Size = new Size(240, 64), Location = new Point((hero.Width - 240) / 2, 294),
            AccessibleName = "性能与续航偏好"
        };
        OrbitGlyph[] glyphs = { OrbitGlyph.Leaf, OrbitGlyph.Waves, OrbitGlyph.Bolt };
        string[] names = { "续航", "均衡", "性能" };
        int[] biases = { -2, 0, 2 };
        var modeButtons = new List<OrbitSymbolButton>();
        for (int i = 0; i < glyphs.Length; i++)
        {
            int index = i;
            var button = new OrbitSymbolButton(glyphs[i], names[i])
            {
                Size = new Size(64, 58), Margin = new Padding(8, 2, 8, 2),
                AccessibleName = names[i] + "偏好", AccessibleRole = AccessibleRole.PushButton,
                AccessibleDefaultActionDescription = "选择偏好"
            };
            button.Selected = i == selected;
            button.AccessibleDescription = button.Selected ? "当前选中偏好" : "未选中";
            _quickTips.SetToolTip(button, names[i] + "偏好");
            button.Click += (_, _) =>
            {
                foreach (var item in modeButtons) { item.Selected = item == button; item.Invalidate(); }
                foreach (var item in modeButtons) item.AccessibleDescription = item == button ? "当前选中偏好" : "未选中";
                Style.Send(new { Bias = biases[index] });
                ShowHint(names[index] + "偏好");
            };
            button.Enter += (_, _) => ShowHint(names[index] + "偏好");
            button.MouseEnter += (_, _) => ShowHint(names[index] + "偏好");
            button.MouseLeave += (_, _) => HideHintWhenPointerLeavesHero();
            button.Leave += (_, _) => HideHintWhenPointerLeavesHero();
            modeButtons.Add(button);
            modes.Controls.Add(button);
        }
        hero.Controls.Add(modes);

        var actions = new FlowLayoutPanel
        {
            AutoSize = false, WrapContents = false, FlowDirection = FlowDirection.LeftToRight,
            BackColor = Color.Black, Size = new Size(212, 56), Location = new Point((hero.Width - 212) / 2, 8)
        };
        var timerToggle = new OrbitSymbolButton(OrbitGlyph.Timer, "限时性能释放")
        {
            Size = new Size(52, 52), Margin = new Padding(8, 0, 8, 0),
            AccessibleName = "限时性能释放", AccessibleRole = AccessibleRole.PushButton,
            AccessibleDescription = "已收起", AccessibleDefaultActionDescription = "展开或收起限时释放"
        };
        var settingsToggle = new OrbitSymbolButton(OrbitGlyph.Sliders, "展开设置")
        {
            Size = new Size(52, 52), Margin = new Padding(8, 0, 8, 0),
            AccessibleName = "续航与显示设置", AccessibleRole = AccessibleRole.PushButton,
            AccessibleDescription = "展开设置", AccessibleDefaultActionDescription = "展开或收起设置"
        };
        var overviewButton = new OrbitSymbolButton(OrbitGlyph.Grid, "设备概览")
        {
            Size = new Size(52, 52), Margin = new Padding(8, 0, 8, 0),
            AccessibleName = "设备概览", AccessibleRole = AccessibleRole.PushButton,
            AccessibleDefaultActionDescription = "打开设备概览"
        };
        _quickTips.SetToolTip(disc, "查看电量、预计续航和整机放电功率");
        _quickTips.SetToolTip(timerToggle, "限时性能释放");
        _quickTips.SetToolTip(settingsToggle, "续航、显示和运行设置");
        _quickTips.SetToolTip(overviewButton, "设备概览");
        timerToggle.Enter += (_, _) => ShowHint("限时性能释放");
        timerToggle.MouseEnter += (_, _) => ShowHint("限时性能释放");
        timerToggle.MouseLeave += (_, _) => HideHintWhenPointerLeavesHero();
        settingsToggle.Enter += (_, _) => ShowHint("续航与显示设置");
        settingsToggle.MouseEnter += (_, _) => ShowHint("续航与显示设置");
        settingsToggle.MouseLeave += (_, _) => HideHintWhenPointerLeavesHero();
        overviewButton.Enter += (_, _) => ShowHint("设备概览");
        overviewButton.MouseEnter += (_, _) => ShowHint("设备概览");
        overviewButton.MouseLeave += (_, _) => HideHintWhenPointerLeavesHero();
        actions.Controls.AddRange(new Control[] { timerToggle, settingsToggle, overviewButton });
        hero.Controls.Add(actions);

        var timed = Card("限时性能释放");
        AddLive(timed, "Boost", "当前状态");
        timed.Controls.Add(BoostRow());
        timed.Visible = false;
        timerToggle.Click += (_, _) =>
        {
            timed.Visible = !timed.Visible;
            timerToggle.Selected = timed.Visible;
            timerToggle.AccessibleDescription = timed.Visible ? "已展开" : "已收起";
            timerToggle.Invalidate();
        };

        var preferences = Card("续航与显示");
        preferences.Controls.Add(ModeCard());
        preferences.Controls.Add(Row("目标时长", _minutes, Style.Label("分钟", 9, false, Style.Dim),
            Style.Button("保存", () => Style.Send(new { TargetMinutes = (int)_minutes.Value }))));
        preferences.Controls.Add(Row("充电上限", _charge,
            Style.Button("保存", () => Style.Send(new { ChargeLimit = ChargeLimitValue() }))));
        preferences.Controls.Add(Row("刷新率", _refresh, Style.Button("保存", () => Style.Send(new { RefreshHz = RefreshRateValue() }))));
        preferences.Controls.Add(Row("目标帧率", _fps, Style.Label("FPS", 9, false, Style.Dim),
            Style.Button("保存", () => Style.Send(new { TargetFps = (int)_fps.Value }))));
        preferences.Visible = false;
        settingsToggle.Click += (_, _) =>
        {
            preferences.Visible = !preferences.Visible;
            settingsToggle.Selected = preferences.Visible;
            settingsToggle.AccessibleName = preferences.Visible ? "收起设置" : "展开设置";
            settingsToggle.AccessibleDescription = preferences.Visible ? "已展开" : "已收起";
            settingsToggle.Invalidate();
            if (preferences.Visible) _tier.Focus();
        };
        overviewButton.Click += (_, _) => SelectPage(1);

        var system = Card("当前设备状态");
        AddLive(system, "Decision", "决策");
        AddLive(system, "Battery", "电池");
        AddLive(system, "WholePower", "整机放电");
        AddLive(system, "CpuPower", "CPU 核心功率");
        AddLive(system, "PackagePower", "APU 整包 FAST PPT");
        AddLive(system, "Temperature", "温度与风扇");
        preferences.Controls.Add(system);
        page.Controls.Add(hero);
        page.Controls.Add(timed);
        page.Controls.Add(preferences);
        void FitHero()
        {
            if (page.ClientSize.Width <= 0) return;
            int available = page.ClientSize.Width - page.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth;
            hero.Width = Math.Max(360, available);
            disc.Left = (hero.Width - disc.Width) / 2;
            hint.SetBounds(12, 252, hero.Width - 24, 30);
            modes.Left = (hero.Width - modes.Width) / 2;
            actions.Left = (hero.Width - actions.Width) / 2;
        }
        page.ClientSizeChanged += (_, _) => FitHero();
        page.VisibleChanged += (_, _) => { if (page.Visible) FitHero(); };
        return page;
    }

    private float? ReadingNumber(string key)
    {
        if (!_live.TryGetValue(key, out Label? label)) return null;
        var match = System.Text.RegularExpressions.Regex.Match(label.Text, @"[-+]?(?:[0-9]+(?:[.,][0-9]*)?|[.,][0-9]+)");
        return match.Success && float.TryParse(match.Value.Replace(',', '.'), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out float value) ? value : null;
    }

    private Control BuildScenes()
    {
        var page = Page();
        var active = Card("场景偏置");
        AddLive(active, "Scenario", "实际活动场景");
        active.Controls.Add(Row("编辑场景", _scene));
        active.Controls.Add(_sceneCaption);
        active.Controls.Add(Row("场景偏置", _sceneBias,
            Style.Label("−2 续航 · 0 均衡 · +2 性能", 9, false, Style.Dim),
            Style.Button("保存此场景偏置", SaveSceneBias)));
        active.Controls.Add(Style.Label("开盖离电时使用场景偏置。接电和合盖由固定策略控制。", 9, false, Style.Dim));
        page.Controls.Add(active);

        foreach (string homeAway in new[] { "Home", "Away" })
        {
            var group = Card(homeAway == "Home" ? "在家 · 六种供电与开合场景" : "离家 · 六种供电与开合场景");
            var grid = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3, RowCount = 2, Padding = new Padding(2) };
            for (int i = 0; i < 3; i++) grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.333F));
            for (int row = 0; row < 2; row++) grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            foreach (string source in new[] { "AC", "PD", "BAT" })
            foreach (string lid in new[] { "Open", "Closed" })
            {
                string key = $"{homeAway}_{source}_{lid}";
                var cell = new Panel { Dock = DockStyle.Fill, Height = 58, Margin = new Padding(4), BackColor = Style.Card };
                var button = Style.Button($"{SourceLabel(source)} · {LidLabel(lid)}", () => SelectScene(key));
                _sceneButtons.Add(key, button);
                button.Dock = DockStyle.Fill;
                cell.Controls.Add(button);
                int column = Array.IndexOf(new[] { "AC", "PD", "BAT" }, source);
                grid.Controls.Add(cell, column, lid == "Open" ? 0 : 1);
            }
            group.Controls.Add(grid);
            page.Controls.Add(group);
        }
        return page;
    }

    private Control BuildApplications()
    {
        var page = Page();
        var current = Card("前台应用");
        AddLive(current, "App", "应用身份");
        AddLive(current, "Activity", "活动状态");
        current.Controls.Add(Style.Label("应用 ID 是本地哈希值。分类反馈仅针对当前前台应用。", 9, false, Style.Dim));
        var feedback = new FlowLayoutPanel { AutoSize = true, WrapContents = true, BackColor = Style.Card };
        foreach (var item in new[] { ("自动判断", "auto"), ("游戏", "game"), ("视频", "video"), ("浏览器", "browser"), ("开发", "development"), ("远程", "remote"), ("办公", "office"), ("其他", "other") })
        {
            var option = Style.Button(item.Item1, () => SendFeedback(item.Item2));
            option.MinimumSize = new Size(96, 36);
            feedback.Controls.Add(option);
            if (feedback.Controls.Count == 4) feedback.SetFlowBreak(option, true);
        }
        current.Controls.Add(Row("分类反馈", feedback));
        page.Controls.Add(current);

        var placement = Card("跨 CCD 软调度授权");
        AddLive(placement, "Placement", "授权状态");
        placement.Controls.Add(Row("本地 AppId", _appId));
        placement.Controls.Add(Row("应用授权",
            Style.Button("允许软调度", () => SendPlacement(true)),
            Style.Button("撤销授权", () => SendPlacement(false))));
        placement.Controls.Add(SettingToggle("软调度总开关", "Options.SoftPlacement", "SoftPlacement"));
        placement.Controls.Add(Style.Label("授权仅适用于当前填写的 32 位本地 AppId；全局开关关闭时授权不生效。", 9, false, Style.Dim));
        page.Controls.Add(placement);

        var safety = Card("后台保护");
        AddLive(safety, "Background", "关键后台任务");
        AddLive(safety, "Foreground", "前台分类与全屏");
        safety.Controls.Add(Style.Label("SSH、网络、开发与远程服务状态由守护进程判断和保护。", 9, false, Style.Dim));
        page.Controls.Add(safety);
        return page;
    }

    private Control BuildDiagnostics()
    {
        var page = Page();
        var history = Card("整机放电历史");
        AddLive(history, "HistorySummary", "样本概况");
        history.Controls.Add(_historyGraph);
        page.Controls.Add(history);

        var cores = Card("逐核 CO 与休眠驻留率");
        AddLive(cores, "CoStatus", "CO 应用状态");
        var gridHost = new Panel { Height = 330, MinimumSize = new Size(0, 330) };
        _coreGrid.Dock = DockStyle.Fill;
        gridHost.Controls.Add(_coreGrid);
        cores.Controls.Add(gridHost);
        page.Controls.Add(cores);

        var details = Card("硬件、帧源与回退诊断");
        foreach (string key in new[] { "Wake", "Telemetry", "FrameStatus", "FrameDecision", "Ccd", "Thermal", "Blocked", "Services", "Action" })
            AddLive(details, key, key switch
            {
                "Wake" => "唤醒来源", "Telemetry" => "固件遥测", "FrameStatus" => "帧时间来源",
                "FrameDecision" => "帧控制状态", "Ccd" => "CCD 与能效画像", "Thermal" => "温度保护",
                "Blocked" => "保护与阻止原因", "Services" => "Armoury Crate 服务", _ => "最近硬件操作"
            });
        page.Controls.Add(details);

        var historyDetails = Card("历史与学习记录");
        AddLive(historyDetails, "Learning", "学习状态");
        AddLive(historyDetails, "HistoryRange", "历史区间");
        AddLive(historyDetails, "Efficiency", "能效样本");
        AddLive(historyDetails, "Endurance", "续航模型");
        page.Controls.Add(historyDetails);

        var rollback = Card("逐核 CO 安全操作");
        rollback.Controls.Add(Style.Label("此操作会向守护进程发送逐核配置重置请求。", 9, false, Style.Dim));
        rollback.Controls.Add(Style.Button("确认后重置逐核 CO", () =>
        {
            if (MessageBox.Show("发送 ResetPerCore 请求并禁用逐核功能？", "确认逐核回退", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                Style.Send(new { ResetPerCore = true });
        }));
        page.Controls.Add(rollback);
        return page;
    }

    private void AddLive(Panel card, string key, string title)
    {
        var value = Style.Label("等待状态", 10, false, Style.Fg);
        value.AccessibleName = title;
        value.AccessibleRole = AccessibleRole.StaticText;
        _readings.Add((key, value));
        card.Controls.Add(Row(title, value));
    }

    private FlowLayoutPanel ModeCard()
    {
        var mode = Card("离电开盖偏好");
        AddLive(mode, "ControlMode", "当前设置");
        mode.Controls.Add(Row("控制方式", Style.Button("恢复自动", () => Style.Send(new { Enabled = true, Mode = "auto" })),
            Style.Button("暂停控制", () => Style.Send(new { Enabled = false }))));
        mode.Controls.Add(Row("手动档位", _tier, TierButton()));
        mode.Controls.Add(BiasRow(!_quick));
        return mode;
    }

    private FlowLayoutPanel BiasRow(bool detailed)
    {
        string[] labels = { "续航优先", "省电", "均衡", "响应", "性能优先" };
        for (int i = -2; i <= 2; i += detailed ? 1 : 2)
        {
            int value = i;
            var button = Style.Button(labels[value + 2], () => Style.Send(new { Bias = value }));
            _biasButtons.Add(value, button);
        }
        return Row("全局偏好", _biasButtons.Values.Cast<Control>().ToArray());
    }

    private FlowLayoutPanel BoostRow()
    {
        var durations = new[] { 5, 15, 30, 60, 0 };
        return Row("时长（分钟）", durations.Select(minutes =>
        {
            var button = Style.Button(minutes == 0 ? "取消" : minutes.ToString(), () => SendBoost(minutes));
            button.AccessibleName = minutes == 0 ? "取消释放" : $"释放 {minutes} 分钟";
            return (Control)button;
        }).ToArray());
    }

    private static FlowLayoutPanel Card(string title)
    {
        var card = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = Style.Card,
            Padding = new Padding(16, 12, 16, 14), Margin = new Padding(0, 0, 0, 10)
        };
        card.Controls.Add(Style.Label(title, 11, true));
        card.ControlAdded += (_, e) =>
        {
            if (e.Control == null) return;
            e.Control.Dock = DockStyle.None;
            e.Control.Margin = new Padding(3, 2, 3, 2);
        };
        return card;
    }

    private static FlowLayoutPanel Page()
    {
        var page = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, AutoScroll = true, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, Padding = new Padding(14, 0, 14, 10), BackColor = Style.Bg
        };
        Eclipse.DarkScroll(page);
        page.ClientSizeChanged += (_, _) => FitCards(page);
        page.VisibleChanged += (_, _) => FitCards(page);
        return page;
    }

    private static void FitCards(FlowLayoutPanel page)
    {
        if (!page.Visible || page.ClientSize.Width <= page.Padding.Horizontal) return;
        int width = page.ClientSize.Width - page.Padding.Horizontal;
        page.SuspendLayout();
        // The quick overview also hosts a standalone back button.
        foreach (var card in page.Controls.OfType<FlowLayoutPanel>())
        {
            card.SuspendLayout();
            card.MinimumSize = new Size(width, 0);
            int inside = width - card.Padding.Horizontal;
            foreach (Control child in card.Controls)
            {
                int available = Math.Max(1, inside - child.Margin.Horizontal);
                // Keep explicit plot and grid heights when constraining wrapping text.
                int height = child.AutoSize ? 0 : child.MinimumSize.Height;
                child.MaximumSize = new Size(available, height);
                if (child is FlowLayoutPanel row)
                {
                    var caption = row.Controls[0];
                    // At narrow widths keep each group of actions together below its label.
                    bool stacked = available < caption.MinimumSize.Width * 4 && row.Controls.Count > 2;
                    row.SetFlowBreak(caption, stacked);
                    int space = stacked ? available : available - caption.Width - caption.Margin.Horizontal;
                    var buttons = row.Controls.OfType<Button>().ToArray();
                    if (buttons.Length >= 3)
                    {
                        int groupWidth = Math.Min(space, caption.MinimumSize.Width * 7 / 2);
                        foreach (var button in buttons)
                        {
                            int cellWidth = Math.Max(1, groupWidth / buttons.Length - button.Margin.Horizontal);
                            button.MinimumSize = new Size(cellWidth, button.MinimumSize.Height);
                            button.MaximumSize = new Size(cellWidth, 0);
                        }
                    }
                    foreach (Control part in row.Controls)
                    {
                        if (part != caption && part is Label or FlowLayoutPanel)
                            part.MaximumSize = new Size(Math.Max(1, space - part.Margin.Horizontal), 0);
                    }
                }
                else if (child is Panel or HistoryGraph) child.Width = available;
            }
            card.ResumeLayout();
        }
        page.ResumeLayout();
        // AutoScroll can otherwise keep the previous horizontal extent after shrinking.
        page.PerformLayout();
    }

    private FlowLayoutPanel Row(string title, params Control[] controls)
    {
        var row = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true, BackColor = Style.Card
        };
        var caption = Style.Label(title, 10, false, Style.Dim);
        caption.MinimumSize = new Size(_quick ? 112 : 150, 0);
        caption.Margin = new Padding(2, 9, 6, 7);
        row.Controls.Add(caption);
        foreach (Control control in controls)
        {
            control.Margin = control is Label or TextBox ? new Padding(3, 9, 3, 7) : new Padding(3, 2, 3, 2);
            row.Controls.Add(control);
        }
        return row;
    }

    private Control SettingToggle(string title, string path, string patchName)
    {
        bool initial = GetBool(path, false);
        var toggle = new CheckBox
        {
            Text = initial ? "已开启" : "已关闭", Checked = initial, AutoSize = true,
            ForeColor = Style.Fg, BackColor = Color.Transparent, Padding = new Padding(4),
            Margin = new Padding(4)
        };
        toggle.AutoSize = false;
        toggle.Size = new Size(90, 44);
        toggle.TextAlign = ContentAlignment.MiddleCenter;
        toggle.Appearance = Appearance.Button;
        Eclipse.ButtonStyle(toggle);
        toggle.FlatAppearance.CheckedBackColor = Eclipse.Hover;
        toggle.Click += async (_, _) =>
        {
            bool requested = toggle.Checked;
            toggle.Enabled = false;
            string? error = await PilotState.Send(new Dictionary<string, object> { [patchName] = requested });
            if (toggle.IsDisposed) return;
            toggle.Checked = error == null ? requested : !requested;
            toggle.Text = toggle.Checked ? "已开启" : "已关闭";
            toggle.Enabled = true;
            if (error != null) MessageBox.Show(this, error, "ROGX Pilot");
        };
        return Row(title, toggle);
    }

    private Button TierButton() => Style.Button("应用档位", ApplyManualTier);
    private void ApplyManualTier() => Style.Send(new { Enabled = true, Mode = "manual", ManualTier = _tier.SelectedItem?.ToString() ?? "Work" });
    private int ChargeLimitValue() => _charge.SelectedIndex <= 0 ? 0 : _charge.SelectedIndex + 59;
    private int RefreshRateValue() => _refresh.SelectedIndex switch { 1 => 60, 2 => 180, _ => 0 };
    private static void SendBoost(int minutes) => Style.Send(new { BoostMinutes = minutes });

    private void SelectScene(string scene)
    {
        _scene.SelectedItem = scene;
        RefreshSceneCaption();
        SelectPage(2);
    }

    private void SaveSceneBias()
    {
        string scene = _scene.SelectedItem?.ToString() ?? Scenes[0];
        Style.Send(new { Scene = scene, SceneBias = (int)_sceneBias.Value });
    }

    private void RefreshSceneCaption()
    {
        string scene = _scene.SelectedItem?.ToString() ?? Scenes[0];
        foreach (var pair in _sceneButtons) Eclipse.Select(pair.Value, pair.Key == scene);
        string biasPath = "Options.SceneBiases." + scene;
        _sceneCaption.Text = $"{SceneTitle(scene)} · 保存值 {PilotState.Get(biasPath, "0")}";
    }

    private void LoadSelectedSceneBias()
    {
        string scene = _scene.SelectedItem?.ToString() ?? Scenes[0];
        _sceneBias.Value = Clamp(GetInt("Options.SceneBiases." + scene, 0), -2, 2);
    }

    private void SendFeedback(string category)
    {
        string app = PilotState.Get("AppId", "");
        if (!IsAppId(app)) { MessageBox.Show("当前没有可用的本地 AppId。", "ROGX Pilot"); return; }
        Style.Send(new { Feedback = category, AppId = app });
    }

    private void SendPlacement(bool allow)
    {
        string app = _appId.Text.Trim();
        if (!IsAppId(app)) { MessageBox.Show("AppId 需为 32 位十六进制本地哈希。", "ROGX Pilot"); return; }
        Style.Send(new { PlacementApp = app, AllowPlacement = allow });
    }

    private static bool IsAppId(string value) =>
        value.Length == 32 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private void StateChanged()
    {
        if (IsDisposed || !IsHandleCreated) return;
        if (InvokeRequired) BeginInvoke((Action)RefreshLiveState);
        else RefreshLiveState();
    }

    private void RefreshLiveState()
    {
        if (IsDisposed) return;
        string Get(string path, string fallback = "—") => PilotState.Get(path, fallback);
        string Num(string path, string unit, string format = "0.0")
        {
            JsonNode? node = Node(path);
            return double.TryParse(node?.ToString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double number) && double.IsFinite(number)
                ? $"{number.ToString(format, System.Globalization.CultureInfo.CurrentCulture)} {unit}" : "—";
        }

        Set("Connection", Get("UpdatedAt", "等待守护进程" ) == "等待守护进程" ? "等待状态" : "守护进程在线", Style.Fg);
        string stamp = DateTime.TryParse(Get("UpdatedAt"), out var time) ? time.ToString("HH:mm:ss") : "等待快照";
        string co = Node("AppliedCoreOffsets") is JsonArray { Count: 16 } ? "逐核 × 16" : Get("AppliedCo", "未知");
        Set("Updated", stamp == "等待快照" ? stamp : $"更新于 {stamp}", Style.Dim);
        Set("Decision", Get("Decision", "等待守护进程状态") + " · " + Get("Category", "未分类"), Style.Fg);
        string mode = Get("Options.Mode", "auto");
        bool enabled = GetBool("Options.Enabled", true);
        Set("Mode", !enabled ? "暂停（控制已禁用）" : mode == "manual" ? "手动档" : "自动控制", enabled ? Style.Fg : Color.FromArgb(255, 191, 112));
        int bias = GetInt("Options.Bias", int.MinValue);
        foreach (var pair in _biasButtons) Eclipse.Select(pair.Value, pair.Key == bias);
        Set("ControlMode", $"{(!enabled ? "暂停" : mode == "manual" ? "手动" : "自动")} · 当前{TierName(Get("LoadTier"))} · 手动预设{TierName(Get("Options.ManualTier"))} · 偏置 {Get("Options.Bias")}");
        string scene = Get("ActiveScenario", "等待场景");
        Set("Scenario", Scenes.Contains(scene) ? SceneTitle(scene) : Get("ActiveScenarioLabel", scene));
        string owner = Get("OwnerMode", "控制权未知") switch
        {
            "DaemonOwned" => "守护进程管理", var other => other
        };
        Set("Owner", owner + (GetBool("ProfileAccepted", false) ? " · 配置已接受" : " · 未确认写入"));
        Set("Tier", TierName(Get("LoadTier", "未知")));
        Set("Profile", $"PPT {Get("AppliedPpt", "未应用")} · EPP {Get("TargetEpp")} · CO {co} · {Get("AppliedCoStatus", "无状态")}");
        Set("Input", $"{Get("InputKind", "未知输入")} · 空闲 {Get("IdleMs", "—")} ms · 前台 {Get("AppId", "未知应用")}");
        string power = Get("PowerSource", "未知") switch { "BAT" => "电池", "PD" => "USB-C PD", "AC" => "交流电源", var x => x };
        string lid = Node("LidOpen") == null ? "—" : GetBool("LidOpen", false) ? "开盖" : "合盖";
        string battery = Node("BatteryPercent") == null ? "—" : Get("BatteryPercent") + "%";
        Set("Battery", $"{power} · {battery} · {lid}");
        Set("WholePower", Get("PowerSource") switch { "BAT" => Num("Energy.Watts", "W"), "PD" or "AC" => "外接供电", _ => "—" });
        Set("Forecast", Num("MinutesLeft", "分钟", "0") + (GetInt("Options.TargetMinutes", 0) == 0 ? " · 未设目标" : " · 目标 " + Get("Options.TargetMinutes") + " 分钟"));
        Set("BatteryEnergy", $"{Num("Energy.RemainingWh", "Wh")} / {Num("Energy.FullWh", "Wh")} · 充电 {Num("Energy.ChargeWatts", "W")}");
        Set("CpuPower", Num("Sensors.CoreWatts", "W"));
        Set("PackagePower", Num("Sensors.PackageWatts", "W") + "（FAST PPT，非独立 SoC 功率）");
        Set("SocPower", "未知（快照没有独立 SoC 功率传感器）", Style.Dim);
        Set("GpuPower", "未知（快照没有 GPU 功率传感器）", Style.Dim);
        Set("GpuLoad", $"3D {Get("GpuBusyPercent")}% · 计算 {Get("ComputeBusyPercent")}% · 视频 {Get("VideoBusyPercent")}% · GFX {Num("Sensors.GfxMHz", "MHz", "0")}");
        Set("Temperature", $"CPU {Get("CpuTempC", "未知")}°C · APU {Num("Sensors.Temp", "°C")} · 风扇 CPU {Get("CpuFanRpm100")} · GPU {Get("GpuFanRpm100")}");
        Set("FrameStatus", DescribeObject(Node("Diagnostics.Frames"), "帧采集未启用或状态不可用"));
        Set("FrameDecision", DescribeObject(Node("Diagnostics.Efficiency"), "暂无帧时间控制决策"));
        Set("Boost", GetBoostText());
        Set("Wake", Get("WakeSource", "当前快照没有唤醒来源"));
        Set("App", $"{Get("AppId", "无前台应用")} · 分类 {Get("Category", "unknown")} · {Get("InputKind", "无输入类型")}");
        Set("Activity", $"关键后台 {Get("Diagnostics.BackgroundCritical", "未知")} · 全屏 {Get("Diagnostics.Fullscreen", "未知")} · 空闲 {Get("IdleMs", "未知")} ms");
        Set("Placement", $"全局 {BoolText(GetBool("Options.SoftPlacement", false))} · 授权应用 {CountArrayOrObject(Node("Options.PlacementApps"))}");
        Set("Background", $"关键后台保护 {Get("Diagnostics.BackgroundCritical", "未知")} · 后台节能 {BoolText(GetBool("Options.EcoBackground", false))}");
        Set("Foreground", $"{Get("Category", "unknown")} · 全屏 {Get("Diagnostics.Fullscreen", "未知")} · AppId {Get("AppId", "无")}");
        Set("HistorySummary", HistorySummaryText());
        Set("CoStatus", $"CO {co} · {Get("AppliedCoStatus", "无状态")}");
        Set("Telemetry", Get("Telemetry", "固件遥测暂不可用"));
        Set("Ccd", DescribeObject(Node("Diagnostics.CoreProfile"), "双 CCD 画像暂无"));
        Set("Thermal", $"保护 {Get("Diagnostics.ThermalHold", "未知")} · 温度 {Get("CpuTempC", "未知")}°C · 平板模式 {Get("TabletMode", "未知")}");
        Set("Blocked", DescribeObject(Node("Diagnostics.Blocked"), "无阻止诊断"));
        Set("Services", DescribeObject(Node("AcServices"), "Armoury Crate 服务状态不可用"));
        Set("Action", Get("LastAction", "暂无最近操作"));
        Set("Learning", $"学习 {BoolText(GetBool("Options.Learn", false))} · 自适应帧率 {BoolText(GetBool("Options.AdaptiveFrames", false))} · 后台节能 {BoolText(GetBool("Options.EcoBackground", false))}");
        Set("HistoryRange", HistoryRangeText());
        Set("Efficiency", DescribeObject(Node("Diagnostics.Efficiency"), "暂无个性化能效样本"));
        Set("Endurance", DescribeObject(Node("Diagnostics.Endurance"), "暂无续航模型状态"));
        string charge = Node("Diagnostics.ChargeLimit") == null ? "未知" : Get("Diagnostics.ChargeLimit") + "%";
        string limit = Get("Options.ChargeLimit") switch { "0" => "自动", "—" => "—", var n => n + "%" };
        Set("ChargeStatus", $"实际 {charge} · 设置 {limit}");
        RefreshSceneCaption();
        if (!_quick && _selectedPage == 4)
        {
            RefreshCoreGrid();
            _historyGraph.SetHistory(Node("History"));
        }
        Set("Footer", $"{owner}    ·    轮询间隔 {Get("PollMs")} ms", Style.Dim);
        _orbitDisc?.Invalidate();
    }

    private void Set(string key, string text, Color? color = null)
    {
        foreach (var item in _readings)
        {
            if (item.Key != key || item.View.IsDisposed) continue;
            item.View.Text = text;
            item.View.AccessibleDescription = text;
            _quickTips.SetToolTip(item.View, text);
            if (color.HasValue) item.View.ForeColor = color.Value;
        }
        if (_live.TryGetValue(key, out var label) && !label.IsDisposed)
        {
            label.Text = text;
            label.AccessibleDescription = text;
            _quickTips.SetToolTip(label, text);
            if (color.HasValue) label.ForeColor = color.Value;
        }
    }

    private static JsonNode? Node(string path)
    {
        JsonNode? node = PilotState.Data;
        foreach (string part in path.Split('.'))
            node = node is JsonObject obj && obj.TryGetPropertyValue(part, out JsonNode? value) ? value : null;
        return node;
    }

    private static int GetInt(string path, int fallback)
    {
        JsonNode? node = Node(path);
        return node is JsonValue value && value.TryGetValue<int>(out int number) ? number : fallback;
    }

    private static bool GetBool(string path, bool fallback)
    {
        JsonNode? node = Node(path);
        return node is JsonValue value && value.TryGetValue<bool>(out bool result) ? result : fallback;
    }

    private static string DescribeObject(JsonNode? node, string fallback)
    {
        if (node is null) return fallback;
        if (node is JsonValue scalar) return scalar.ToString();
        if (node is JsonArray array) return array.Count == 0 ? "0 条" : $"{array.Count} 项 · " + string.Join(" · ", array.Take(4).Select(Compact));
        if (node is JsonObject obj) return obj.Count == 0 ? "暂无项目" : string.Join(" · ", obj.Take(5).Select(pair => pair.Key + " " + Compact(pair.Value)));
        return fallback;
    }

    private static string Compact(JsonNode? value)
    {
        if (value is null) return "—";
        if (value is JsonValue) return value.ToString();
        if (value is JsonArray array) return $"{array.Count} 项";
        return "…";
    }

    private string GetBoostText()
    {
        JsonNode? node = Node("Options.BoostUntilUtc");
        if (node is null || !DateTime.TryParse(node.ToString(), out DateTime end)) return "未启用";
        TimeSpan left = end.ToLocalTime() - DateTime.Now;
        return left <= TimeSpan.Zero ? "已到期" : $"进行中 · 约 {Math.Ceiling(left.TotalMinutes):0} 分钟后结束";
    }

    private string HistorySummaryText()
    {
        JsonNode? history = Node("History");
        int count = history is JsonArray array ? array.Count : 0;
        if (count == 0) return "暂无电池历史样本";
        JsonNode? latest = (history as JsonArray)?[^1];
        return $"{count}/60 条 · 最近 {Compact(latest?["Watts"])} W · 剩余 {Compact(latest?["RemainingWh"])} Wh";
    }

    private string HistoryRangeText()
    {
        if (Node("History") is not JsonArray history || history.Count == 0) return "暂无历史区间";
        return $"{history.Count} 个电池快照 · 首个 {Compact(history[0]?["SampledUtc"])} · 最近 {Compact(history[^1]?["SampledUtc"])}";
    }

    private static string CountArrayOrObject(JsonNode? node) => node switch
    {
        JsonArray array => array.Count + " 个",
        JsonObject obj => obj.Count + " 个",
        _ => "0 个"
    };

    private static string BoolText(bool value) => value ? "开启" : "关闭";
    private static decimal Clamp(int value, int minimum, int maximum) => Math.Clamp(value, minimum, maximum);
    private static string TierName(string tier) => tier switch
    {
        "Idle" => "空闲", "Light" => "轻载", "Work" => "办公", "Compute" => "计算", "Graphics" => "图形", _ => tier
    };
    private static string SourceLabel(string source) => source switch { "AC" => "交流", "PD" => "USB-C PD", _ => "电池" };
    private static string LidLabel(string lid) => lid == "Open" ? "开盖" : "合盖";
    private static string SceneTitle(string scene) =>
        $"{(scene.StartsWith("Home_", StringComparison.Ordinal) ? "在家" : "离家")} · {SourceLabel(scene.Split('_')[1])} · {LidLabel(scene.Split('_')[2])}";

    private void RefreshCoreGrid()
    {
        if (_coreGrid.Columns.Count == 0)
        {
            _coreGrid.Columns.Add("Core", "核心");
            _coreGrid.Columns.Add("Co", "CO 偏移");
            _coreGrid.Columns.Add("Cc6", "CC6 驻留");
            _coreGrid.Columns.Add("Power", "核心功率");
            _coreGrid.Columns.Add("Profile", "画像状态");
        }
        int first = Math.Max(0, _coreGrid.FirstDisplayedScrollingRowIndex);
        _coreGrid.Rows.Clear();
        JsonArray? offsets = Node("AppliedCoreOffsets") as JsonArray;
        JsonArray? cc6 = Node("Sensors.CoreCc6") as JsonArray;
        JsonArray? power = Node("Sensors.CorePower") as JsonArray;
        JsonArray? scores = Node("Diagnostics.CoreProfile.Cores") as JsonArray;
        int count = Math.Max(offsets?.Count ?? 0, Math.Max(cc6?.Count ?? 0, power?.Count ?? 0));
        for (int i = 0; i < count; i++)
        {
            string score = scores is not null && i < scores.Count ? $"CCD{scores[i]?["Ccd"]} · {(scores[i]?["Stable"]?.GetValue<bool>() == true ? "候选" : "排除")}" : "—";
            _coreGrid.Rows.Add($"C{i:00}", ValueAt(offsets, i, "未知"), ValueAt(cc6, i, "未知") + "%", ValueAt(power, i, "未知") + " W", score);
        }
        if (first > 0 && first < count) _coreGrid.FirstDisplayedScrollingRowIndex = first;
        if (count == 0) _coreGrid.Rows.Add("—", "CO 未提供", "CC6 未提供", "功率未提供", "等待传感器");
    }

    private static string ValueAt(JsonArray? values, int index, string fallback) =>
        values is not null && index >= 0 && index < values.Count && values[index] is not null ? values[index]!.ToString() : fallback;

    internal static string SummarizeForWidget(JsonNode? node) =>
        node is JsonArray history && history.Count > 0 ? $"{history.Count}/60 条电池快照" : "暂无电池历史";

    private sealed class OrbitSymbolButton : ActionButton
    {
        private readonly OrbitGlyph _glyph;
        internal bool Selected { get; set; }
        internal OrbitSymbolButton(OrbitGlyph glyph, string label)
        {
            _glyph = glyph;
            AccessibleName = label;
            TabStop = true;
            BackColor = Color.Black;
            FlatAppearance.MouseOverBackColor = Eclipse.Hover;
            FlatAppearance.MouseDownBackColor = Eclipse.Line;
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            float side = Math.Min(LogicalToDeviceUnits(24), Math.Min(ClientSize.Width, ClientSize.Height) * .46f);
            var bounds = new RectangleF((ClientSize.Width - side) / 2f, (ClientSize.Height - side) / 2f, side, side);
            OrbitArt.Draw(e.Graphics, _glyph, bounds, Selected ? Style.Fg : Style.Dim);
            if (Selected) OrbitArt.Dot(e.Graphics, new PointF(ClientSize.Width / 2f, ClientSize.Height - LogicalToDeviceUnits(5)), LogicalToDeviceUnits(2), Style.Fg);
        }
    }

    private sealed class OrbitDiscView : Control
    {
        private Func<float?> _battery = () => null;
        private Func<float?> _watts = () => null;
        internal OrbitDiscView() { DoubleBuffered = true; BackColor = Color.Black; TabStop = true; }
        internal void SetReadings(Func<float?> battery, Func<float?> watts) { _battery = battery; _watts = watts; }
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            float side = Math.Min(ClientSize.Width, ClientSize.Height) - LogicalToDeviceUnits(10);
            var bounds = new RectangleF((ClientSize.Width - side) / 2f, (ClientSize.Height - side) / 2f, side, side);
            OrbitArt.Disc(e.Graphics, bounds, _battery(), _watts());
            if (Focused && ShowFocusCues) OrbitArt.FocusArc(e.Graphics, RectangleF.Inflate(bounds, LogicalToDeviceUnits(6), LogicalToDeviceUnits(6)), Style.Fg);
        }
        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode is Keys.Enter or Keys.Space) { OnClick(EventArgs.Empty); e.Handled = true; }
        }
        protected override void OnEnter(EventArgs e) { base.OnEnter(e); Invalidate(); }
        protected override void OnLeave(EventArgs e) { base.OnLeave(e); Invalidate(); }
    }

    private sealed class HistoryGraph : Control
    {
        private readonly List<double> _values = new();
        public HistoryGraph()
        {
            DoubleBuffered = true;
            BackColor = Style.Card;
            ForeColor = Style.Dim;
            MinimumSize = new Size(0, 176);
        }

        public void SetHistory(JsonNode? history)
        {
            _values.Clear();
            if (history is JsonArray array)
                foreach (JsonNode? sample in array)
                    if (double.TryParse(sample?["Watts"]?.ToString(), System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out double watts) && double.IsFinite(watts) && watts >= 0)
                        _values.Add(watts);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            int gutter = TextRenderer.MeasureText("999.9 W", Font).Width;
            int spacing = Font.Height;
            Rectangle plot = new(gutter, spacing, Math.Max(1, Width - gutter - spacing), Math.Max(1, Height - 3 * spacing));
            using var gridPen = new Pen(Eclipse.Line);
            using var textBrush = new SolidBrush(Style.Dim);
            for (int i = 0; i <= 3; i++)
            {
                int y = plot.Top + i * plot.Height / 3;
                e.Graphics.DrawLine(gridPen, plot.Left, y, plot.Right, y);
            }
            if (_values.Count < 2)
            {
                e.Graphics.DrawString("等待有效的整机电池放电历史", Font, textBrush, plot.Left + 8, plot.Top + plot.Height / 2 - Font.Height / 2);
                return;
            }
            double maximum = Math.Max(1, _values.Max() * 1.15);
            PointF[] points = _values.Select((value, index) => new PointF(
                plot.Left + index * plot.Width / (float)(_values.Count - 1),
                plot.Bottom - (float)(value / maximum * plot.Height))).ToArray();
            using var linePen = new Pen(Style.Fg, 2.4F);
            e.Graphics.DrawLines(linePen, points);
            e.Graphics.DrawString($"{maximum:0.#} W", Font, textBrush, 6, plot.Top - 2);
            e.Graphics.DrawString($"0 W", Font, textBrush, 6, plot.Bottom - Font.Height);
            e.Graphics.DrawString($"{_values.Count} 个时间顺序样本", Font, textBrush, plot.Left, plot.Bottom + 7);
        }
    }
}
