using System.Drawing.Drawing2D;
using System.Text.Json.Nodes;

namespace RogxPowerDaemon;

internal sealed class CenterForm : Form
{
    private sealed class ChoiceButton : Button
    {
        private int _selected = -1;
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
                Text = SelectedItem + "   ▾";
                SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public ChoiceButton()
        {
            Height = 35;
            BackColor = Style.Bg;
            ForeColor = Style.Fg;
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderColor = Color.FromArgb(62, 72, 88);
            Click += (_, _) =>
            {
                var menu = new ContextMenuStrip();
                foreach (var item in Items)
                {
                    var entry = new ToolStripMenuItem(item.ToString()) { Checked = Equals(item, SelectedItem) };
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
    private readonly TabControl _tabs = new() { Dock = DockStyle.Fill, Appearance = TabAppearance.Normal, Padding = new Point(14, 7) };
    private readonly Dictionary<string, Label> _live = new(StringComparer.Ordinal);
    private readonly List<(string Key, Label View)> _readings = new();
    private readonly ChoiceButton _tier = new() { Width = 135 };
    private readonly NumericUpDown _bias = Number(-2, 2, 1, 0);
    private readonly NumericUpDown _minutes = Number(0, 720, 5, 0);
    private readonly ChoiceButton _charge = new() { Width = 145 };
    private readonly ChoiceButton _refresh = new() { Width = 120 };
    private readonly NumericUpDown _fps = Number(30, 180, 5, 60);
    private readonly NumericUpDown _sceneBias = Number(-2, 2, 1, 0);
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
        GridColor = Color.FromArgb(48, 57, 70), SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        MultiSelect = false, EnableHeadersVisualStyles = false
    };

    public CenterForm(bool quick = false)
    {
        _quick = quick;
        Text = quick ? "ROGX Pilot · 快捷面板" : "ROGX Pilot · 控制中心";
        BackColor = Style.Bg;
        ForeColor = Style.Fg;
        Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        MinimumSize = quick ? new Size(600, 480) : new Size(730, 530);
        Size = quick ? new Size(756, 700) : new Size(1040, 790);
        StartPosition = FormStartPosition.CenterScreen;

        _coreGrid.DefaultCellStyle.BackColor = Style.Card;
        _coreGrid.DefaultCellStyle.ForeColor = Style.Fg;
        _coreGrid.ColumnHeadersDefaultCellStyle.BackColor = Style.Bg;
        _coreGrid.ColumnHeadersDefaultCellStyle.ForeColor = Style.Dim;
        _coreGrid.DefaultCellStyle.SelectionBackColor = Color.FromArgb(50, 55, 61);
        ReadInitialOptions();
        BuildInterface();
        _tabs.SelectedIndexChanged += (_, _) => RefreshLiveState();
        RefreshLiveState();
        PilotState.Changed += StateChanged;
        FormClosed += (_, _) => PilotState.Changed -= StateChanged;
    }

    private void ReadInitialOptions()
    {
        foreach (string tier in Tiers) _tier.Items.Add(tier);
        string initialTier = PilotState.Get("Options.ManualTier", "Work");
        _tier.SelectedItem = _tier.Items.Contains(initialTier) ? initialTier : "Work";
        _bias.Value = Clamp(GetInt("Options.Bias", 0), -2, 2);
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

    private void BuildInterface()
    {
        var header = new Panel
        {
            Dock = DockStyle.Top, Height = 106, BackColor = Color.FromArgb(23, 28, 37),
            Padding = new Padding(24, 12, 22, 10)
        };
        var heading = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, BackColor = Color.Transparent,
            Margin = Padding.Empty
        };
        heading.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        heading.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        heading.Controls.Add(Style.Label("ROGX Pilot", 20, true, Style.Blue), 0, 0);
        heading.Controls.Add(Style.Label(_quick ? "快捷面板" : "电源控制中心", 9, false, Style.Dim), 0, 1);
        var connection = Style.Label("等待状态", 9, true, Style.Dim);
        _live["Connection"] = connection;
        heading.Controls.Add(connection, 1, 0);
        var updated = Style.Label("", 9, false, Style.Dim);
        _live["Updated"] = updated;
        heading.Controls.Add(updated, 1, 1);
        header.Controls.Add(heading);

        var footer = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 40, BackColor = Color.FromArgb(23, 28, 37), Padding = new Padding(18, 5, 18, 4) };
        var footerText = Style.Label("—", 9, false, Style.Dim);
        _live["Footer"] = footerText;
        footer.Controls.Add(footerText);

        Controls.Add(_tabs);
        Controls.Add(footer);
        Controls.Add(header);
        _tabs.BringToFront();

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
        var page = new TabPage(title) { BackColor = Style.Bg, Padding = new Padding(14, 12, 14, 12) };
        content.Dock = DockStyle.Fill;
        page.Controls.Add(content);
        _tabs.TabPages.Add(page);
    }

    private Control BuildOverview()
    {
        var page = Page();
        var state = Card("运行状态", 470);
        AddLive(state, "Decision", "当前策略");
        AddLive(state, "Mode", "控制模式");
        AddLive(state, "Scenario", "活动场景");
        AddLive(state, "Owner", "功耗控制权");
        AddLive(state, "Tier", "当前负载档");
        AddLive(state, "Profile", "已应用配置");
        AddLive(state, "Input", "前台输入");
        AddLive(state, "Battery", "电池与供电");
        page.Controls.Add(state);

        var energy = Card("整机与处理器遥测", 470);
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

        var frames = Card("帧时间与短时性能", 470);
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
        var operation = Card("离电开盖 · 调档与偏好", 720);
        AddLive(operation, "ControlMode", "当前设置");
        operation.Controls.Add(Row("自动控制", Style.Button("自动模式", () => Style.Send(new { Enabled = true, Mode = "auto" }))));
        operation.Controls.Add(Row("手动档位", _tier, TierButton()));
        operation.Controls.Add(Row("暂停", Style.Button("暂停控制", () => Style.Send(new { Enabled = false }))));
        var biasChoices = new FlowLayoutPanel { AutoSize = true, WrapContents = true, BackColor = Color.Transparent };
        foreach (var (label, value) in new[] { ("续航优先", -2), ("省电", -1), ("均衡", 0), ("响应", 1), ("性能优先", 2) })
            biasChoices.Controls.Add(Style.Button(label, () => { _bias.Value = value; Style.Send(new { Bias = value }); }));
        operation.Controls.Add(Row("全局偏置", biasChoices));
        page.Controls.Add(operation);

        var endurance = Card("续航与充电", 720);
        AddLive(endurance, "ChargeStatus", "当前充电上限");
        endurance.Controls.Add(Row("目标使用时长", _minutes, Style.Label("分钟", 9, false, Style.Dim),
            Style.Button("保存目标", () => Style.Send(new { TargetMinutes = (int)_minutes.Value }))));
        endurance.Controls.Add(Row("电池充电上限", _charge, Style.Label("0 为自动，或 60–100%", 9, false, Style.Dim),
            Style.Button("保存上限", () => Style.Send(new { ChargeLimit = ChargeLimitValue() }))));
        endurance.Controls.Add(Style.Label("充电策略由守护进程按当前供电场景执行。", 9, false, Style.Dim));
        page.Controls.Add(endurance);

        var display = Card("刷新率与帧时间", 720);
        display.Controls.Add(Row("屏幕刷新率", _refresh, Style.Label("0 为自动", 9, false, Style.Dim),
            Style.Button("保存刷新率", () => Style.Send(new { RefreshHz = RefreshRateValue() }))));
        display.Controls.Add(Row("目标帧率", _fps, Style.Label("FPS", 9, false, Style.Dim),
            Style.Button("保存帧率", () => Style.Send(new { TargetFps = (int)_fps.Value }))));
        display.Controls.Add(SettingToggle("自适应帧率", "Options.AdaptiveFrames", "AdaptiveFrames"));
        display.Controls.Add(SettingToggle("后台节能", "Options.EcoBackground", "EcoBackground"));
        display.Controls.Add(SettingToggle("个性化学习", "Options.Learn", "Learn"));
        AddLive(display, "FrameStatus", "当前帧源");
        page.Controls.Add(display);

        var boost = Card("限时性能释放", 720);
        AddLive(boost, "Boost", "释放状态");
        boost.Controls.Add(Row("快速操作", Style.Button("5 分钟", () => SendBoost(5)),
            Style.Button("15 分钟", () => SendBoost(15)), Style.Button("30 分钟", () => SendBoost(30)),
            Style.Button("60 分钟", () => SendBoost(60)), Style.Button("取消释放", () => SendBoost(0))));
        page.Controls.Add(boost);
        return page;
    }

    private Control BuildQuickControls()
    {
        var page = Page();
        var mode = Card("离电开盖 · 调档与偏好", 670);
        AddLive(mode, "ControlMode", "当前设置");
        mode.Controls.Add(Row("自动", Style.Button("恢复自动控制", () => Style.Send(new { Enabled = true, Mode = "auto" }))));
        mode.Controls.Add(Row("手动", _tier, TierButton()));
        mode.Controls.Add(Row("暂停", Style.Button("暂停控制", () => Style.Send(new { Enabled = false }))));
        mode.Controls.Add(Row("偏置", Style.Button("续航优先", () => SetBias(-2)), Style.Button("均衡", () => SetBias(0)), Style.Button("性能优先", () => SetBias(2))));
        page.Controls.Add(mode);

        var timed = Card("限时释放", 670);
        AddLive(timed, "Boost", "当前状态");
        timed.Controls.Add(Row("快捷时长", Style.Button("5 分钟", () => SendBoost(5)),
            Style.Button("15 分钟", () => SendBoost(15)), Style.Button("30 分钟", () => SendBoost(30)),
            Style.Button("60 分钟", () => SendBoost(60)), Style.Button("取消", () => SendBoost(0))));
        timed.Controls.Add(Row("目标时长", _minutes, Style.Label("分钟", 9, false, Style.Dim),
            Style.Button("保存", () => Style.Send(new { TargetMinutes = (int)_minutes.Value }))));
        timed.Controls.Add(Row("充电上限", _charge, Style.Label("0 自动 / 60–100%", 9, false, Style.Dim),
            Style.Button("保存", () => Style.Send(new { ChargeLimit = ChargeLimitValue() }))));
        timed.Controls.Add(Row("刷新率", _refresh, Style.Button("保存", () => Style.Send(new { RefreshHz = RefreshRateValue() }))));
        timed.Controls.Add(Row("目标帧率", _fps, Style.Button("保存", () => Style.Send(new { TargetFps = (int)_fps.Value }))));
        page.Controls.Add(timed);

        var system = Card("当前设备状态", 670);
        AddLive(system, "Decision", "决策");
        AddLive(system, "Battery", "电池");
        AddLive(system, "WholePower", "整机放电");
        AddLive(system, "CpuPower", "CPU 核心功率");
        AddLive(system, "PackagePower", "APU 整包 FAST PPT");
        AddLive(system, "Temperature", "温度与风扇");
        page.Controls.Add(system);
        return page;
    }

    private Control BuildScenes()
    {
        var page = Page();
        var active = Card("场景偏置", 820);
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
            var group = Card(homeAway == "Home" ? "在家 · 六种供电与开合场景" : "离家 · 六种供电与开合场景", 820);
            var grid = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3, RowCount = 2, Padding = new Padding(2) };
            for (int i = 0; i < 3; i++) grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.333F));
            for (int row = 0; row < 2; row++) grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            foreach (string source in new[] { "AC", "PD", "BAT" })
            foreach (string lid in new[] { "Open", "Closed" })
            {
                string key = $"{homeAway}_{source}_{lid}";
                var cell = new Panel { Dock = DockStyle.Fill, Height = 58, Margin = new Padding(4), BackColor = Style.Card };
                var button = Style.Button($"{SourceLabel(source)} · {LidLabel(lid)}", () => SelectScene(key));
                button.Dock = DockStyle.Fill;
                cell.Controls.Add(button);
                // Arrange the three source pairs vertically in a two-column grid.
                int linear = Array.IndexOf(new[] { "AC", "PD", "BAT" }, source) * 2 + (lid == "Open" ? 0 : 1);
                grid.Controls.Add(cell, linear % 3, linear / 3);
            }
            group.Controls.Add(grid);
            page.Controls.Add(group);
        }
        return page;
    }

    private Control BuildApplications()
    {
        var page = Page();
        var current = Card("前台应用", 820);
        AddLive(current, "App", "应用身份");
        AddLive(current, "Activity", "活动状态");
        current.Controls.Add(Style.Label("应用 ID 是本地哈希值。分类反馈仅针对当前前台应用。", 9, false, Style.Dim));
        var feedback = new FlowLayoutPanel { AutoSize = true, WrapContents = true, BackColor = Color.Transparent };
        foreach (var item in new[] { ("自动判断", "auto"), ("游戏", "game"), ("视频", "video"), ("浏览器", "browser"), ("开发", "development"), ("远程", "remote"), ("办公", "office"), ("其他", "other") })
            feedback.Controls.Add(Style.Button(item.Item1, () => SendFeedback(item.Item2)));
        current.Controls.Add(Row("分类反馈", feedback));
        page.Controls.Add(current);

        var placement = Card("跨 CCD 软调度授权", 820);
        AddLive(placement, "Placement", "授权状态");
        placement.Controls.Add(Row("本地 AppId", _appId,
            Style.Button("允许软调度", () => SendPlacement(true)),
            Style.Button("撤销授权", () => SendPlacement(false))));
        placement.Controls.Add(SettingToggle("软调度总开关", "Options.SoftPlacement", "SoftPlacement"));
        placement.Controls.Add(Style.Label("授权仅适用于当前填写的 32 位本地 AppId；全局开关关闭时授权不生效。", 9, false, Style.Dim));
        page.Controls.Add(placement);

        var safety = Card("后台保护", 820);
        AddLive(safety, "Background", "关键后台任务");
        AddLive(safety, "Foreground", "前台分类与全屏");
        safety.Controls.Add(Style.Label("SSH、网络、开发与远程服务状态由守护进程判断和保护。", 9, false, Style.Dim));
        page.Controls.Add(safety);
        return page;
    }

    private Control BuildDiagnostics()
    {
        var page = Page();
        var history = Card("整机放电历史", 940);
        AddLive(history, "HistorySummary", "样本概况");
        history.Controls.Add(_historyGraph);
        page.Controls.Add(history);

        var cores = Card("逐核 CO 与休眠驻留率", 940);
        AddLive(cores, "CoStatus", "CO 应用状态");
        var gridHost = new Panel { Size = new Size(902, 330), MinimumSize = new Size(902, 330) };
        _coreGrid.Dock = DockStyle.Fill;
        gridHost.Controls.Add(_coreGrid);
        cores.Controls.Add(gridHost);
        cores.MinimumSize = new Size(940, 440);
        page.Controls.Add(cores);

        var details = Card("硬件、帧源与回退诊断", 940);
        foreach (string key in new[] { "Wake", "Telemetry", "FrameStatus", "FrameDecision", "Ccd", "Thermal", "Blocked", "Services", "Action" })
            AddLive(details, key, key switch
            {
                "Wake" => "唤醒来源", "Telemetry" => "固件遥测", "FrameStatus" => "帧时间来源",
                "FrameDecision" => "帧控制状态", "Ccd" => "CCD 与能效画像", "Thermal" => "温度保护",
                "Blocked" => "保护与阻止原因", "Services" => "Armoury Crate 服务", _ => "最近硬件操作"
            });
        page.Controls.Add(details);

        var historyDetails = Card("历史与学习记录", 940);
        AddLive(historyDetails, "Learning", "学习状态");
        AddLive(historyDetails, "HistoryRange", "历史区间");
        AddLive(historyDetails, "Efficiency", "能效样本");
        AddLive(historyDetails, "Endurance", "续航模型");
        page.Controls.Add(historyDetails);

        var rollback = Card("逐核 CO 安全操作", 940);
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
        var value = Style.Label("等待状态", 9, false, Style.Fg);
        value.MaximumSize = new Size(_quick ? 460 : 680, 0);
        _readings.Add((key, value));
        card.Controls.Add(Row(title, value));
    }

    private Panel Card(string title, int width)
    {
        var card = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Style.Card, Padding = new Padding(15, 10, 15, 12), Margin = new Padding(0, 0, 0, 12),
            MinimumSize = new Size(_quick ? 665 : Math.Max(840, width), 0)
        };
        card.Controls.Add(Style.Label(title, 11, true, Style.Blue));
        card.ControlAdded += (_, e) =>
        {
            if (e.Control == null) return;
            var child = e.Control;
            child.Dock = DockStyle.None;
            child.Margin = new Padding(2, 4, 2, 4);
            int available = card.MinimumSize.Width - 36;
            child.MaximumSize = new Size(available, 0);
            if (child is DataGridView or HistoryGraph or TableLayoutPanel)
                child.MinimumSize = new Size(available, child is DataGridView ? 330 : child.Height);
        };
        return card;
    }

    private static FlowLayoutPanel Page() => new()
    {
        Dock = DockStyle.Fill, AutoScroll = true, FlowDirection = FlowDirection.TopDown,
        WrapContents = false, Padding = new Padding(4, 4, 10, 18), BackColor = Style.Bg
    };

    private static FlowLayoutPanel Row(string title, params Control[] controls)
    {
        var row = new FlowLayoutPanel
        {
            MinimumSize = new Size(0, 28),
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true,
            FlowDirection = FlowDirection.LeftToRight, BackColor = Color.Transparent,
            Margin = new Padding(0, 3, 0, 4), Padding = new Padding(0, 1, 0, 1)
        };
        row.Controls.Add(Style.Label(title, 9, true, Style.Dim));
        foreach (Control control in controls)
        {
            control.Margin = new Padding(4, 3, 5, 3);
            row.Controls.Add(control);
        }
        return row;
    }

    private static NumericUpDown Number(int minimum, int maximum, int increment, int value) => new()
    {
        Minimum = minimum, Maximum = maximum, Increment = increment, Value = value,
        Width = 92, TextAlign = HorizontalAlignment.Right, BackColor = Color.FromArgb(24, 29, 38),
        ForeColor = Style.Fg, BorderStyle = BorderStyle.FixedSingle, ThousandsSeparator = true,
        Margin = new Padding(4)
    };

    private Control SettingToggle(string title, string path, string patchName)
    {
        bool initial = GetBool(path, false);
        var toggle = new CheckBox
        {
            Text = initial ? "已开启" : "已关闭", Checked = initial, AutoSize = true,
            ForeColor = Style.Fg, BackColor = Color.Transparent, Padding = new Padding(4),
            Margin = new Padding(4)
        };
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

    private Button TierButton()
    {
        var button = Style.Button("应用 " + _tier.SelectedItem, ApplyManualTier);
        _tier.SelectedIndexChanged += (_, _) => button.Text = "应用 " + _tier.SelectedItem;
        return button;
    }
    private void ApplyManualTier() => Style.Send(new { Enabled = true, Mode = "manual", ManualTier = _tier.SelectedItem?.ToString() ?? "Work" });
    private int ChargeLimitValue() => _charge.SelectedIndex <= 0 ? 0 : _charge.SelectedIndex + 59;
    private int RefreshRateValue() => _refresh.SelectedIndex switch { 1 => 60, 2 => 180, _ => 0 };
    private void SetBias(int value) { _bias.Value = value; Style.Send(new { Bias = value }); }
    private static void SendBoost(int minutes) => Style.Send(new { BoostMinutes = minutes });

    private void SelectScene(string scene)
    {
        _scene.SelectedItem = scene;
        RefreshSceneCaption();
        _tabs.SelectedIndex = 2;
    }

    private void SaveSceneBias()
    {
        string scene = _scene.SelectedItem?.ToString() ?? Scenes[0];
        Style.Send(new { Scene = scene, SceneBias = (int)_sceneBias.Value });
    }

    private void RefreshSceneCaption()
    {
        string scene = _scene.SelectedItem?.ToString() ?? Scenes[0];
        string biasPath = "Options.SceneBiases." + scene;
        _sceneCaption.Text = $"{SceneTitle(scene)} · 保存值 {PilotState.Get(biasPath, "0")} · 当前总偏置在运行策略页查看";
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
            return node is JsonValue value && value.TryGetValue<double>(out double number)
                ? $"{number.ToString(format, System.Globalization.CultureInfo.CurrentCulture)} {unit}" : "未知（遥测未提供）";
        }

        Set("Connection", Get("UpdatedAt", "等待守护进程" ) == "等待守护进程" ? "等待状态" : "守护进程在线", Style.Blue);
        string stamp = DateTime.TryParse(Get("UpdatedAt"), out var time) ? time.ToString("HH:mm:ss") : "等待快照";
        string co = Node("AppliedCoreOffsets") is JsonArray { Count: 16 } ? "逐核 × 16" : Get("AppliedCo", "未知");
        Set("Updated", stamp, Style.Dim);
        Set("Decision", Get("Decision", "等待守护进程状态") + " · " + Get("Category", "未分类"), Style.Fg);
        string mode = Get("Options.Mode", "auto");
        bool enabled = GetBool("Options.Enabled", true);
        Set("Mode", !enabled ? "暂停（控制已禁用）" : mode == "manual" ? "手动档" : "自动控制", enabled ? Style.Fg : Color.FromArgb(255, 191, 112));
        Set("ControlMode", $"{(!enabled ? "暂停" : mode == "manual" ? "手动" : "自动")} · 当前档 {Get("LoadTier")} · 设定 {Get("Options.ManualTier")} · 偏置 {Get("Options.Bias", "0")}");
        Set("Scenario", $"{Get("ActiveScenario", "等待场景")} · {Get("ActiveScenarioLabel", "")}");
        Set("Owner", Get("OwnerMode", "未知") + (GetBool("ProfileAccepted", false) ? " · 配置已接受" : " · 未确认写入"));
        Set("Tier", Get("LoadTier", "未知"));
        Set("Profile", $"PPT {Get("AppliedPpt", "未应用")} · EPP {Get("TargetEpp")} · CO {co} · {Get("AppliedCoStatus", "无状态")}");
        Set("Input", $"{Get("InputKind", "未知输入")} · 空闲 {Get("IdleMs", "—")} ms · 前台 {Get("AppId", "未知应用")}");
        Set("Battery", $"{(Get("PowerSource", "未知") switch { "BAT" => "电池", "PD" => "USB-C PD", "AC" => "交流电源", var x => x })} · {Get("BatteryPercent", "未知")}% · {(GetBool("LidOpen", false) ? "开盖" : "合盖")}");
        Set("WholePower", Get("PowerSource") == "BAT" ? Num("Energy.Watts", "W") : "外接供电");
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
        Set("ChargeStatus", $"实际 {Get("Diagnostics.ChargeLimit", "未知")}% · 设置 {Get("Options.ChargeLimit", "0")}（0 自动）");
        RefreshSceneCaption();
        if (!_quick && _tabs.SelectedIndex == 4)
        {
            RefreshCoreGrid();
            _historyGraph.SetHistory(Node("History"));
        }
        Set("Footer", $"快照 {stamp} · 轮询 {Get("PollMs", "—")} ms · {Get("OwnerMode", "控制权未知")}", Style.Dim);
    }

    private void Set(string key, string text, Color? color = null)
    {
        foreach (var item in _readings)
        {
            if (item.Key != key || item.View.IsDisposed) continue;
            item.View.Text = text;
            if (color.HasValue) item.View.ForeColor = color.Value;
        }
        if (_live.TryGetValue(key, out var label) && !label.IsDisposed)
        {
            label.Text = text;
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
        if (node is null || !DateTime.TryParse(node.ToString(), out DateTime end)) return "未启用 · 可选择 5 / 15 / 30 / 60 分钟";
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

    private sealed class HistoryGraph : Control
    {
        private readonly List<double> _values = new();
        public HistoryGraph()
        {
            DoubleBuffered = true;
            BackColor = Color.FromArgb(25, 30, 39);
            ForeColor = Style.Dim;
            MinimumSize = new Size(300, 150);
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
            Rectangle plot = new(52, 12, Math.Max(1, Width - 68), Math.Max(1, Height - 42));
            using var gridPen = new Pen(Color.FromArgb(54, 64, 78));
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
            using var linePen = new Pen(Style.Blue, 2.4F);
            e.Graphics.DrawLines(linePen, points);
            e.Graphics.DrawString($"{maximum:0.#} W", Font, textBrush, 6, plot.Top - 2);
            e.Graphics.DrawString($"0 W", Font, textBrush, 6, plot.Bottom - Font.Height);
            e.Graphics.DrawString($"{_values.Count} 个时间顺序样本", Font, textBrush, plot.Left, plot.Bottom + 7);
        }
    }
}
