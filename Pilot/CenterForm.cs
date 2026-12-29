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
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public object? SelectedItem
        {
            get => _selected < 0 ? null : Items[_selected];
            set => SelectedIndex = value == null ? -1 : Items.IndexOf(value);
        }
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public int SelectedIndex
        {
            get => _selected;
            set
            {
                if (_selected == value) return;
                _selected = value;
                Text = Caption(SelectedItem);
                AccessibleDescription = Text;
                SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public ChoiceButton()
        {
            Height = 44;
            Plain = true;
            AccessibleRole = AccessibleRole.ComboBox;
            Click += (_, _) =>
            {
                var menu = CreateMenu();
                menu.Closed += (_, _) => { if (IsHandleCreated) BeginInvoke((Action)menu.Dispose); else menu.Dispose(); };
                menu.Show(this, 0, Height);
            };
        }
        internal ContextMenuStrip CreateMenu()
        {
            var menu = Eclipse.Menu();
            foreach (var item in Items)
            {
                var entry = new ToolStripMenuItem(Caption(item)) { Checked = Equals(item, SelectedItem) };
                entry.Click += (_, _) => SelectedItem = item;
                menu.Items.Add(entry);
            }
            return menu;
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            float unit = Height / 44f;
            float x = Width - unit * 13, y = Height * .5f;
            using var pen = new Pen(Style.Dim, 1.4f * unit);
            e.Graphics.DrawLines(pen, new PointF[] { new(x - 3 * unit, y - unit), new(x, y + 2 * unit), new(x + 3 * unit, y - unit) });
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
    private readonly Dictionary<string, OrbitButton> _sceneButtons = new();
    private readonly Dictionary<int, OrbitButton> _biasButtons = new();
    private readonly Dictionary<string, OrbitButton> _modes = new();
    private readonly Dictionary<string, QuietSwitch> _switches = new();
    private readonly List<(Control Owner, Action<bool> Apply)> _syncActions = new();
    private FlowLayoutPanel? _clearConfirm;
    private Button? _clearAsk;
    private string? _clearingApp;
    private enum ClearTarget { Application, Power, Trail }
    private Action? _refreshTrail;
    private readonly List<(int Minutes, Button Button)> _boostButtons = new();
    private FlowLayoutPanel? _undoRow;
    private OrbitButton? _undoSetting;
    private Label? _undoLabel;
    private int _loadedBias;
    private readonly record struct EditorValues(string Tier, int Minutes, int Charge, int Refresh, int Fps);
    private EditorValues? _lastEditors;
    private OrbitButton? _undoScene;
    private FlowLayoutPanel? _rollbackConfirm;
    private Button? _rollbackAsk, _exportAsk;
    private FlowLayoutPanel? _exportConfirm;
    private int _selectedPage;
    private OrbitPanel? _quickOrbit, _overviewOrbit;
    private HistoryGraph? _overviewGraph;
    private Action? _arrangeOverview;
    private Control? _sourceDetails;
    private FlowLayoutPanel? _overviewPage, _sourcesPage;
    private OrbitButton? _sourcesBack;
    private ActionButton? _detailsButton;
    private int _returnIndex = -1;
    private bool _layoutBusy;
    internal int CurrentPage => _selectedPage;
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
    private readonly ChoiceButton _category = new() { Width = 156 };
    private static readonly string[] Categories = { "auto", "game", "video", "browser", "development", "remote", "office", "other" };
    private readonly Label _sceneCaption = Style.Label("", 9, false, Style.Dim);
    private readonly HistoryGraph _historyGraph = new() { Height = 176, Dock = DockStyle.Top, Margin = new Padding(4, 8, 4, 12) };
    private enum CoreLayout { Wide, Compact, Paired }
    private CoreLayout _coreLayout;
    private readonly DataGridView _coreGrid = new()
    {
        Dock = DockStyle.Top, Height = 330, ReadOnly = true, AllowUserToAddRows = false,
        AllowUserToDeleteRows = false, AllowUserToResizeRows = false, RowHeadersVisible = false,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, BackgroundColor = Style.Card,
        BorderStyle = BorderStyle.None, CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
        GridColor = Eclipse.Line, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        MultiSelect = false, EnableHeadersVisualStyles = false
    };

    protected override bool ShowWithoutActivation => PilotState.PreviewMode || Opacity == 0;

    internal Size InitialClientSize => _quick ? new Size(392, 418) : new Size(1072, 686);

    public CenterForm(bool quick = false)
    {
        // Keep the 96-DPI design size until all descendants exist. An early layout would
        // consume the DPI change before the programmatically built children are added.
        SuspendLayout();
        _quick = quick;
        Text = (quick ? "ROGX Pilot · 快捷面板" : "ROGX Pilot · 控制中心") +
            (PilotState.PreviewMode ? " · 本机预览" : "");
        BackColor = Style.Bg;
        ForeColor = Style.Fg;
        Font = new Font("Microsoft YaHei UI", 10F, FontStyle.Regular, GraphicsUnit.Point);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96, 96);
        MinimumSize = quick ? new Size(336, 410) : new Size(376, 450);
        ClientSize = InitialClientSize;
        StartPosition = FormStartPosition.CenterScreen;

        var icon = TrayApp.TrayIcon();
        Icon = icon;
        Disposed += (_, _) => icon.Dispose();
        Disposed += (_, _) =>
        {
            _quickTips.Dispose();
            if (_quick)
            {
                _navigation.Dispose();
                _category.Dispose();
                _coreGrid.Dispose();
                _historyGraph.Dispose();
                _sceneBias.Dispose();
                _sceneCaption.Dispose();
            }
        };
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
        _coreGrid.ScrollBars = ScrollBars.None;
        _coreGrid.DefaultCellStyle.Padding = new Padding(3, 4, 3, 4);
        _coreGrid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize;
        _coreGrid.ColumnHeadersDefaultCellStyle.WrapMode = DataGridViewTriState.False;
        _coreGrid.AllowUserToResizeColumns = false;
        _coreGrid.ClientSizeChanged += (_, _) =>
        {
            if (_coreGrid.Columns.Count == 5 && _coreLayout != CoreTableLayout()) RefreshCoreGrid();
        };
        _coreGrid.FontChanged += (_, _) =>
        {
            // DataGridView finishes recomputing row heights after its FontChanged event.
            if (_coreGrid.IsHandleCreated && _coreGrid.Columns.Count == 5)
                _coreGrid.BeginInvoke((Action)(() => { if (!_coreGrid.IsDisposed) RefreshCoreGrid(); }));
        };
        Eclipse.DarkScroll(_coreGrid);
        Disposed += (_, _) => _scene.Dispose();
        ReadInitialOptions();
        BuildInterface();
        ResumeLayout(true);
        LayoutRail();
        SelectPage(0);
        bool minimized = false;
        Resize += (_, _) =>
        {
            bool restore = minimized && WindowState != FormWindowState.Minimized;
            minimized = WindowState == FormWindowState.Minimized;
            if (restore) RefreshLiveState();
        };
        Shown += (_, _) =>
        {
            if (Opacity == 0) return;
            var area = Screen.FromControl(this).WorkingArea;
            if (Height > area.Height || Width > area.Width)
            {
                Size = new Size(Math.Min(Width, area.Width), Math.Min(Height, area.Height));
                CenterToScreen();
            }
        };
        PilotState.Changed += StateChanged;
        Disposed += (_, _) => PilotState.Changed -= StateChanged;
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        // Hiding a top-level window need not deliver MouseLeave to its children.
        if (!Visible) (_quickOrbit ?? _overviewOrbit)?.ResetInteraction();
        base.OnVisibleChanged(e);
        if (Visible) RefreshLiveState();
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        // The orbit is transient. Preserve edits in a settings page and any pending acknowledgement.
        if (_quick && _selectedPage == 0 && !PilotState.Sending && WindowState == FormWindowState.Normal && !Disposing)
            Hide();
    }

    internal void SimulateScale(float factor)
    {
        if (!PilotState.PreviewMode || Math.Abs(factor - 1) < .001) return;
        AutoScaleMode = AutoScaleMode.None;
        var target = ClientSize;
        void ScaleFont(Control parent, Font? inherited)
        {
            foreach (Control child in parent.Controls) ScaleFont(child, parent.Font);
            if (parent is Label || !parent.Font.Equals(inherited))
                parent.Font = new Font(parent.Font.FontFamily, parent.Font.Size * factor, parent.Font.Style, parent.Font.Unit);
        }
        ScaleFont(this, null);
        Scale(new SizeF(factor, factor));
        ClientSize = new Size((int)Math.Round(target.Width * factor), (int)Math.Round(target.Height * factor));
        LayoutRail();
    }

    private void ReadInitialOptions()
    {
        foreach (string tier in Tiers) _tier.Items.Add(tier);
        _charge.Items.Add("自动");
        for (int limit = 60; limit <= 100; limit++) _charge.Items.Add($"{limit}%");
        _refresh.Items.AddRange(new object[] { "自动", "60 Hz", "180 Hz" });
        SyncEditors();

        foreach (string scene in Scenes) _scene.Items.Add(scene);
        string activeScene = PilotState.Get("ActiveScenario", Scenes[0]);
        _scene.SelectedItem = _scene.Items.Contains(activeScene) ? activeScene : Scenes[0];
        _scene.SelectedIndexChanged += (_, _) => { LoadSelectedSceneBias(); RefreshSceneCaption(); };
        LoadSelectedSceneBias();
        RefreshSceneCaption();
        foreach (var category in Categories) _category.Items.Add(category == "auto" ? "自动判断" : CategoryName(category));
        _category.SelectedIndex = 0;
    }

    private void SyncEditors()
    {
        // The other panel may have saved a setting. Refresh only changed fields, preserving unrelated edits.
        if (_lastEditors.HasValue && !Readings.Connected) return;
        var next = new EditorValues(PilotState.Get("Options.ManualTier", "Work"), GetInt("Options.TargetMinutes", 0),
            GetInt("Options.ChargeLimit", 0), GetInt("Options.RefreshHz", 0), GetInt("Options.TargetFps", 60));
        if (_lastEditors?.Tier != next.Tier) _tier.SelectedItem = _tier.Items.Contains(next.Tier) ? next.Tier : "Work";
        if (_lastEditors?.Minutes != next.Minutes) _minutes.Value = Clamp(next.Minutes, 0, 720);
        if (_lastEditors?.Charge != next.Charge) _charge.SelectedIndex = next.Charge is >= 60 and <= 100 ? next.Charge - 59 : 0;
        if (_lastEditors?.Refresh != next.Refresh) _refresh.SelectedIndex = next.Refresh switch { 60 => 1, 180 => 2, _ => 0 };
        if (_lastEditors?.Fps != next.Fps) _fps.Value = Clamp(next.Fps, 30, 180);
        _lastEditors = next;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Eclipse.DarkCaption(Handle);
    }

    private void BuildInterface()
    {
        Controls.Add(_body);
        if (_quick)
        {
            _quickOrbit = new OrbitPanel(true, index =>
            {
                _returnIndex = index;
                SelectPage(index switch { 0 => 2, 1 => 3, _ => 1 });
                FirstFocusable(_body.Controls[_selectedPage])?.Focus();
            }) { Dock = DockStyle.Fill };
            AddTab("快捷控制", _quickOrbit);
            AddTab("概览", BuildOverview());
            var timed = Page();
            timed.Controls.Add(BackButton());
            var boost = Card("限时性能释放");
            AddLive(boost, "Boost", "当前状态");
            boost.Controls.Add(BoostRow());
            boost.Controls.Add(Style.Label("离电开盖时临时提升响应，到期恢复原偏好。", 9, false, Style.Dim));
            timed.Controls.Add(boost);
            AddTab("限时释放", timed);
            var settings = (FlowLayoutPanel)BuildControls();
            var back = BackButton();
            settings.Controls.Add(back);
            settings.Controls.SetChildIndex(back, 0);
            AddTab("运行控制", settings);
        }
        else
        {
            AddTab("概览", BuildOverview());
            AddTab("运行控制", BuildControls());
            AddTab("场景配置", BuildScenes());
            AddTab("应用策略", BuildApplications());
            AddTab("历史与诊断", BuildDiagnostics());
            _navigation.AutoSize = false;
            _navigation.WrapContents = false;
            Controls.Add(_navigation);
            ClientSizeChanged += (_, _) => LayoutRail();
            Shown += (_, _) => LayoutRail();
            DpiChanged += (_, _) => LayoutRail();
            LayoutRail();
        }
        var footer = Style.Label("", 9, false, Style.Dim);
        footer.AutoSize = false;
        footer.AutoEllipsis = true;
        footer.Dock = DockStyle.Bottom;
        footer.TextAlign = _quick ? ContentAlignment.MiddleCenter : ContentAlignment.MiddleLeft;
        footer.Height = 38;
        footer.Padding = new Padding(_quick ? 6 : 24, 0, 8, 0);
        footer.Visible = !_quick;
        _live["Footer"] = footer;
        Controls.Add(footer);
    }

    private void LayoutRail()
    {
        if (_quick || _layoutBusy) return;
        _layoutBusy = true;
        try
        {
            _navigation.SuspendLayout();
            int U(int dip) => UiScale.Units(this, dip);
            bool wide = ClientSize.Width >= U(960);
            _navigation.Dock = wide ? DockStyle.Left : DockStyle.Top;
            _navigation.FlowDirection = wide ? FlowDirection.TopDown : FlowDirection.LeftToRight;
            if (wide) _navigation.Width = U(80);
            else _navigation.Height = U(60);
            int step = Math.Min(U(68), (wide ? _navigation.Height : _navigation.Width) / Math.Max(TabCount, 1));
            int side = U(50);
            int lead = Math.Max(0, ((wide ? _navigation.Height : _navigation.Width) - step * TabCount) / 2);
            _navigation.Padding = wide ? new Padding(U(15), lead, 0, 0) : new Padding(lead, U(5), 0, 0);
            foreach (var button in _pages)
            {
                button.Size = new Size(side, side);
                int gap = Math.Max(0, (step - side) / 2);
                button.Margin = wide ? new Padding(0, gap, 0, gap) : new Padding(gap, 0, gap, 0);
            }
        }
        finally { _navigation.ResumeLayout(); _layoutBusy = false; }
    }

    private OrbitButton BackButton()
    {
        var back = new OrbitButton(OrbitGlyph.Back, "返回快捷控制");
        back.Click += (_, _) => BackToQuick();
        return back;
    }

    private void BackToQuick()
    {
        SelectPage(0);
        if (_returnIndex >= 0) _quickOrbit?.RestoreFocus(_returnIndex);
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
        _quickTips.SetToolTip(button, title);
        _navigation.Controls.Add(button);
        content.Visible = false;
        _body.Controls.Add(content);
    }

    internal void SelectPage(int index)
    {
        if (index < 0 || index >= TabCount) return;
        if (_selectedPage == 0 && index != 0) (_quickOrbit ?? _overviewOrbit)?.ResetInteraction();
        if (_selectedPage != index) DismissClear(false);
        if (_selectedPage != index && _rollbackConfirm != null) _rollbackConfirm.Visible = false;
        if (_selectedPage != index && _exportConfirm != null) _exportConfirm.Visible = false;
        _selectedPage = index;
        var page = _body.Controls[index];
        // Measure the selected page before creating its child handles. This avoids a second
        // layout and paint pass for each value as it replaces the placeholder text.
        if (Visible && !page.IsHandleCreated && page is FlowLayoutPanel flow)
        {
            page.Size = _body.ClientSize;
            FitCards(flow, preparing: true);
            RefreshLiveState();
        }
        for (int i = 0; i < TabCount; i++)
        {
            _pages[i].SetActive(i == index);
            _body.Controls[i].Visible = i == index;
        }
        RefreshLiveState();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape)
        {
            if (_clearConfirm != null)
            {
                DismissClear(true);
                return true;
            }
            if (_exportConfirm?.Visible == true)
            {
                _exportConfirm.Visible = false;
                _exportAsk?.Focus();
                return true;
            }
            if (_rollbackConfirm?.Visible == true)
            {
                _rollbackConfirm.Visible = false;
                _rollbackAsk?.Focus();
                return true;
            }
            if (_selectedPage == 0 && (_quickOrbit?.Dismiss() == true || _overviewOrbit?.Dismiss() == true)) return true;
            if (_sourceDetails?.Visible == true) ToggleDetails();
            else if (_quick && _selectedPage != 0) BackToQuick();
            else Close();
            return true;
        }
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
        if (_quick) page.Controls.Add(BackButton());
        var dashboard = new Panel { BackColor = Style.Bg, Margin = Padding.Empty };
        _overviewOrbit = new OrbitPanel(false);
        var summary = new Panel { BackColor = Style.Bg };
        Label Headline(string key, int size, Color color)
        {
            var label = Style.Label("", size, false, color);
            label.AutoSize = false;
            label.UseMnemonic = false;
            label.TextAlign = ContentAlignment.MiddleLeft;
            _live[key] = label;
            summary.Controls.Add(label);
            return label;
        }
        var scenario = Headline("OverviewScene", 9, Style.Dim);
        var remaining = Headline("OverviewEstimate", 13, Style.Fg);
        var power = Headline("OverviewPower", 10, Style.Dim);
        _overviewGraph = new HistoryGraph { BackColor = Style.Bg, SupplyView = true };
        summary.Controls.Add(_overviewGraph);
        var impact = Headline("Impact", 10, Style.Fg);
        var action = Headline("OverviewAction", 9, Style.Dim);
        _detailsButton = (ActionButton)Style.Button("查看来源", ToggleDetails);
        _detailsButton.Plain = true;
        _detailsButton.AutoSize = false;
        _detailsButton.AccessibleName = "查看数据来源和调度详情";
        summary.Controls.Add(_detailsButton);
        dashboard.Controls.AddRange(new Control[] { _overviewOrbit, summary });
        page.Controls.Add(dashboard);

        void Arrange()
        {
            if (!page.Visible || page.ClientSize.Width < 1) return;
            int U(int dip) => UiScale.Units(this, dip);
            int available = Math.Max(U(260), page.ClientSize.Width - page.Padding.Horizontal);
            int width = Math.Min(U(1240), available);
            bool narrow = ClientSize.Width < U(680);
            int inset = Math.Max(0, (available - width) / 2);
            int gutter = narrow ? U(12) : U(26);
            int left = narrow ? width : (int)(width * .38);
            int stackedOrbit = narrow && !_quick ? U(294) : 0;
            int x = narrow ? gutter : left + gutter;
            int w = Math.Max(1, width - x - gutter);
            int HeightFor(Label label, int minDip)
            {
                const string separator = "    ·    ";
                string value = label.AccessibleDescription ?? "";
                bool Fits(string s) => TextRenderer.MeasureText(s, label.Font, Size.Empty,
                    TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine).Width <= w;
                if (value.Contains(separator) && !Fits(value))
                {
                    var compact = value.Replace(separator, " · ");
                    value = Fits(compact) ? compact : value.Replace(separator, Environment.NewLine);
                }
                label.Text = value;
                return Math.Max(U(minDip), label.GetPreferredSize(new Size(w, 0)).Height + 4);
            }
            int sceneHeight = HeightFor(scenario, 27);
            int estimateHeight = HeightFor(remaining, 34);
            int powerHeight = HeightFor(power, 28);
            int impactHeight = HeightFor(impact, 28);
            int actionHeight = HeightFor(action, 26);
            int graphHeight = Math.Max(U(86), _overviewGraph.Font.Height * 3 + U(22));
            int minimum = sceneHeight + estimateHeight + powerHeight + graphHeight + impactHeight + actionHeight + U(92);
            int target = narrow ? U(_quick ? 340 : 370) : Math.Clamp(page.ClientSize.Height - page.Padding.Vertical, U(418), U(704));
            int h = stackedOrbit + Math.Max(minimum, target);
            dashboard.Margin = new Padding(inset, 0, 0, U(6));
            dashboard.Size = new Size(width, h);
            _overviewOrbit.Visible = stackedOrbit > 0 || !narrow;
            _overviewOrbit.SetBounds(0, narrow ? h - stackedOrbit : 0, left, narrow ? stackedOrbit : h);
            int innerHeight = Math.Min(h - stackedOrbit, Math.Max(minimum, U(484)));
            int y = (h - stackedOrbit - innerHeight) / 2;
            summary.SetBounds(x, y, w, innerHeight);
            scenario.SetBounds(0, 0, w, sceneHeight);
            remaining.SetBounds(0, scenario.Bottom + U(4), w, estimateHeight);
            power.SetBounds(0, remaining.Bottom, w, powerHeight);
            _detailsButton.SetBounds(0, innerHeight - U(49), Math.Min(w, Math.Max(U(120), _detailsButton.PreferredSize.Width)), U(44));
            action.SetBounds(0, _detailsButton.Top - U(12) - actionHeight, w, actionHeight);
            impact.SetBounds(0, action.Top - impactHeight, w, impactHeight);
            _overviewGraph.SetBounds(0, power.Bottom + U(12), w, impact.Top - power.Bottom - U(27));
        }
        _arrangeOverview = Arrange;
        foreach (var label in new[] { scenario, remaining, power, impact, action })
            label.FontChanged += (_, _) => Arrange();
        page.ClientSizeChanged += (_, _) => Arrange();
        page.VisibleChanged += (_, _) => Arrange();
        var container = new Panel { Dock = DockStyle.Fill, BackColor = Style.Bg };
        var sources = Page(columns: !_quick);
        var back = Symbol(OrbitGlyph.Back, "返回概览", ToggleDetails);
        var top = new Panel { Dock = DockStyle.Top, Height = 52, BackColor = Style.Bg };
        back.Location = new Point(14, 4);
        top.Controls.Add(back);
        var details = new Panel { Dock = DockStyle.Fill, Visible = false, BackColor = Style.Bg };
        details.Controls.Add(sources);
        details.Controls.Add(top);
        _sourceDetails = details;
        _overviewPage = page;
        _sourcesBack = back;
        _sourcesPage = sources;
        container.Controls.Add(page);
        container.Controls.Add(details);

        void Group(string title, params (string Key, string Title)[] rows)
        {
            var card = Card(title);
            foreach (var row in rows) AddLive(card, row.Key, row.Title);
            sources.Controls.Add(card);
        }
        Group("电池", ("Battery", "供电与开合盖"), ("WholePower", "整机放电"),
            ("Forecast", "续航估计"), ("BatteryEnergy", "电池容量"), ("BatterySource", "电池采样"));
        Group("处理器", ("CpuPower", "16 核合计"), ("PackagePower", "APU FAST PPT"),
            ("SocPower", "独立 SoC"), ("Temperature", "温度"), ("FanSpeed", "风扇转速"), ("SensorSource", "固件采样"));
        Group("图形与显示帧", ("GpuPower", "独立核显"), ("GpuLoad", "图形引擎"),
            ("FrameStatus", "帧采集"), ("FrameDecision", "帧反馈"));
        Group("功率调节", ("Owner", "控制权"), ("Mode", "控制模式"),
            ("Profile", "已请求配置"), ("PptMatch", "固件上限"), ("CoStatus", "CO 应用状态"));
        Group("场景", ("Scenario", "当前场景"), ("Tier", "负载档位"),
            ("Decision", "调度原因"), ("Boost", "限时释放"));
        Group("采样状态", ("Connection", "连接状态"), ("Updated", "状态时间"),
            ("Input", "交互"), ("Wake", "轮询触发"));
        return container;
    }

    private void ToggleDetails()
    {
        if (_sourceDetails == null || _overviewPage == null || _sourcesPage == null) return;
        bool expand = !_sourceDetails.Visible;
        _overviewPage.Visible = !expand;
        _sourceDetails.Visible = expand;
        RefreshLiveState();
        if (expand)
        {
            _overviewOrbit?.ResetInteraction();
            _sourcesBack?.Focus();
            _sourcesPage.AutoScrollPosition = Point.Empty;
        }
        else _detailsButton?.Focus();
    }

    private OrbitButton Symbol(OrbitGlyph glyph, string title, Action? handler = null)
    {
        var button = new OrbitButton(glyph, title) { Size = new Size(44, 44) };
        _quickTips.SetToolTip(button, title);
        if (handler != null) button.Click += (_, _) => handler();
        return button;
    }

    private OrbitButton Save(string title, Action handler)
    {
        var button = Symbol(OrbitGlyph.Check, title, handler);
        _syncActions.Add((button, writable => button.Enabled = writable));
        return button;
    }

    private Control BuildControls()
    {
        var page = Page(columns: !_quick);
        page.Controls.Add(ModeCard());
        var endurance = Card("电池");
        AddLive(endurance, "ChargeStatus", "充电策略");
        endurance.Controls.Add(Row("目标分钟", _minutes, Save("保存目标时长，0 为自动", () => Style.Send(new { TargetMinutes = (int)_minutes.Value }))));
        endurance.Controls.Add(Row("充电上限", _charge, Save("保存充电上限", () => Style.Send(new { ChargeLimit = ChargeLimitValue() }))));
        page.Controls.Add(endurance);
        var display = Card("显示");
        display.Controls.Add(Row("刷新率", _refresh, Save("保存刷新率", () => Style.Send(new { RefreshHz = RefreshRateValue() }))));
        AddLive(display, "RefreshStatus", "实际刷新");
        display.Controls.Add(Row("目标帧率", _fps, Save("保存目标帧率", () => Style.Send(new { TargetFps = (int)_fps.Value }))));
        page.Controls.Add(display);
        if (!_quick)
        {
            display.Controls.Add(Row("游戏帧时间",
                Option(OrbitGlyph.Power, "关闭游戏帧采集", () => !GetBool("Options.AdaptiveFrames", false) && !GetBool("Options.ObserveFrames", false),
                    () => SetFrames(false, false), () => true),
                Option(OrbitGlyph.Eye, "仅观察，不调档", () => GetBool("Options.ObserveFrames", false), () => SetFrames(true, false)),
                Option(OrbitGlyph.Auto, "按显示帧时间调档", () => GetBool("Options.AdaptiveFrames", false), () => SetFrames(false, true), () => true)));
            AddLive(display, "FrameStatus", "显示帧");
            AddLive(display, "FrameTail", "帧间隔");
            var boost = Card("限时释放");
            AddLive(boost, "Boost", "结束时间");
            boost.Controls.Add(BoostRow());
            page.Controls.Add(boost);
        }
        return page;
    }

    private Control BuildScenes()
    {
        var page = Page(columns: true);
        var active = Card("场景");
        AddLive(active, "Scenario", "正在使用");
        foreach (string location in new[] { "Home", "Away" })
        {
            foreach (string lid in new[] { "Open", "Closed" })
            {
                var choices = new List<Control>();
                foreach (var (source, glyph) in new[] { ("AC", OrbitGlyph.Power), ("PD", OrbitGlyph.Usb), ("BAT", OrbitGlyph.Battery) })
                {
                    string key = $"{location}_{source}_{lid}";
                    var button = Symbol(glyph, SceneTitle(key), () => SelectScene(key));
                    _sceneButtons.Add(key, button);
                    choices.Add(button);
                }
                active.Controls.Add(Row((location == "Home" ? "在家" : "外出") + " · " + LidLabel(lid), choices.ToArray()));
            }
        }
        page.Controls.Add(active);
        var detail = Card("调整场景");
        detail.Controls.Add(_sceneCaption);
        var save = Save("保存此场景偏好", SaveSceneBias);
        _undoScene = Symbol(OrbitGlyph.Reset, "撤销上次调整", UndoScene);
        detail.Controls.Add(Row("偏好", _sceneBias, save, _undoScene));
        detail.Controls.Add(Style.Label("−2 续航　 0 均衡　 +2 性能", 9, false, Style.Dim));
        AddLive(detail, "SceneScope", "生效条件");
        var preview = Card("所选场景");
        AddLive(preview, "SceneMode", "调节范围");
        AddLive(preview, "ScenePower", "功率目标");
        AddLive(preview, "SceneEpp", "能效倾向");
        var current = Card("当前设备");
        AddLive(current, "Owner", "控制权");
        AddLive(current, "SceneActual", "当前请求");
        AddLive(current, "PptMatch", "固件上限");
        page.Controls.Add(detail);
        page.Controls.Add(preview);
        page.Controls.Add(current);
        var locationCard = Card("位置判定");
        locationCard.Controls.Add(Row("位置模式",
            Option(OrbitGlyph.Auto, "自动判定（家庭 Wi-Fi 或有线网络）", () => PilotState.Get("Options.LocationMode", "auto") == "auto",
                () => Style.Send(new { LocationMode = "auto" })),
            Option(OrbitGlyph.Home, "手动设为在家", () => PilotState.Get("Options.LocationMode", "auto") == "home",
                () => Style.Send(new { LocationMode = "home" })),
            Option(OrbitGlyph.Forward, "手动设为外出", () => PilotState.Get("Options.LocationMode", "auto") == "away",
                () => Style.Send(new { LocationMode = "away" }))));
        bool HasWifi()
        {
            string ssid = PilotState.Get("WifiSsid", "");
            return ssid.Length > 0 && ssid != "—" && PilotOptions.ValidSsid(ssid);
        }
        bool WifiTrusted() => PilotState.GetBool("ConnectedWifiTrusted") || PilotState.Get("LocationSource", "") == "wifi";
        var wifiButton = Option(OrbitGlyph.Wifi, "将当前 Wi-Fi 加入或移出运行期家庭网络（配置项请用 home-wifi 管理）",
            WifiTrusted,
            () => Style.Send(new { HomeWifiSsid = PilotState.Get("WifiSsid", ""), TrustWifi = !WifiTrusted() }),
            () => !PilotClient.Legacy && HasWifi() && (!WifiTrusted() || Readings.CurrentWifiInExtra));
        locationCard.Controls.Add(Row("家庭网络", wifiButton));
        AddLive(locationCard, "LocationStatus", "判定来源");
        AddLive(locationCard, "WifiTrust", "当前网络");
        page.Controls.Add(locationCard);
        return page;
    }

    private OrbitButton Option(OrbitGlyph glyph, string hint, Func<bool> selected, Action send, Func<bool>? enabled = null)
    {
        var symbol = Symbol(glyph, hint, send);
        _syncActions.Add((symbol, writable =>
        {
            symbol.Selected = Readings.Connected && selected();
            symbol.Enabled = writable && (enabled?.Invoke() ?? !PilotClient.Legacy);
        }));
        return symbol;
    }

    private static void SetFrames(bool observe, bool feedback)
    {
        if (PilotClient.Legacy) Style.Send(new { AdaptiveFrames = feedback });
        else Style.Send(new { ObserveFrames = observe, AdaptiveFrames = feedback });
    }

    private void DismissClear(bool focus)
    {
        if (_clearConfirm == null) return;
        _clearConfirm.Visible = false;
        if (focus) _clearAsk?.Focus();
        _clearConfirm = null;
        _clearAsk = null;
        _clearingApp = null;
    }

    private void AddClear(FlowLayoutPanel card, ClearTarget target)
    {
        bool application = target == ClearTarget.Application;
        bool trail = target == ClearTarget.Trail;
        var confirm = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Visible = false };
        string title = target switch
        {
            ClearTarget.Application => "删除此应用的学习记录", ClearTarget.Trail => "清除调度记录", _ => "清除放电历史"
        };
        OrbitButton? ask = null;
        ask = Symbol(OrbitGlyph.Trash, title, () =>
        {
            DismissClear(false);
            _clearAsk = ask;
            _clearConfirm = confirm;
            _clearingApp = application ? PilotState.Get("AppId", "") : null;
            confirm.Visible = true;
            confirm.Controls[1].Focus();
        });
        var warning = Style.Label(target switch
        {
            ClearTarget.Application => "删除此应用的任务和帧样本，并取消计量？",
            ClearTarget.Trail => "清除客户端本次观察到的调度记录？", _ => "清除本轮放电历史？"
        }, 9, false, Style.Amber);
        confirm.Controls.Add(warning);
        confirm.SetFlowBreak(warning, true);
        confirm.Controls.Add(Style.Button("取消", () => DismissClear(true)));
        confirm.Controls.Add(Style.Button("确认清除", () =>
        {
            string? appId = _clearingApp;
            DismissClear(true);
            if (trail)
            {
                PilotState.Trail.Clear();
                PilotState.Notify("已清除本次调度记录");
            }
            else if (!application) Style.Send(new { ClearChart = true });
            else if (appId != null && appId == PilotState.Get("AppId")) Style.Send(new { ForgetApp = appId });
            else PilotState.Notify("当前应用已切换，请重新选择", true);
        }));
        if (application)
        {
            bool HasApp() => IsAppId(PilotState.Get("AppId", ""));
            var pause = Option(OrbitGlyph.Pause, "暂停或恢复此应用的学习", () => Readings.AppPaused,
                () => Style.Send(new { LearningApp = PilotState.Get("AppId"), PauseLearning = !Readings.AppPaused }),
                () => HasApp() && Node("Options.PausedApps") is JsonArray);
            card.Controls.Add(Row("此应用记录", pause, ask));
        }
        else card.Controls.Add(Row(trail ? "本次记录" : "历史记录", ask));
        card.Controls.Add(confirm);
        _syncActions.Add((ask, writable =>
        {
            ask.Enabled = trail ? PilotState.Trail.Entries.Count > 0 : writable && !PilotClient.Legacy && (application
                ? IsAppId(PilotState.Get("AppId", "")) && Node("Diagnostics.Learning") is JsonObject
                : Node("History") is JsonArray { Count: > 0 });
            if (_clearConfirm == confirm && (!ask.Enabled || application && _clearingApp != PilotState.Get("AppId")))
            {
                bool focus = confirm.ContainsFocus;
                DismissClear(focus && ask.Enabled);
                if (focus && !ask.Enabled) _pages[_selectedPage].Focus();
            }
        }));
    }

    private Control BuildApplications()
    {
        var page = Page(columns: true);
        var current = Card("当前应用");
        AddLive(current, "App", "当前分类");
        AddLive(current, "Activity", "活动状态");
        bool HasApp() => IsAppId(PilotState.Get("AppId", ""));
        current.Controls.Add(Row("纠正分类", _category, Option(OrbitGlyph.Check, "保存分类", () => false,
            () => SendFeedback(Categories[_category.SelectedIndex]), HasApp)));
        AddLive(current, "Evidence", "本机样本");
        AddClear(current, ClearTarget.Application);
        page.Controls.Add(current);

        var placement = Card("调度");
        placement.Controls.Add(SettingToggle("跨 CCD 软调度", "SoftPlacement"));
        AddLive(placement, "Placement", "应用授权");
        placement.Controls.Add(Row("当前应用", Option(OrbitGlyph.Check, "允许为当前应用选择核心", () => false,
            () => SendPlacement(true), HasApp), Option(OrbitGlyph.Cancel, "撤销核心调度授权", () => false,
            () => SendPlacement(false), HasApp)));
        placement.Controls.Add(SettingToggle("后台节能", "EcoBackground"));
        AddLive(placement, "Background", "关键任务");
        page.Controls.Add(placement);

        var learning = Card("本机学习");
        learning.Controls.Add(SettingToggle("启用学习", "Learn"));
        OrbitButton Learn(OrbitGlyph glyph, string title, string value) => Option(glyph, title,
            () => PilotState.Get("Options.LearnMode") == value, () => Style.Send(new { LearnMode = value }),
            () => GetBool("Options.Learn", false) && Node("Options.LearnMode") != null);
        learning.Controls.Add(Row("学习方式", Learn(OrbitGlyph.Eye, "仅观察建议", "observe"),
            Learn(OrbitGlyph.Auto, "学习并用于调度", "adaptive"), Learn(OrbitGlyph.Pin, "冻结已有样本", "frozen")));
        AddLive(learning, "LearningMode", "当前方式");
        AddLive(learning, "Comparison", "同组对照");
        AddLive(learning, "Suggestion", "档位建议");
        page.Controls.Add(learning);

        var tasks = Card("任务计量");
        var group = new ChoiceButton { Width = 128 };
        group.Items.AddRange(new object[] { "第一组", "第二组", "第三组" });
        int appliedGroup = -1;
        bool updatingGroup = false;
        bool Measuring() => GetBool("Diagnostics.Learning.Measuring", false);
        bool SameGroup() => group.SelectedIndex + 1 == GetInt("Options.TaskSeries", 0);
        var save = Option(OrbitGlyph.Check, "切换工作量分组", () => false,
            () => Style.Send(new { TaskSeries = group.SelectedIndex + 1 }),
            () => !Measuring() && Node("Options.TaskSeries") != null && !SameGroup());
        tasks.Controls.Add(Row("同一工作量", group, save));
        _syncActions.Add((group, writable =>
        {
            int series = GetInt("Options.TaskSeries", 0);
            if (appliedGroup != series || Measuring())
            {
                appliedGroup = series;
                updatingGroup = true;
                group.SelectedIndex = Math.Clamp(series - 1, 0, 2);
                updatingGroup = false;
                save.Enabled = false;
            }
            group.Enabled = writable && series is >= 1 and <= 3 && !Measuring();
        }));
        tasks.Controls.Add(Row("计量操作",
            Option(OrbitGlyph.Play, "开始计量", Measuring, () => Style.Send(new { Task = "start" }),
                () => !Measuring() && GetBool("Diagnostics.Learning.Eligible", false) && SameGroup()),
            Option(OrbitGlyph.Check, "完成一次任务", () => false, () => Style.Send(new { Task = "complete" }), Measuring),
            Option(OrbitGlyph.Cancel, "放弃这次样本", () => false, () => Style.Send(new { Task = "cancel" }), Measuring)));
        group.SelectedIndexChanged += (_, _) => { if (!updatingGroup) StateChanged(); };
        AddLive(tasks, "TaskStatus", "最近计量");
        AddLive(tasks, "TaskHint", "计量条件");
        page.Controls.Add(tasks);
        return page;
    }
    private Control TrailCard()
    {
        var card = Card("调度变化 · 本次观察");
        var filter = new ChoiceButton { Width = 122 };
        filter.Items.AddRange(new object[] { "全部", "设置", "保护", "连接" });
        filter.SelectedIndex = 0;
        DecisionTrail.Entry? selected = null, lastSeen = null;
        bool initialized = false;
        var earlier = Symbol(OrbitGlyph.Back, "上一条变化");
        var later = Symbol(OrbitGlyph.Forward, "下一条变化");
        var latest = Symbol(OrbitGlyph.Clock, "跟随最新变化");
        earlier.Click += (_, _) => ShowEntry(-1);
        later.Click += (_, _) => ShowEntry(1);
        latest.Click += (_, _) => Follow();
        card.Controls.Add(Row("筛选记录", filter, earlier, later, latest));
        AddLive(card, "TrailTime", "记录时间");
        AddLive(card, "TrailSource", "触发与环境");
        AddLive(card, "TrailLoad", "当时负载");
        AddLive(card, "TrailIntent", "调度偏好");
        AddLive(card, "TrailResult", "决策与限制");
        AddLive(card, "TrailResponse", "当时回读");
        AddClear(card, ClearTarget.Trail);
        filter.SelectedIndexChanged += (_, _) => Follow();
        _refreshTrail = () =>
        {
            if (!initialized || !ReferenceEquals(lastSeen, PilotState.Trail.Entries.LastOrDefault())) ShowEntry(0);
        };
        return card;

        void Follow()
        {
            selected = null;
            ShowEntry(0);
        }

        void ShowEntry(int move)
        {
            initialized = true;
            lastSeen = PilotState.Trail.Entries.LastOrDefault();
            var entries = PilotState.Trail.Entries.Where(item => filter.SelectedIndex switch
            {
                1 => item.Setting, 2 => item.Protection, 3 => item.Connection, _ => true
            }).ToList();
            int pos = selected == null ? entries.Count - 1 : entries.FindIndex(x => ReferenceEquals(selected, x));
            if (pos < 0 && entries.Count > 0) pos = 0;
            if (pos >= 0) pos = Math.Clamp(pos + move, 0, entries.Count - 1);
            var entry = pos < 0 ? null : entries[pos];
            selected = pos == entries.Count - 1 ? null : entry;
            earlier.Enabled = pos > 0;
            later.Enabled = selected != null;
            latest.Selected = selected == null && entry != null;
            latest.Enabled = entry != null;
            Set("TrailTime", entry == null ? "暂无匹配的记录" : $"{entry.Time:MM-dd HH:mm:ss zzz} · {pos + 1} / {entries.Count}");
            Set("TrailSource", entry?.Source ?? "—");
            Set("TrailLoad", entry?.Load ?? "—");
            Set("TrailIntent", entry?.Intent ?? "—");
            Set("TrailResult", entry?.Result ?? "—");
            Set("TrailResponse", entry?.Response ?? "—");
        }
    }

    private Control BuildDiagnostics()
    {
        var page = Page();
        var history = Card("整机放电历史");
        AddLive(history, "HistorySummary", "样本概况");
        _historyGraph.MinimumSize = new Size(0, 176);
        history.Controls.Add(_historyGraph);
        AddClear(history, ClearTarget.Power);
        page.Controls.Add(history);

        var cores = Card("逐核 CO 与休眠驻留率");
        AddLive(cores, "CoStatus", "CO 应用状态");
        var gridHost = new Panel { Height = 560, MinimumSize = new Size(0, 560) };
        _coreGrid.Dock = DockStyle.Fill;
        gridHost.Controls.Add(_coreGrid);
        cores.Controls.Add(gridHost);
        page.Controls.Add(cores);
        page.Controls.Add(TrailCard());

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

        var version = Card("版本与本机诊断");
        AddLive(version, "ClientVersion", "客户端");
        AddLive(version, "ServiceVersion", "服务与协议");
        AddLive(version, "ProbeVersion", "活动探针");
        AddLive(version, "HardwareVersion", "硬件接口");
        AddLive(version, "Health", "最近状态");
        var export = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Visible = false };
        var preview = Style.Button("导出诊断", () => { export.Visible = true; export.Controls[1].Focus(); });
        var scope = Style.Label("保存版本、采样时间、硬件读数、保护状态和最近 60 个趋势点。仅存本机，保留最近 5 份。\n本地应用数据 / RogxPowerDaemon / Reports", 9, false, Style.Dim);
        export.Controls.Add(scope);
        export.SetFlowBreak(scope, true);
        export.Controls.Add(Style.Button("取消", () => { export.Visible = false; preview.Focus(); }));
        export.Controls.Add(Style.Button("保存到本机", () => { export.Visible = false; preview.Focus(); LocalReport.Save(); }));
        _exportConfirm = export;
        _exportAsk = preview;
        version.Controls.Add(preview);
        version.Controls.Add(export);
        page.Controls.Add(version);

        var rollback = Card("逐核 CO 保护");
        var confirm = _rollbackConfirm = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Visible = false };
        var ask = _rollbackAsk = Style.Button("回退逐核设置", () => { confirm.Visible = true; confirm.Controls[1].Focus(); });
        var warning = Style.Label("确认后将停用逐核 CO，并交由服务执行安全回退。", 9, false, Style.Amber);
        confirm.Controls.Add(warning);
        confirm.SetFlowBreak(warning, true);
        confirm.Controls.Add(Style.Button("取消", () => { confirm.Visible = false; ask.Focus(); }));
        confirm.Controls.Add(Style.Button("确认停用", () =>
        {
            confirm.Visible = false;
            ask.Focus();
            Style.Send(new { ResetPerCore = true });
        }));
        rollback.Controls.Add(ask);
        rollback.Controls.Add(confirm);
        page.Controls.Add(rollback);
        return page;
    }

    // One native label per reading. Keep the caption as its accessible name and the
    // value as its text, so wrapped readings do not need another pair of child windows.
    private sealed class ReadingLabel : Label
    {
        internal ReadingLabel(string title)
        {
            AutoSize = true;
            AccessibleName = title;
            AccessibleRole = AccessibleRole.StaticText;
            Text = "等待状态";
            ForeColor = Style.Fg;
            UseMnemonic = false;
            DoubleBuffered = true;
        }

        internal void Arrange(int width, int column)
        {
            int U(int value) => UiScale.Units(this, value);
            int titleWidth = TextRenderer.MeasureText(AccessibleName, Font, Size.Empty,
                TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine).Width;
            int left = Math.Max(column, titleWidth) + U(11);
            bool stack = width - left < U(200);
            int top = U(9) + (stack ? Font.Height + U(2) : 0);
            Padding = new Padding(stack ? U(2) : left, top, U(3), U(7));
            MaximumSize = new Size(width, 0);
            MinimumSize = new Size(Math.Min(width, titleWidth + U(5)), 0);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var start = new Point(UiScale.Units(this, 2), UiScale.Units(this, 9));
            TextRenderer.DrawText(e.Graphics, AccessibleName, Font, start, Style.Dim,
                TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        }
    }

    private void AddLive(Panel card, string key, string title)
    {
        var label = new ReadingLabel(title);
        _readings.Add((key, label));
        card.Controls.Add(label);
    }

    private FlowLayoutPanel ModeCard()
    {
        var mode = Card("离电开盖");
        AddLive(mode, "ControlMode", "当前策略");
        _modes.Add("auto", Symbol(OrbitGlyph.Auto, "恢复自动", () => Style.Send(new { Enabled = true, Mode = "auto" })));
        _modes.Add("manual", Symbol(OrbitGlyph.Manual, "应用所选手动档位", ApplyManualTier));
        _modes.Add("pause", Symbol(OrbitGlyph.Pause, "暂停自动调档", () => Style.Send(new { Enabled = false })));
        mode.Controls.Add(Row("调度方式", _modes.Values.Cast<Control>().ToArray()));
        mode.Controls.Add(Row("手动档位", _tier, Save("应用手动档位", ApplyManualTier)));
        if (!_quick)
        {
            string[] names = { "续航优先", "偏向续航", "均衡", "偏向性能", "性能优先" };
            for (int i = -2; i <= 2; i++)
            {
                int bias = i;
                var button = Symbol(OrbitArt.Mode(Math.Sign(i) + 1), names[i + 2], () => Style.Send(new { Bias = bias }));
                button.GlyphScale = Math.Abs(i) == 1 ? .68f : 1;
                _biasButtons.Add(i, button);
            }
            mode.Controls.Add(Row("全局偏好", _biasButtons.Values.Cast<Control>().ToArray()));
            AddLive(mode, "Decision", "调度原因");
            AddLive(mode, "Owner", "控制权");
        }
        _undoSetting = Symbol(OrbitGlyph.Reset, "撤销最近设置", UndoSetting);
        _undoLabel = Style.Label("", 10, false, Style.Dim);
        _undoLabel.Cursor = Cursors.Hand;
        _undoLabel.Click += (_, _) => _undoSetting.PerformClick();
        _undoRow = Row("改回", _undoSetting, _undoLabel);
        _undoRow.Visible = false;
        mode.Controls.Add(_undoRow);
        return mode;
    }

    private async void UndoSetting()
    {
        if (_undoSetting?.Tag is SettingUndo saved) await PilotState.RestoreSetting(saved);
    }

    private void RefreshUndo(bool writable)
    {
        if (_undoRow == null || _undoSetting == null || _undoLabel == null) return;
        _undoSetting.Enabled = writable;
        if (PilotState.Sending) return;
        var saved = PilotState.Undo.Get();
        _undoSetting.Tag = saved;
        _undoSetting.AccessibleDescription = saved?.Description;
        _undoLabel.Text = saved?.Description ?? "";
        _undoRow.Visible = saved != null;
    }

    private FlowLayoutPanel BoostRow()
    {
        foreach (int minutes in new[] { 5, 15, 30, 60, 0 })
        {
            Button button = minutes == 0 ? Symbol(OrbitGlyph.Cancel, "取消释放", () => SendBoost(0)) :
                Style.Button(minutes.ToString(), () => SendBoost(minutes));
            button.AccessibleName = minutes == 0 ? "取消释放" : $"释放 {minutes} 分钟";
            button.AutoSize = false;
            button.MinimumSize = new Size(44, 44);
            button.Size = button.MinimumSize;
            if (button is ActionButton duration) duration.Plain = true;
            _boostButtons.Add((minutes, button));
        }
        var row = Row("时长（分钟）", _boostButtons.Select(x => (Control)x.Button).ToArray());
        foreach (var entry in _boostButtons) entry.Button.Margin = new Padding(1, 2, 1, 2);
        return row;
    }
    private static FlowLayoutPanel Card(string title)
    {
        var card = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = Style.Bg,
            Padding = new Padding(16, 12, 16, 14), Margin = new Padding(0, 0, 0, 10)
        };
        card.Controls.Add(Style.Label(title, 10, true));
        card.Paint += (_, e) =>
        {
            using var line = new Pen(Eclipse.Line);
            e.Graphics.DrawLine(line, card.Padding.Left, 0, card.Width - card.Padding.Right, 0);
        };
        card.ControlAdded += (_, e) =>
        {
            if (e.Control == null) return;
            e.Control.Dock = DockStyle.None;
            e.Control.Margin = new Padding(3, 2, 3, 2);
        };
        return card;
    }

    private static FlowLayoutPanel Page(bool columns = false)
    {
        var page = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, AutoScroll = true,
            FlowDirection = columns ? FlowDirection.LeftToRight : FlowDirection.TopDown,
            WrapContents = columns, Tag = columns, Padding = new Padding(14, 0, 14, 10), BackColor = Style.Bg
        };
        Eclipse.DarkScroll(page);
        page.ClientSizeChanged += (_, _) => FitCards(page);
        page.VisibleChanged += (_, _) => FitCards(page);
        return page;
    }

    private static void FitCards(FlowLayoutPanel page, bool preparing = false)
    {
        if ((!page.Visible && !preparing) || page.ClientSize.Width <= page.Padding.Horizontal) return;
        int availableWidth = page.ClientSize.Width - page.Padding.Horizontal;
        bool paired = page.Tag is true && availableWidth >= UiScale.Units(page, 862);
        int gap = paired ? UiScale.Units(page, 14) : 0;
        int columnWidth = UiScale.Units(page, paired ? 115 : availableWidth < UiScale.Units(page, 470) ? 80 : 142);
        int width = paired ? (availableWidth - gap) / 2 : availableWidth;
        page.SuspendLayout();
        // Vertical flow drops the previous two-column scroll extent when the window narrows.
        page.FlowDirection = paired ? FlowDirection.LeftToRight : FlowDirection.TopDown;
        page.WrapContents = paired;
        // The quick overview also hosts a standalone back button.
        foreach (var card in page.Controls.OfType<FlowLayoutPanel>())
        {
            card.SuspendLayout();
            bool left = paired && page.Controls.GetChildIndex(card) % 2 == 0;
            page.SetFlowBreak(card, paired && !left);
            card.Margin = new Padding(0, 0, left ? gap : 0, UiScale.Units(page, 10));
            card.MinimumSize = new Size(width, 0);
            card.MaximumSize = new Size(width, 0);
            int inside = width - card.Padding.Horizontal;
            foreach (Control child in card.Controls)
            {
                int available = Math.Max(1, inside - child.Margin.Horizontal);
                if (child is ReadingLabel reading)
                {
                    reading.Arrange(available, columnWidth);
                    continue;
                }
                // Keep explicit plot and grid heights when constraining wrapping text.
                int height = child.AutoSize ? 0 : Math.Max(child.MinimumSize.Height, child.Height);
                child.MaximumSize = new Size(available, height);
                if (child is FlowLayoutPanel row)
                {
                    var caption = row.Controls[0];
                    if (caption is Label && caption.MinimumSize.Width > 0)
                        caption.MinimumSize = new Size(columnWidth, 0);
                    if (caption is Label && caption.MinimumSize.Width == 0)
                        caption.MaximumSize = new Size(Math.Max(1, available - caption.Margin.Horizontal), 0);
                    int group = row.Controls.Cast<Control>().Skip(1).Sum(control => control.Width + control.Margin.Horizontal);
                    bool hasActions = row.Controls.Cast<Control>().Skip(1).Any(control => control is not Label);
                    bool stacked = hasActions && available < caption.Width + caption.Margin.Horizontal + group;
                    row.SetFlowBreak(caption, stacked || caption is Label && caption.MinimumSize.Width == 0);
                    int space = stacked ? available : available - caption.Width - caption.Margin.Horizontal;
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
            WrapContents = true, BackColor = Style.Bg
        };
        var caption = Style.Label(title, 10, false, Style.Dim);
        caption.MinimumSize = new Size(_quick ? 78 : 146, 0);
        caption.Margin = new Padding(2, controls.Any(c => c is not Label) ? 13 : 9, 6, 7);
        row.Controls.Add(caption);
        foreach (Control control in controls)
        {
            if (control is ChoiceButton or NumberField) control.AccessibleName = title;
            control.Margin = control is Label or TextBox ? new Padding(3, 9, 3, 7) : new Padding(3, 2, 3, 2);
            row.Controls.Add(control);
        }
        return row;
    }

    private Control SettingToggle(string title, string name)
    {
        var toggle = new QuietSwitch { AccessibleName = title };
        _switches.Add(name, toggle);
        toggle.Click += (_, _) => Style.Send(new Dictionary<string, object> { [name] = !toggle.Checked });
        return Row(title, toggle);
    }
    private void ApplyManualTier() => Style.Send(new { Enabled = true, Mode = "manual", ManualTier = _tier.SelectedItem?.ToString() ?? "Work" });
    private int ChargeLimitValue() => _charge.SelectedIndex <= 0 ? 0 : _charge.SelectedIndex + 59;
    private int RefreshRateValue() => _refresh.SelectedIndex switch { 1 => 60, 2 => 180, _ => 0 };
    private void SendBoost(int minutes)
    {
        if (Readings.BoostEnd != null && minutes != 0)
        {
            PilotState.Notify("已有临时设置，请先取消");
            return;
        }
        Style.Send(new { BoostMinutes = minutes });
    }

    private void SelectScene(string scene)
    {
        _scene.SelectedItem = scene;
        RefreshSceneCaption();
    }

    private async void SaveSceneBias()
    {
        string scene = _scene.SelectedItem?.ToString() ?? Scenes[0];
        int original = GetInt("Options.SceneBiases." + scene, 0);
        if (original != _loadedBias)
        {
            LoadSelectedSceneBias();
            PilotState.Notify("场景已变更，请核对后重新设置", true);
            return;
        }
        int next = (int)_sceneBias.Value;
        if (next == original) { PilotState.Notify("当前已是该偏好"); return; }
        if (await PilotState.Send(new { Scene = scene, SceneBias = next }) != null || IsDisposed) return;
        if (Equals(_scene.SelectedItem, scene)) _loadedBias = next;
        RefreshSceneCaption();
    }

    private async void UndoScene()
    {
        string scene = _scene.SelectedItem?.ToString() ?? Scenes[0];
        var saved = PilotState.Undo.Get(scene);
        if (saved == null || !ReferenceEquals(saved, _undoScene?.Tag)) return;
        if (_loadedBias != GetInt("Options.SceneBiases." + scene, 0)) { PilotState.Notify("请先核对最新场景值", true); return; }
        if (await PilotState.RestoreSetting(saved) != null || IsDisposed) return;
        if (Equals(_scene.SelectedItem, scene)) LoadSelectedSceneBias();
        RefreshSceneCaption();
    }

    private void RefreshSceneCaption()
    {
        string scene = _scene.SelectedItem?.ToString() ?? Scenes[0];
        foreach (var pair in _sceneButtons) pair.Value.Selected = pair.Key == scene;
        if (_undoScene != null)
        {
            var saved = PilotState.Undo.Get(scene);
            _undoScene.Tag = saved;
            _undoScene.Enabled = saved != null;
            _undoScene.AccessibleDescription = saved?.Description;
        }
        _sceneCaption.Text = Readings.Connected ? $"{SceneTitle(scene)}    /    已存 {PilotState.Get("Options.SceneBiases." + scene, "0")}" : "等待场景设置";
        if (_quick || _selectedPage != 2) return;
        string path = "Diagnostics.SceneProfiles." + scene;
        bool known = Node(path) is JsonObject;
        bool dynamicTier = GetBool(path + ".Dynamic", scene.EndsWith("_BAT_Open", StringComparison.Ordinal));
        Set("SceneScope", !Readings.Connected ? "等待连接" : dynamicTier ? "自动调度时叠加到全局偏好" : "固定档仅保存偏好");
        Set("SceneMode", !known ? "等待场景信息" : dynamicTier ? "按负载动态调节" :
            GetBool(path + ".Fallback", false) ? "固定档 · 沿用交流供电配置" : "固定档");
        string request = GetBool("ProfileAccepted", false) && PilotState.Get("OwnerMode") == "DaemonOwned"
            ? PilotState.Get("AppliedPpt", "等待确认") : "等待确认";
        Set("SceneActual", request);
        bool current = scene == PilotState.Get("ActiveScenario");
        string Target(string key) => PilotState.Get(path + "." + key);
        Set("ScenePower", !known ? "—" : dynamicTier ? (current ? request : "随档位变化") :
            $"{Target("SplW")} / {Target("SpptW")} / {Target("FpptW")} W");
        Set("SceneEpp", !known ? "—" : dynamicTier ? "随档位变化" : $"EPP {Target("Epp")}");
    }

    private void LoadSelectedSceneBias()
    {
        string scene = _scene.SelectedItem?.ToString() ?? Scenes[0];
        _loadedBias = GetInt("Options.SceneBiases." + scene, 0);
        _sceneBias.Value = Clamp(_loadedBias, -2, 2);
    }

    private void SendFeedback(string category)
    {
        string app = PilotState.Get("AppId", "");
        if (!IsAppId(app)) { PilotState.Notify("请先切换到需要纠正的应用", true); return; }
        Style.Send(new { Feedback = category, AppId = app });
    }

    private void SendPlacement(bool allow)
    {
        string app = PilotState.Get("AppId", "");
        if (!IsAppId(app)) { PilotState.Notify("请先切换到目标应用", true); return; }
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
        if (IsDisposed || !Visible || WindowState == FormWindowState.Minimized) return;
        if (_quick && _selectedPage == 0)
        {
            _live["Footer"].Visible = false;
            _quickOrbit?.RefreshReading();
            return;
        }

        string stamp = DateTime.TryParse(Get("UpdatedAt"), out var time) ? $"采样于 {time.ToLocalTime():HH:mm:ss}" : "等待快照";
        bool notice = PilotState.Notice.Length != 0;
        _live["Footer"].Visible = !_quick || _selectedPage != 0 && notice;
        Set("Footer", notice ? PilotState.Notice : PilotState.SnapshotStatus + "    ·    " + (Readings.Connected ? stamp : LastSample()), PilotState.Error ? Style.Amber : Style.Dim);
        if (_selectedPage == (_quick ? 1 : 0))
        {
            RefreshOverview(stamp);
            return;
        }

        bool writable = PilotClient.Writable && !PilotState.Sending;
        foreach (var (owner, sync) in _syncActions)
            if (_body.Controls[_selectedPage].Contains(owner)) sync(writable);
        if (_selectedPage == (_quick ? 3 : 1)) RefreshControls(writable);
        else if (_quick) RefreshBoost(writable);
        else if (_selectedPage == 2)
        {
            ShowCurrentScene();
            Set("Owner", OwnerStatus);
            Set("PptMatch", Readings.LimitReadout);
            Set("LocationStatus", Readings.LocationSourceLabel);
            Set("WifiTrust", Readings.WifiTrustLabel);
            RefreshSceneCaption();
        }
        else if (_selectedPage == 3) RefreshApplications(writable);
        else if (_selectedPage == 4) RefreshDiagnostics(stamp, writable);
    }

    private static string Get(string path, string fallback = "—") => PilotState.Get(path, fallback);
    private static string CoreConfig => Node("AppliedCoreOffsets") is JsonArray { Count: 16 } ? "逐核 × 16" : Get("AppliedCo", "未知");
    private static string IdleTime => int.TryParse(Get("IdleMs"), out int idleMs) ? $"闲置 {Math.Max(0, idleMs) / 1000} 秒" : "活动时间未知";
    private static string OwnerName => Get("OwnerMode", "控制权未知") switch
    {
        "DaemonOwned" => "Pilot 管理", "AcActive" => "奥创管理", _ => "控制权待确认"
    };
    private static string OwnerStatus => OwnerName + (GetBool("ProfileAccepted", false) ? " · 配置已接受" : " · 未确认写入");
    private static string ChargeLimit => Readings.Value("Diagnostics.ChargeLimit") is double chargeLimit && chargeLimit is >= 50 and <= 100 ? $"充电上限 {chargeLimit:0}%" : "充电上限待确认";

    private static string Decision() => Readings.Decision;

    private void ShowCurrentScene()
    {
        string scene = Get("ActiveScenario", "等待场景");
        Set("Scenario", Scenes.Contains(scene) ? SceneTitle(scene) : "场景待确认");
    }

    private void RefreshOverview(string stamp)
    {
        string decision = Decision();
        string scene = Get("ActiveScenario", "等待场景");
        string lid = Node("LidOpen") == null || !GetBool("LidKnown", true) ? "开合盖待确认" : GetBool("LidOpen", false) ? "开盖" : "合盖";
        if (_sourceDetails?.Visible == true)
        {
            RefreshSources(stamp, decision, lid);
            return;
        }
        bool changed = false;
        void UpdateHeadline(string key, string value)
        {
            var label = _live[key];
            if (label.AccessibleDescription == value) return;
            label.AccessibleDescription = value;
            changed = true;
        }
        string location = scene.StartsWith("Home_") ? "在家" : scene.StartsWith("Away_") ? "外出" : "位置待确认";
        UpdateHeadline("OverviewScene", Readings.Connected ? $"{location}    /    {lid}" : "设备状态");
        UpdateHeadline("OverviewEstimate", !Readings.Connected ? PilotState.SnapshotStatus : Readings.BatteryMode ? Readings.Forecast + "    ·    " + Readings.Power : Readings.Percent + "    ·    " + Readings.Supply);
        string energyAge = Node("Energy") == null ? Readings.Missing("Energy") : Readings.Age("Energy.SampledUtc");
        UpdateHeadline("OverviewPower", !Readings.Connected ? LastSample() : Readings.External
            ? $"{ChargeLimit}    ·    {Readings.ExternalFlow}"
            : $"{Readings.Percent}    ·    {Readings.Supply}    ·    {energyAge}");
        var strongest = new[] { ("计算引擎", "ComputeBusyPercent"), ("视频引擎", "VideoBusyPercent"), ("3D 引擎", "GpuBusyPercent"), ("CPU", "CpuBusyPercent") }
            .Select(engine => (Name: engine.Item1, Value: Readings.Value(engine.Item2))).MaxBy(item => item.Value);
        string impact = strongest.Value is >= 10 ? $"{strongest.Name} {strongest.Value:0}%" : Readings.Tier(Get("LoadTier"));
        UpdateHeadline("Impact", Readings.Connected ? impact + "    ·    " + decision : "等待新的采样");
        UpdateHeadline("OverviewAction", Readings.Connected ? $"{Readings.Action}    ·    {OwnerName}" : "");
        if (changed) _arrangeOverview?.Invoke();
        _overviewOrbit?.RefreshReading();
        _overviewGraph?.SetHistory(Node("History"));
    }

    private void RefreshSources(string stamp, string decision, string lid)
    {
        string Num(string path, string unit, string format = "0.0")
        {
            JsonNode? node = Node(path);
            return double.TryParse(node?.ToString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double number) && double.IsFinite(number)
                ? $"{number.ToString(format, System.Globalization.CultureInfo.CurrentCulture)} {unit}" : "—";
        }
        Set("Connection", Readings.Connected && !PilotClient.Writable ? "只读 · 控制接口不兼容或不可用" : PilotState.SnapshotStatus, Style.Fg);
        Set("Updated", stamp, Style.Dim);
        Set("Decision", decision + " · " + CategoryName(Get("Category")), Style.Fg);
        Set("Mode", Readings.Connected ? Readings.ModeLabel : "等待状态",
            Readings.ControlMode is "manual" or "auto" ? Style.Fg : Style.Amber);
        ShowCurrentScene();
        Set("Owner", OwnerStatus);
        Set("Tier", Readings.Tier(Get("LoadTier")));
        Set("Profile", $"PPT {Get("AppliedPpt", "待确认")} · EPP {Get("TargetEpp")}");
        Set("CoStatus", $"{CoreConfig} · {Readings.CoStatus}");
        Set("Input", $"{InputKindName(Get("InputKind"))} · {IdleTime}");
        Set("Battery", $"{Readings.Supply} · {Readings.Percent} · {lid}");
        if (Readings.External)
        {
            Set("WholePower", Readings.ExternalFlow, caption: "电池状态");
            Set("Forecast", ChargeLimit, caption: "充电策略");
        }
        else
        {
            Set("WholePower", Readings.Power, caption: "整机放电");
            int minutes = GetInt("Options.TargetMinutes", 0);
            string target = Readings.BatteryMode && minutes > 0 ? " · 目标 " + Readings.Duration(minutes) : "";
            Set("Forecast", Readings.Forecast + target, caption: "续航估计");
        }
        Set("BatteryEnergy", Node("Energy") != null ? $"{Num("Energy.RemainingWh", "Wh")} / {Num("Energy.FullWh", "Wh")}" : Readings.Missing("Energy"));
        Set("BatterySource", Node("Energy") == null ? Readings.Missing("Energy") : "系统电池 · " + Readings.Age("Energy.SampledUtc"));
        Set("SensorSource", Node("Sensors") == null ? Readings.Missing("Sensors") : "SMU · " + Readings.Age("Sensors.SampledUtc"));
        Set("PptMatch", Readings.LimitReadout);
        Set("CpuPower", Num("Sensors.CoreWatts", "W", "0.000"));
        Set("PackagePower", Num("Sensors.PackageWatts", "W"));
        Set("SocPower", Readings.Domain("Soc"), Style.Dim);
        Set("GpuPower", Readings.Domain("Gpu"), Style.Dim);
        Set("GpuLoad", $"3D {Num("GpuBusyPercent", "%", "0.##")} · 计算 {Num("ComputeBusyPercent", "%", "0.##")} · 视频 {Num("VideoBusyPercent", "%", "0.##")} · {Num("Sensors.GfxMHz", "MHz", "0")}");
        string Fan(string key) => Readings.Value(key) is double rpm && rpm is >= 0 and <= 150 ? $"{rpm * 100:0} rpm" : "—";
        Set("Temperature", $"CPU {TemperatureText(Get("CpuTempC"))} · Tctl {Num("Sensors.Temp", "°C")} · 核显 {Num("Sensors.GfxTempC", "°C")}");
        Set("FanSpeed", $"CPU {Fan("CpuFanRpm100")} · GPU {Fan("GpuFanRpm100")}");
        Set("FrameStatus", FrameSummary(Node("Diagnostics.Frames")));
        Set("FrameDecision", FrameDecisionSummary(Node("Diagnostics.Efficiency")));
        Set("Boost", GetBoostText());
        Set("Wake", Readings.Wake);
    }

    private void RefreshControls(bool writable)
    {
        SyncEditors();
        RefreshUndo(writable);
        string mode = Readings.ControlMode;
        int bias = GetInt("Options.Bias", int.MinValue);
        foreach (var pair in _biasButtons)
        {
            pair.Value.Selected = pair.Key == bias;
            pair.Value.Enabled = writable;
        }
        foreach (var pair in _modes)
        {
            pair.Value.Selected = pair.Key == mode;
            pair.Value.Enabled = writable;
        }
        Set("ControlMode", !Readings.Connected ? "等待状态" : $"{Readings.ModeLabel} · {Readings.Tier(Get("LoadTier"))} · {Readings.Supply}");
        Set("RefreshStatus", Readings.Value("Diagnostics.DisplayHz") is double hz && hz is >= 20 and <= 500
            ? $"{hz:0} Hz" : "等待读取显示器");
        string cap = ChargeLimit;
        string limit = Get("Options.ChargeLimit") switch { "0" => "自动", "—" => "—", var n => n + "%" };
        Set("ChargeStatus", Readings.Connected && limit != "—" && cap == "充电上限 " + limit ? cap : $"{cap} · 设置 {limit}");
        if (_quick) return;
        Set("Decision", Decision() + " · " + CategoryName(Get("Category")), Style.Fg);
        Set("Owner", OwnerStatus);
        Set("FrameStatus", FrameSummary(Node("Diagnostics.Frames")));
        Set("FrameTail", FrameTail(Node("Diagnostics.Frames")));
        RefreshBoost(writable);
    }

    private void RefreshBoost(bool writable)
    {
        foreach (var (minutes, button) in _boostButtons)
            button.Enabled = writable && (minutes == 0) == (Readings.BoostEnd != null);
        Set("Boost", GetBoostText());
    }

    private void RefreshApplications(bool writable)
    {
        foreach (var pair in _switches)
        {
            pair.Value.Checked = GetBool("Options." + pair.Key, false);
            pair.Value.Enabled = writable;
        }
        Set("App", $"{CategoryName(Get("Category"))} · {InputKindName(Get("InputKind"))}");
        Set("Activity", $"全屏 {OptionalBooleanText("Diagnostics.Fullscreen")} · {IdleTime}");
        bool allowed = (Node("Options.PlacementApps") as JsonArray)?.Any(app => app?.ToString() == Get("AppId")) == true;
        Set("Placement", !IsAppId(Get("AppId")) ? "等待应用活动" : (allowed ? "已允许" : "未授权") + " · 共 " + CountArrayOrObject(Node("Options.PlacementApps")));
        Set("Background", Node("Diagnostics.BackgroundCritical") == null ? "后台状态待确认" :
            GetBool("Diagnostics.BackgroundCritical", false) ? "有重要后台任务 · 优先保证响应" : "未检测到重要后台任务");
        Set("TaskStatus", Readings.TaskStatus);
        Set("TaskHint", Readings.TaskHint);
        string learning = !GetBool("Options.Learn", false) ? "已关闭" : Readings.AppPaused ? "已暂停此应用" : Get("Options.LearnMode") switch
        {
            "observe" => "只记录建议", "frozen" => "只用已有样本", "adaptive" => "学习并用于调度", _ => "等待服务升级"
        };
        Set("LearningMode", Readings.Connected ? learning : "等待连接");
        int jobs = GetInt("Diagnostics.Learning.Completions", -1);
        int windows = GetInt("Diagnostics.Learning.Windows", -1);
        Set("Evidence", jobs < 0 || windows < 0 ? "等待样本信息" :
            (jobs + windows == 0 ? "暂无有效样本" : $"任务 {jobs} 次 · 帧窗口 {windows} 组") + (Readings.AppPaused ? " · 已暂停" : ""));
        int seen = GetInt("Diagnostics.Learning.CurrentSamples", 0);
        int lower = GetInt("Diagnostics.Learning.LowerSamples", 0);
        Set("Comparison", !Readings.BatteryMode ? "离电后按档位比较" : $"第 {GetInt("Options.TaskSeries", 1)} 组 · 当前档 {seen} 次 · 低一档 {lower} 次");
        Set("Suggestion", Node("Diagnostics.LearnedTier") != null ? Readings.Tier(Get("Diagnostics.LearnedTier")) :
            !Readings.BatteryMode || !GetBool("Options.Learn", false) || Readings.AppPaused ? "未启用对照" :
            Math.Min(seen, lower) < 3 ? "相邻两档各需 3 次" : "沿用规则档位");
    }

    private void RefreshDiagnostics(string stamp, bool writable)
    {
        Set("FrameStatus", FrameSummary(Node("Diagnostics.Frames")));
        Set("FrameDecision", FrameDecisionSummary(Node("Diagnostics.Efficiency")));
        Set("Wake", Readings.Wake);
        if (_rollbackAsk != null) _rollbackAsk.Enabled = writable;
        if (!writable && _rollbackConfirm != null) _rollbackConfirm.Visible = false;
        Set("HistorySummary", HistorySummaryText());
        _refreshTrail?.Invoke();
        Set("CoStatus", $"{CoreConfig} · {Readings.CoStatus}");
        Set("Telemetry", TelemetrySummary(Get("Telemetry", "")));
        Set("Ccd", CoreProfileSummary(Node("Diagnostics.CoreProfile")));
        Set("Thermal", $"温控保护 {OptionalBooleanText("Diagnostics.ThermalHold")} · CPU {TemperatureText(Get("CpuTempC"))} · 平板模式 {OptionalBooleanText("TabletMode")}");
        Set("Blocked", Node("Diagnostics.Blocked") is JsonValue blocked && blocked.TryGetValue<bool>(out bool isBlocked)
            ? (isBlocked ? "逐核 CO 已保护性停用" : "逐核 CO 保护未触发")
            : "阻止状态未知");
        Set("Services", ServiceSummary(Node("AcServices")));
        Set("Action", Readings.Action);
        Set("Learning", !Readings.Connected ? "等待连接" : $"学习 {BoolText(GetBool("Options.Learn", false))} · 自适应帧率 {BoolText(GetBool("Options.AdaptiveFrames", false))} · 后台节能 {BoolText(GetBool("Options.EcoBackground", false))}");
        Set("HistoryRange", HistoryRangeText());
        Set("Efficiency", EfficiencySummary(Node("Diagnostics.Efficiency")));
        Set("Endurance", EnduranceSummary(Node("Diagnostics.Endurance")));
        Set("ClientVersion", $"{LocalReport.ClientDetails} · {(PilotState.PreviewMode ? "本机预览" : "验证版")}");
        Set("ServiceVersion", $"{LocalReport.ServiceDetails} · 协议{LocalReport.Protocol}");
        Set("ProbeVersion", LocalReport.ProbeDetails);
        Set("HardwareVersion", LocalReport.HardwareDetails);
        Set("Health", Readings.Connected ? stamp : LastSample());
        RefreshCoreGrid();
        _historyGraph.SetHistory(Node("History"));
    }

    private void Set(string key, string text, Color? color = null, string? caption = null)
    {
        foreach (var item in _readings)
        {
            if (item.Key != key || item.View.IsDisposed || !_body.Controls[_selectedPage].Contains(item.View)) continue;
            if (caption != null && item.View.AccessibleName != caption)
            {
                item.View.AccessibleName = caption;
                item.View.Invalidate();
            }
            item.View.Text = text;
            item.View.AccessibleDescription = text;
            if (color.HasValue) item.View.ForeColor = color.Value;
        }
        if (_live.TryGetValue(key, out var label) && !label.IsDisposed && label.Visible)
        {
            label.Text = text;
            label.AccessibleDescription = text;
            if (_quickTips.GetToolTip(label) != text) _quickTips.SetToolTip(label, text);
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

    private static string LastSample() => PilotState.LastGoodSampleUtc is DateTimeOffset last
        ? $"上次有效 {last.ToLocalTime():HH:mm:ss}" : "尚无有效采样";

    private static string OptionalBooleanText(string path) => PilotState.Get(path).ToLowerInvariant() switch
    {
        "true" or "1" => "开启", "false" or "0" => "关闭", _ => "待确认"
    };
    private static string CategoryName(string? category) => Readings.CategoryName(category);

    private static string InputKindName(string? inputKind) => inputKind switch
    {
        "input" => "有输入活动", "foreground" => "前台切换", "idle" => "空闲", _ => "输入待确认"
    };

    private static string TemperatureText(string? value) =>
        double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double celsius)
            && double.IsFinite(celsius) && celsius is >= 0 and <= 120
            ? $"{celsius:0}°C" : "未知";

    private static string TelemetrySummary(string telemetry)
    {
        if (Node("Sensors") != null) return (PilotState.Get("Sensors.Quality") == "partial" ? "部分读数异常 · " : "固件采样有效 · ") + Readings.Age("Sensors.SampledUtc");
        if (telemetry.StartsWith("TABLE_UNSUPPORTED", StringComparison.Ordinal)) return "固件表版本或长度不匹配";
        return telemetry switch
        {
            "SMU_UNAVAILABLE" => "固件接口不可用", "TABLE_SHORT" => "数据表长度不足",
            "TABLE_UNAVAILABLE" => "暂时无法读取数据表", _ => Readings.Missing("Sensors")
        };
    }
    private static string FrameSummary(JsonNode? node)
    {
        if (node is not JsonObject frame) return "按需采集关闭";
        if (frame["Available"] is not JsonValue available || !available.TryGetValue<bool>(out bool isAvailable) || !isAvailable)
            return FrameReason(frame["Reason"]?.ToString());
        string samples = int.TryParse(frame["Samples"]?.ToString(), out int count) ? $"{count} 帧" : "等待样本";
        bool shortRun = count < 100 || frame["ShortSample"]?.ToString().ToLowerInvariant() == "true";
        bool impaired = frame["DataQualityDegraded"]?.ToString().ToLowerInvariant() == "true";
        string quality = impaired ? " · 数据不完整" : shortRun ? " · 样本较少" : "";
        string low = !shortRun && !impaired && TryNumber(frame["OnePercentLowFps"], out double fps)
            ? $" · 1% low {fps:0.#} FPS" : "";
        return samples + low + quality;
    }

    private static string FrameTail(JsonNode? node)
    {
        if (node is not JsonObject frame || frame["Available"]?.ToString().ToLowerInvariant() != "true") return "—";
        if (!TryNumber(frame["FrameTimeMs"], out double median)) return "等待完整采样";
        if (!TryNumber(frame["P95DisplayIntervalMs"], out double p95) || !TryNumber(frame["P99DisplayIntervalMs"], out double p99))
            return $"中位 {median:0.0} ms";
        return $"中位 {median:0.0} · P95 {p95:0.0} · P99 {p99:0.0} ms";
    }

    private static string FrameReason(string? reason) => reason switch
    {
        null or "" => "帧时间暂不可用",
        "按需采集关闭" or "On-demand frame capture is disabled." => "按需帧采集已关闭",
        "No displayed frame arrived within the 2000 ms freshness window." => "最近两秒未收到显示帧",
        var value when value.StartsWith("Frame source unavailable:", StringComparison.Ordinal) => "帧采集组件不可用",
        var value when value.Contains("PresentMon CSV", StringComparison.Ordinal) => "帧数据格式不匹配",
        "等待目标进程的显示帧" => "等待前台程序产生显示帧",
        var value when value.StartsWith("帧源不可用", StringComparison.Ordinal) => "帧采集组件不可用",
        _ => "帧时间暂不可用"
    };

    private static string FrameDecisionSummary(JsonNode? node)
    {
        if (node is not JsonObject decision) return "暂无帧时间控制建议";
        string tier = decision["Suggested"]?.ToString() ?? "";
        string reason = decision["Reason"]?.ToString() ?? "";
        if (tier.Length == 0) return reason.Length == 0 ? "暂无帧时间控制建议" : SafeReason(reason);
        return $"建议档位 {Readings.Tier(tier)} · {SafeReason(reason)}";
    }

    private static string CoreProfileSummary(JsonNode? node)
    {
        if (node is not JsonObject profile || profile["Cores"] is not JsonArray cores) return "双 CCD 画像尚未完成";
        int stable = cores.OfType<JsonObject>().Count(core => core["Stable"] is JsonValue item && item.TryGetValue<bool>(out var ok) && ok);
        return stable == 0 ? "画像样本不足，暂不建议迁移" : $"16 核画像 · {stable} 个核心达到稳定门槛";
    }

    private static string ServiceSummary(JsonNode? node)
    {
        if (node is not JsonObject services || services.Count == 0) return "设备服务状态不可用";
        int running = services.Count(pair => pair.Value?.ToString().Contains("running", StringComparison.OrdinalIgnoreCase) == true
            || pair.Value?.ToString().Contains("运行", StringComparison.Ordinal) == true);
        return $"{running}/{services.Count} 项运行中";
    }

    private static string EfficiencySummary(JsonNode? node)
    {
        if (node is not JsonObject result) return "暂无能效样本";
        if (int.TryParse(result["CompletionSamples"]?.ToString(), out int completed) && completed > 0)
            return $"已完成 {completed} 组任务能耗记录";
        if (int.TryParse(result["FrameSamples"]?.ToString(), out int frames) && frames > 0)
            return $"已记录 {frames} 帧 · 任务样本仍不足";
        return "样本不足，尚未应用学习建议";
    }

    private static string EnduranceSummary(JsonNode? node)
    {
        if (!Readings.BatteryMode || Node("Energy") == null || node is not JsonObject result) return Readings.Forecast;
        string save = result["Save"]?.ToString().ToLowerInvariant() == "true" ? " · 目标节能" : "";
        string heat = result["ThermalGuard"]?.ToString().ToLowerInvariant() == "true" ? " · 温度保护建议" : "";
        return Readings.Forecast + save + heat;
    }
    private static string SafeReason(string reason) => reason switch
    {
        "learn-off" => "个性化学习未启用", "critical-task-hold" => "关键任务运行中，保持当前档位",
        "low-battery-hold" => "电量较低，保持保守档位", "frame-window-gating" => "等待有效帧时间样本",
        "insufficient-samples" => "样本不足", "disabled" => "功能未启用",
        var text when text.StartsWith("帧时间尾部") => "帧间隔超时，建议提升一档",
        var text when text.StartsWith("连续满足帧时间目标") => "帧间隔达标，较低档位能耗更低",
        var text when text.StartsWith("安全边界") => "保护限制升档",
        var text when text.StartsWith("控制条件") => "当前条件下保持档位",
        _ when string.IsNullOrWhiteSpace(reason) => "尚无调节原因", _ => "查看采样详情"
    };

    private static bool TryNumber(JsonNode? node, out double number) =>
        double.TryParse(node?.ToString(), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out number) && double.IsFinite(number);

    private static string GetBoostText() => Readings.Boost;

    private static string HistorySummaryText()
    {
        var samples = Readings.History(Node("History"));
        if (samples.Count == 0) return "暂无电池历史样本";
        return $"{samples.Count} 次采样 · {samples.Count(s => s.Watts.HasValue)} 次有效放电";
    }

    private static string HistoryRangeText()
    {
        var history = Readings.History(Node("History"));
        if (history.Count == 0) return "暂无电池历史样本";
        return $"{history[0].Time.ToLocalTime():MM-dd HH:mm:ss}  至  {history[^1].Time.ToLocalTime():MM-dd HH:mm:ss}";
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
        "Fixed" or "Idle" or "Light" or "Work" or "Compute" or "Graphics" or "0" or "1" or "2" or "3" or "4" or "5" => Readings.Tier(tier), _ => tier
    };
    private static string SourceLabel(string source) => source switch { "AC" => "交流", "PD" => "USB-C PD", _ => "电池" };
    private static string LidLabel(string lid) => lid == "Open" ? "开盖" : "合盖";
    private static string SceneTitle(string scene) =>
        $"{(scene.StartsWith("Home_", StringComparison.Ordinal) ? "在家" : "外出")} · {SourceLabel(scene.Split('_')[1])} · {LidLabel(scene.Split('_')[2])}";

    private CoreLayout CoreTableLayout()
    {
        // The five compact columns need room for 100.0%, two-digit watts and CCD labels.
        int width = _coreGrid.ClientSize.Width;
        if (width < 16 * _coreGrid.Font.Height) return CoreLayout.Paired;
        return width < UiScale.Units(this, 600) ? CoreLayout.Compact : CoreLayout.Wide;
    }

    private void RefreshCoreGrid()
    {
        bool initializing = _coreGrid.Columns.Count == 0;
        var layout = CoreTableLayout();
        bool resize = initializing || _coreLayout != layout;
        _coreLayout = layout;
        bool paired = layout == CoreLayout.Paired;
        if (initializing)
        {
            _coreGrid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.None;
            foreach (string name in new[] { "Core", "Co", "Cc6", "Power", "Profile" })
            {
                int index = _coreGrid.Columns.Add(name, "");
                _coreGrid.Columns[index].SortMode = DataGridViewColumnSortMode.NotSortable;
            }
            _coreGrid.Columns[4].DefaultCellStyle.WrapMode = DataGridViewTriState.True;
        }
        if (resize)
        {
            (string[] headers, int[] weights) = layout switch
            {
                CoreLayout.Paired => (new[] { "核心", "CO", "CC6 · 功率", "W", "画像" }, new[] { 32, 14, 41, 24, 27 }),
                CoreLayout.Compact => (new[] { "核心", "CO", "CC6", "功率 W", "画像" }, new[] { 18, 14, 23, 24, 21 }),
                _ => (new[] { "核心", "CO 请求", "CC6 驻留", "核心功率", "画像状态" }, new[] { 16, 18, 20, 21, 25 })
            };
            // Before folding a field, move the focus to its paired cell on the same core.
            // Otherwise DataGridView can select the first row when hiding the current column.
            if (paired && _coreGrid.CurrentCell is { ColumnIndex: 1 or 3 } cell)
                _coreGrid.CurrentCell = _coreGrid[cell.ColumnIndex - 1, cell.RowIndex];
            _coreGrid.Columns[1].Visible = !paired;
            _coreGrid.Columns[3].Visible = !paired;
            var wrap = paired ? DataGridViewTriState.True : DataGridViewTriState.False;
            _coreGrid.Columns[0].DefaultCellStyle.WrapMode = wrap;
            _coreGrid.Columns[2].DefaultCellStyle.WrapMode = wrap;
            for (int i = 0; i < headers.Length; i++)
            {
                _coreGrid.Columns[i].HeaderText = headers[i];
                _coreGrid.Columns[i].FillWeight = weights[i];
            }
        }
        int first = Math.Max(0, _coreGrid.FirstDisplayedScrollingRowIndex);
        int previous = _coreGrid.CurrentRow?.Index ?? -1;
        JsonArray? offsets = Node("AppliedCoreOffsets") as JsonArray;
        JsonArray? cc6 = Node("Sensors.CoreCc6") as JsonArray;
        JsonArray? power = Node("Sensors.CorePower") as JsonArray;
        JsonArray? scores = Node("Diagnostics.CoreProfile.Cores") as JsonArray;
        int count = Math.Min(16, Math.Max(offsets?.Count ?? 0, Math.Max(cc6?.Count ?? 0, power?.Count ?? 0)));
        int size = Math.Max(1, count);
        if (_coreGrid.RowCount != size) _coreGrid.RowCount = size;
        for (int i = 0; i < size; i++)
        {
            JsonObject? score = scores?.OfType<JsonObject>().FirstOrDefault(core => Readings.Number(core["Core"]) == i);
            string profile = "—";
            if (score?["Stable"] is JsonValue status && status.TryGetValue<bool>(out var stable) &&
                Readings.Number(score["Ccd"]) is double ccd && ccd is 0 or 1)
                profile = $"CCD{ccd}{(layout == CoreLayout.Wide ? " · " : Environment.NewLine)}{(stable ? "候选" : "排除")}";
            string Format(JsonArray? data, string format, string suffix = "") => data != null && i < data.Count && Readings.Number(data[i]) is double n
                ? n.ToString(format) + suffix : "—";
            string core = count == 0 ? "—" : $"C{i:00}";
            string co = Format(offsets, "0");
            string residency = Format(cc6, "0.0", "%");
            string watts = Format(power, "0.000", layout == CoreLayout.Compact ? "" : " W");
            if (paired && count > 0)
            {
                core += Environment.NewLine + "CO " + co;
                residency += Environment.NewLine + watts;
            }
            var row = new[] { core, co, residency, watts, profile };
            for (int col = 0; col < row.Length; col++)
                if (!Equals(_coreGrid[col, i].Value, row[col])) _coreGrid[col, i].Value = row[col];
        }
        if (initializing) _coreGrid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells;
        int height = _coreGrid.Rows.Cast<DataGridViewRow>().Sum(row => Math.Max(row.Height, UiScale.Units(this, 28)))
            + _coreGrid.ColumnHeadersHeight + UiScale.Units(this, 8);
        if (_coreGrid.Parent is Panel host && height > 0 && host.Height != height)
        {
            host.MinimumSize = new Size(0, height);
            host.MaximumSize = new Size(host.MaximumSize.Width, height);
            host.Height = height;
        }
        if (previous >= 0 && previous < count && _coreGrid.CurrentRow?.Index != previous) _coreGrid.CurrentCell = _coreGrid[0, previous];
        if (first > 0 && first < count && _coreGrid.FirstDisplayedScrollingRowIndex != first)
            _coreGrid.FirstDisplayedScrollingRowIndex = first;
    }

}
