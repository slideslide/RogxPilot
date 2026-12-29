using System.Text.Json.Nodes;

namespace RogxPowerDaemon;

// Observed transitions only. A tray-only client neither samples nor listens for new snapshots.
internal sealed class DecisionTrail
{
    internal sealed record Entry(DateTimeOffset Time, bool Setting, bool Protection, bool Connection,
        string Source, string Load, string Intent, string Result, string Response);

    private sealed record Policy(Guid Instance, long Revision, string Supply, string Lid, string Owner,
        string Category, string Intent, string Rule, string Tier, string Reason, string Protection, bool? Accepted,
        double? Slow, double? Fast, string Check);

    private readonly List<Entry> _entries = new(48);
    private Policy? _previous;
    private DateTimeOffset? _lastSample;
    private bool _offline;
    internal IReadOnlyList<Entry> Entries => _entries;

    internal void Clear()
    {
        _entries.Clear();
        _previous = null;
        _lastSample = null;
        _offline = false;
    }

    private void Append(Entry entry)
    {
        if (_entries.Count == 48) _entries.RemoveAt(0);
        _entries.Add(entry);
    }

    internal void Disconnect(DateTimeOffset now)
    {
        if (_offline) return;
        _offline = true;
        Append(new Entry(now, false, false, true, PilotState.SnapshotStatus, "—", "—", "等待重新连接", "无新读数"));
    }

    private static string Intent()
    {
        switch (Readings.ControlMode)
        {
            case "": return "设置待确认";
            case "pause": return "暂停调度";
            case "manual": return "手动 · " + Readings.Tier(PilotState.Get("Options.ManualTier"));
        }
        return PilotState.GetInt("Options.Bias", int.MinValue) switch
        {
            -2 => "自动 · 续航优先", -1 => "自动 · 偏向续航", 0 => "自动 · 均衡",
            1 => "自动 · 偏向性能", 2 => "自动 · 性能优先", _ => "偏好待确认"
        };
    }

    private static string SettingName(Policy current)
    {
        if (!long.TryParse(PilotState.Get("LastCommand.ConfigRevision"), out long revision) || revision != current.Revision ||
            !Guid.TryParse(PilotState.Get("LastCommand.InstanceId"), out var instance) || instance != current.Instance ||
            PilotState.Get("LastCommand.Status") != "accepted" || !PilotState.GetBool("LastCommand.Ok")) return "设置变化";
        return FieldLabel((Readings.Node("LastCommand.Fields") as JsonArray)?.FirstOrDefault()?.ToString());
    }

    private static string FieldLabel(string? name) => name switch
    {
        "Bias" => "偏好调整", "Mode" or "Enabled" or "ManualTier" => "调度方式",
        "TargetMinutes" => "目标续航", "ChargeLimit" => "充电上限", "RefreshHz" => "刷新率",
        "TargetFps" or "ObserveFrames" or "AdaptiveFrames" => "游戏策略",
        "Learn" or "LearnMode" or "TaskSeries" or "LearningApp" => "学习设置", "Task" => "任务计量",
        "ForgetApp" => "清除应用记录", "AppId" or "PlacementApp" => "应用策略",
        "BoostMinutes" => "限时释放", "Scene" => "场景调整", "ClearChart" => "清除历史",
        "ResetPerCore" => "逐核回退", "EcoBackground" => "后台节能", "SoftPlacement" => "软调度",
        "LocationMode" => "位置覆写", "HomeWifiSsid" or "TrustWifi" => "家庭网络", _ => "设置变化"
    };

    private static string Protection()
    {
        if (PilotState.GetBool("Diagnostics.ThermalHold")) return "温升保护";
        if (Readings.BatteryMode && PilotState.GetBool("LidOpen") && Readings.Battery is <= 20) return "低电量";
        if (PilotState.GetBool("Diagnostics.Blocked")) return "逐核保护";
        if (PilotState.Get("OwnerMode") == "AcActive") return "奥创管理";
        return "";
    }

