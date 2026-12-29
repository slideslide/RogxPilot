namespace RogxPowerDaemon;

internal sealed partial class CenterForm
{
    private const int NetworkPageSize = 3;
    private readonly List<(Panel Row, Label Name, Label Status, OrbitButton Join, OrbitButton Remove,
        OrbitButton Confirm, OrbitButton Cancel)> _networkRows = new();
    private TextBox _networkInput = null!;
    private Label _networkHint = null!;
    private Panel _networkEditor = null!;
    private OrbitButton _networkAdd = null!, _networkRetry = null!, _networkPrevious = null!, _networkNext = null!;
    private NetworkDirectory? _directory;
    private (Guid Service, long Config, long Connections)? _networkKey;
    private int _networkPage;
    private string? _pendingRemoval;
    private string _networkMessage = "";
    private (NetworkDirectory? List, int Page, string? Confirm, bool Writable, string Message)? _renderedNetworks;

    internal void ShowHomeNetworks()
    {
        SelectPage(2);
        ((FlowLayoutPanel)_body.Controls[2]).AutoScrollPosition = Point.Empty;
    }

    private Control BuildNetworks()
    {
        var card = Card("家庭网络");
        AddLive(card, "LocationStatus", "当前判定");
        card.Controls.Add(Row("位置模式",
            Option(OrbitGlyph.Auto, "自动判定（家庭 Wi-Fi 或有线网络）", () => Get("Options.LocationMode") == "auto",
                () => Style.Send(new { LocationMode = "auto" }), CanSetLocation),
            Option(OrbitGlyph.Home, "手动设为在家", () => Get("Options.LocationMode") == "home",
                () => Style.Send(new { LocationMode = "home" }), CanSetLocation),
            Option(OrbitGlyph.Forward, "手动设为外出", () => Get("Options.LocationMode") == "away",
                () => Style.Send(new { LocationMode = "away" }), CanSetLocation)));
        _networkInput = new TextBox
        {
            BorderStyle = BorderStyle.None, BackColor = Eclipse.Surface, ForeColor = Style.Fg,
            AccessibleName = "家庭 Wi-Fi 名称（SSID）"
        };
        _networkAdd = Symbol(OrbitGlyph.Plus, "添加家庭网络", () => ChangeNetwork(_networkInput.Text, true, typed: true));
        _networkEditor = new Panel { BackColor = Eclipse.Surface, Height = 46 };
        var prompt = Style.Label("添加 SSID", 9, false, Style.Dim);
        prompt.Click += (_, _) => _networkInput.Focus();
        _networkEditor.Controls.AddRange(new Control[] { prompt, _networkInput, _networkAdd });
        _networkEditor.Layout += (_, _) =>
        {
            prompt.Location = new Point(UiScale.Units(_networkEditor, 10), (_networkEditor.Height - prompt.Height) / 2);
            ArrangeNetworkLine(_networkEditor, _networkInput, _networkAdd, prompt.Right);
        };
        _networkEditor.MouseDown += (_, _) => _networkInput.Focus();
        _networkInput.TextChanged += (_, _) => UpdateNetworkHint();
        _networkInput.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            if (_networkAdd.Enabled) _networkAdd.PerformClick();
        };
        card.Controls.Add(_networkEditor);
        _networkHint = Style.Label("", 9, false, Style.Dim);
        _networkHint.UseMnemonic = false;
        card.Controls.Add(_networkHint);
        for (int i = 0; i < NetworkPageSize; i++) card.Controls.Add(BuildNetworkLine());
        _networkPrevious = Symbol(OrbitGlyph.Back, "上一页网络", () => MoveNetworks(-1));
        _networkNext = Symbol(OrbitGlyph.Forward, "下一页网络", () => MoveNetworks(1));
        _networkRetry = Symbol(OrbitGlyph.Refresh, "重新读取家庭网络", () => { _networkKey = null; RefreshNetworks(); });
        var pager = new Panel { Height = 46, Visible = false };
        pager.Controls.AddRange(new Control[] { _networkPrevious, _networkNext, _networkRetry });
        pager.Layout += (_, _) => _networkNext.Left = _networkPrevious.Width;
        card.Controls.Add(pager);
        return card;
    }

    private static bool CanSetLocation() => Readings.Node("Options.LocationMode") != null;

    private Panel BuildNetworkLine()
    {
        var line = new Panel { Height = 46 };
        var name = new Label { UseMnemonic = false, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
        var status = Style.Label("", 9, false, Style.Dim);
        status.AutoSize = false;
        status.TextAlign = ContentAlignment.MiddleRight;
        var join = Symbol(OrbitGlyph.Plus, "加入当前网络", () => ChangeNetwork(name.Text, true));
        var remove = Symbol(OrbitGlyph.Trash, "移出家庭网络", () => { _pendingRemoval = name.Text; RefreshNetworks(); });
        var confirm = Symbol(OrbitGlyph.Check, "确认移出", () => ChangeNetwork(name.Text, false));
        var cancel = Symbol(OrbitGlyph.Cancel, "取消移出", () => { _pendingRemoval = null; RefreshNetworks(); });
        line.Controls.AddRange(new Control[] { name, status, join, remove, cancel, confirm });
        line.Layout += (_, _) =>
        {
            var action = confirm.Visible ? confirm : join.Visible ? join : remove;
            ArrangeNetworkLine(line, name, action);
            cancel.SetBounds(action.Left - cancel.Width, action.Top, cancel.Width, cancel.Height);
            var end = confirm.Visible ? cancel.Left : action.Left;
            int w = Math.Min(end / 2, TextRenderer.MeasureText(status.Text, status.Font).Width + 6);
            status.SetBounds(end - w, 0, w, line.Height);
            name.Width = Math.Max(1, status.Left - name.Left - 4);
        };
        _networkRows.Add((line, name, status, join, remove, confirm, cancel));
        return line;
    }

    private static void ArrangeNetworkLine(Panel line, Control field, OrbitButton action, int prefix = 0)
    {
        action.Location = new Point(line.ClientSize.Width - action.Width, (line.Height - action.Height) / 2);
        int inset = prefix + UiScale.Units(line, 10);
        int height = field is TextBox text ? text.PreferredHeight : line.Height;
        field.SetBounds(inset, (line.Height - height) / 2, Math.Max(1, action.Left - inset), height);
    }

    private void MoveNetworks(int delta)
    {
        _pendingRemoval = null;
        _networkPage += delta;
        RefreshNetworks();
    }

    private async void ChangeNetwork(string name, bool add, bool typed = false)
    {
        if (_directory == null || !PilotClient.Writable || PilotState.Sending || !PilotOptions.ValidSsid(name)) return;
        if (!add && name != _pendingRemoval) return;
        _pendingRemoval = null;
        string? error = await PilotState.Send(new { HomeWifiSsid = name, TrustWifi = add });
        if (IsDisposed || error != null) return;
        if (typed && _networkInput.Text == name) _networkInput.Clear();
    }

    private void ForgetNetworkView()
    {
        _networkKey = null;
        _renderedNetworks = null;
        _directory = null;
        _networkPage = 0;
        _pendingRemoval = null;
        foreach (var item in _networkRows)
        {
            item.Name.Text = "";
            item.Join.AccessibleDescription = item.Remove.AccessibleDescription = null;
        }
    }

    private async void RefreshNetworks()
    {
        if (!Readings.Connected || !Guid.TryParse(Get("InstanceId"), out var instance) ||
            !long.TryParse(Get("ConfigRevision"), out var config) || !long.TryParse(Get("NetworkRevision"), out var revision))
        {
            ForgetNetworkView();
            _networkMessage = Readings.Connected ? "请升级守护服务至 3.1.1 以管理家庭网络" : "等待守护服务连接";
            RenderNetworks();
            return;
        }
        var key = (instance, config, revision);
        if (_networkKey != key)
        {
            _networkKey = key;
            _pendingRemoval = null;
            _directory = null;
            _networkMessage = "正在读取家庭网络…";
            try
            {
                var list = PilotClient.ReadNetworks();
                if (!list.IsCompleted) RenderNetworks();
                var result = await list;
                if (IsDisposed || _networkKey != key) return;
                if ((result.InstanceId, result.ConfigRevision, result.NetworkRevision) != key) throw new InvalidDataException();
                _directory = result;
                _networkMessage = "";
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException or
                TimeoutException or System.Text.Json.JsonException or InvalidDataException)
            {
                if (IsDisposed || _networkKey != key) return;
                _networkMessage = "名单读取失败，请检查操作账户后重试";
            }
        }
        RenderNetworks();
    }

    private void UpdateNetworkHint()
    {
        string name = _networkInput.Text;
        string warning = "";
        if (_directory != null && name.Length > 0)
        {
            if (!PilotOptions.ValidSsid(name)) warning = "请输入有效的 SSID，最多 32 个 UTF-8 字节";
            else if (_directory.Bound.Contains(name)) warning = "已在家庭网络中";
            else if (!HasSlot(name)) warning = "已添加 16 个网络，请先移出一个";
        }
        _networkAdd.Enabled = _directory != null && PilotClient.Writable && !PilotState.Sending && name.Length > 0 && warning == "";
        if (_pendingRemoval != null) warning = $"将「{_pendingRemoval}」移出家庭网络？";
        _networkHint.ForeColor = warning == "" ? Style.Dim : Style.Amber;
        _networkHint.Text = warning != "" ? warning : _networkMessage != "" ? _networkMessage :
            _directory?.Connected.Length == 0 ? "未检测到 Wi-Fi · 可手动添加" : "连接名单中的任一 Wi-Fi 即匹配家庭网络";
    }

    private bool HasSlot(string name) => _directory is { } list && (list.Slots > 0 || list.Restorable.Contains(name));

    private void RenderNetworks()
    {
        var directory = _directory;
        bool writable = directory != null && PilotClient.Writable && !PilotState.Sending;
        var view = (directory, _networkPage, _pendingRemoval, writable, _networkMessage);
        if (_renderedNetworks == view) return;
        _renderedNetworks = view;
        _networkInput.ReadOnly = !writable;
        UpdateNetworkHint();
        string[] names = directory == null ? Array.Empty<string>() : directory.Connected.Union(directory.Bound, StringComparer.Ordinal).ToArray();
        _networkPage = Math.Clamp(_networkPage, 0, Math.Max(0, (names.Length - 1) / NetworkPageSize));
        int first = _networkPage * NetworkPageSize;
        for (int i = 0; i < _networkRows.Count; i++)
        {
            var item = _networkRows[i];
            if (first + i >= names.Length || directory == null)
            {
                item.Row.Visible = false;
                item.Name.Text = "";
                continue;
            }
            string name = names[first + i];
            bool bound = directory.Bound.Contains(name), connected = directory.Connected.Contains(name);
            bool confirm = _pendingRemoval == name && bound;
            item.Name.Text = name;
            item.Join.AccessibleDescription = item.Remove.AccessibleDescription = name;
            item.Status.Text = confirm ? "确认移出？" : !bound ? "当前 · 加入" : connected ? "当前 · 已绑定" : "已绑定";
            item.Status.ForeColor = confirm ? Style.Amber : connected ? Style.Fg : Style.Dim;
            item.Join.Visible = !bound;
            item.Remove.Visible = bound && !confirm;
            item.Confirm.Visible = item.Cancel.Visible = confirm;
            item.Join.Enabled = writable && HasSlot(name);
            item.Remove.Enabled = item.Confirm.Enabled = writable;
            item.Row.Visible = true;
            item.Row.PerformLayout();
        }
        bool paged = names.Length > NetworkPageSize;
        _networkPrevious.Enabled = first > 0;
        _networkNext.Enabled = first + NetworkPageSize < names.Length;
        _networkPrevious.Visible = _networkNext.Visible = paged;
        _networkRetry.Visible = directory == null && _networkKey != null;
        _networkRetry.Parent!.Visible = paged || directory == null && _networkKey != null;
    }
}