    private static string Load()
    {
        string Busy(string key) => Readings.Value(key) is double value && value is >= 0 and <= 100
            ? $"{value:0.#}%" : "—";
        return $"CPU {Busy("CpuBusyPercent")} · 3D {Busy("GpuBusyPercent")} · 计算 {Busy("ComputeBusyPercent")} · 视频 {Busy("VideoBusyPercent")}";
    }

    private static string LimitCheck(DateTimeOffset time)
    {
        if (!Readings.BatteryMode || PilotState.Get("OwnerMode") != "DaemonOwned") return "";
        var check = SnapshotFreshness.Check(PilotState.Get("Diagnostics.PptReadUtc", ""), time);
        if (check.State == SnapshotAgeState.Stale) return "校验已过期";
        if (check.State != SnapshotAgeState.Fresh || check.Age < TimeSpan.Zero ||
            !bool.TryParse(PilotState.Get("Diagnostics.PptMatched"), out bool matched)) return "待校验";
        return matched ? "上限一致" : "上限不匹配";
    }

    private static string Response(Policy state)
    {
        string result = state.Owner switch
        {
            "AcActive" => "奥创管理", "DaemonOwned" when state.Accepted == true => "配置已接受",
            "DaemonOwned" => "写入未确认", _ => "等待控制权"
        };
        if (state.Check.Length > 0) result += " · " + state.Check;
        if (state.Slow == null && state.Fast == null) return result + " · 固件上限待测";
        string Watts(double? n) => n is double watts ? $"{watts:0.#} W" : "—";
        string stamp = DateTimeOffset.TryParse(PilotState.Get("Sensors.SampledUtc"), out var sampled)
            ? $"{sampled:HH:mm:ss zzz}" : "采样时间待确认";
        return $"{result} · 慢 {Watts(state.Slow)} / 快 {Watts(state.Fast)}（{stamp}）";
    }

    internal void Observe()
    {
        if (!DateTimeOffset.TryParse(PilotState.Get("UpdatedAt"), out var time)) return;
        Guid.TryParse(PilotState.Get("InstanceId"), out var instance);
        long.TryParse(PilotState.Get("ConfigRevision"), out long revision);
        var (slow, fast) = Readings.FirmwareLimits;
        bool? accepted = bool.TryParse(PilotState.Get("ProfileAccepted"), out bool ok) ? ok : null;
        string lid = !PilotState.GetBool("LidKnown", true) || !bool.TryParse(PilotState.Get("LidOpen"), out bool open)
            ? "开合盖待确认" : open ? "开盖" : "合盖";
        var current = new Policy(instance, revision, Readings.Supply, lid, PilotState.Get("OwnerMode"),
            Readings.CategoryName(PilotState.Get("Category")), Intent(), Readings.Tier(PilotState.Get("Diagnostics.RuleTier")),
            Readings.Tier(PilotState.Get("LoadTier")), Readings.Decision, Protection(), accepted, slow, fast, LimitCheck(time));
        var previous = _previous;
        var gap = time - _lastSample;
        _lastSample = time;
        string boundary = previous != null && previous.Instance != instance ? "服务实例变化" :
            _offline ? "重新连接" : previous == null ? "开始观察" : gap?.TotalSeconds switch
            {
                < 0 => "采样时间回退", > 18 => "观察间隔过长", _ => ""
            };
        if (current == previous && boundary.Length == 0) return;
        _offline = false;
        _previous = current;
        bool setting = previous != null && previous.Instance == instance && previous.Revision != revision;
        bool protection = current.Protection.Length > 0 || previous?.Protection.Length > 0;
        string trigger = boundary.Length > 0 ? boundary : setting ? SettingName(current) : Readings.Wake;
        string source = $"{trigger} · {current.Supply} · {lid} · {current.Category}";
        string reason = current.Protection;
        if (reason.Length == 0 || current.Reason.Contains(reason)) reason = current.Reason;
        else reason += " · " + current.Reason;
        string tier = current.Rule != "待确认" && current.Rule != current.Tier
            ? $"{current.Rule} → {current.Tier}" : current.Tier;
        Append(new Entry(time, setting, protection, boundary.Length > 0, source, Load(), current.Intent,
            tier + " · " + reason, Response(current)));
    }
}
