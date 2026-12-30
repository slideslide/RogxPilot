using System.Globalization;
using System.Text.Json.Nodes;

namespace RogxPowerDaemon;

internal readonly record struct PowerPoint(DateTimeOffset Time, double? Watts, string Action);

internal static class Readings
{
    internal static double? Number(JsonNode? value)
    {
        if (value is not JsonValue scalar) return null;
        return double.TryParse(scalar.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var result)
            && double.IsFinite(result) ? result : null;
    }

    internal static JsonNode? Node(string path)
    {
        JsonNode? node = PilotState.Data;
        foreach (string part in path.Split('.')) node = (node as JsonObject)?[part];
        return node;
    }

    internal static double? Value(string path) => Number(Node(path));
    internal static bool BatteryMode => PilotState.Get("PowerSource") == "BAT";
    internal static bool External => PilotState.Get("PowerSource") is "AC" or "PD";
    internal static bool Connected => PilotState.Data.Count != 0;
    internal static string Supply => PilotState.Get("PowerSource") switch
    {
        "AC" => "交流供电", "PD" => "USB-C 供电", "BAT" => "电池供电", _ => "供电待确认"
    };

    internal static int Preference => Value("Options.Bias") is double bias && bias is >= -2 and <= 2
        ? Math.Sign(bias) + 1 : -1;

    internal static float? Battery
    {
        get
        {
            if (Value("BatteryPercent") is double percent && percent is >= 0 and <= 100) return (float)percent;
            double? capacity = Value("Energy.FullWh"), left = Value("Energy.RemainingWh");
            if (capacity is > 0 && left is >= 0 && left <= capacity) return (float)Math.Round(100 * left.Value / capacity.Value);
            return null;
        }
    }

    private static bool ValidDirection => PilotState.Get("Energy.Quality", "valid") == "valid";
    internal static float? Watts => ValidDirection && BatteryMode && Value("Energy.ChargeWatts") is null or 0 &&
        Value("Energy.Watts") is double n && n is >= 0 and <= 250 ? (float)n : null;
    internal static double? ChargingWatts => ValidDirection && External && Value("Energy.Watts") is null or 0 &&
        Value("Energy.ChargeWatts") is double n && n is > 0 and <= 250 ? n : null;
    internal static int ChargeTarget
    {
        get
        {
            int manual = PilotState.GetInt("Options.ChargeLimit");
            if (manual is >= 60 and <= 100) return manual;
            return PilotState.GetInt("Diagnostics.ChargeTarget", PilotState.GetInt("Diagnostics.ChargeLimit"));
        }
    }

    internal static bool LimitAccepted => External && ChargeTarget > 0 &&
        PilotState.GetInt("Diagnostics.ChargeLimit") == ChargeTarget;
    internal static string ChargeStatus
    {
        get
        {
            if (!Connected) return "等待连接";
            if (PilotState.Get("OwnerMode") == "AcActive") return "奥创管理";
            string status = PilotState.Get("Diagnostics.ChargeStatus");
            if (status == "unmanaged") return "自动上限未启用";
            if (BatteryMode) return "接电后下发";
            if (!External) return "等待供电确认";
            return status switch
            {
                "rejected" => "驱动未接受",
                "retry" => "等待重试",
                "idle" when IdleOnPower => "尚未充电",
                _ when LimitAccepted => "驱动已接受",
                _ => "等待下发"
            };
        }
    }
    private static bool IdleOnPower => ValidDirection && Value("Energy.RawRateMw") == 0 &&
        Value("Energy.Watts") is null or 0 && Value("Energy.ChargeWatts") is null or 0;

    internal static string ExternalFlow
    {
        get
        {
            if (!External) return "";
            if (Node("Energy") == null) return Missing("Energy");
            double? charge = Value("Energy.ChargeWatts"), draw = Value("Energy.Watts");
            if (!ValidDirection || charge is < 0 or > 250 || draw is < 0 or > 250 || charge > 0 && draw > 0)
                return "电池方向待确认";
            if (charge > 0) return $"正在充电 {charge:0.0} W";
            if (draw > 0) return $"电池辅助供电 {draw:0.0} W";
            if (!IdleOnPower) return "等待电池更新";
            return PilotState.Get("Diagnostics.ChargeStatus") == "idle"
                ? "未充电    ·    请检查电池保养设置" : "未充放电";
        }
    }
    internal static string Percent => Battery is float charge ? $"{charge:0}%" : "电量待测";
    internal static string Power => Watts is float power ? $"{power:0.0} W" : External ? Supply : Missing("Energy");
    internal static string Missing(string key)
    {
        if (key == "Energy" && !ValidDirection)
            return PilotState.Get("Energy.Reason") switch
            {
                "waiting_for_rate" => "等待电池更新",
                "unexpected_sign" or "conflicting_flags" or "missing_direction" => "电池方向待确认",
                _ => "电池读数异常"
            };
        return PilotState.Get(key + "State") switch
        {
            "Stale" => "读数已过期", "Future" or "Invalid" or "Missing" => "采样时间异常", _ => "等待采样"
        };
    }

    internal static string Domain(string key)
    {
        if (Node("Sensors") == null) return Missing("Sensors");
        string prefix = "Sensors." + key;
        string quality = PilotState.Get(prefix + "Quality");
        string source = PilotState.Get(prefix + "Source", "");
        if (quality == "valid" && !string.IsNullOrWhiteSpace(source) && Value(prefix + "Watts") is double watts && watts is >= 0 and <= 300)
            return $"{watts:0.00} W · {source}";
        return quality switch
        {
            "unsupported" => "设备未提供该读数", "stale" => "读数已过期", "denied" => "读取权限受限",
            "invalid" or "valid" => "读数异常", "warming" => "正在采样", "paused" => "采样已暂停",
            "unverified" => PilotState.Get(prefix + "Reason") switch
            {
                "ambiguous_mapping" => "功率与电压映射冲突",
                "no_verified_domain" => "尚未确认独立功率来源",
                _ => "来源待核实"
            },
            _ => "尚未接入独立读数"
        };
    }

    internal static string Duration(double minutes)
    {
        var rounded = (int)Math.Round(minutes);
        if (rounded < 1) return "不足 1 分钟";
        if (rounded < 60) return $"{rounded} 分钟";
        return rounded % 60 == 0 ? $"{rounded / 60} 小时" : $"{rounded / 60} 小时 {rounded % 60} 分";
    }

    internal static string Forecast => ValidDirection && BatteryMode && Value("MinutesLeft") is double minutes && minutes is > 0 and < 100000
        ? "约 " + Duration(minutes) : External ? Supply : "正在估算";
    internal static string Readout => !Connected ? PilotState.SnapshotStatus : BatteryMode
        ? $"{Percent}   ·   {Forecast}   ·   {Power}" : $"{Percent}   ·   {Supply}";

    internal static string Age(string path)
    {
        if (!DateTimeOffset.TryParse(PilotState.Get(path), out var sampled)) return "采样时间待确认";
        if (PilotState.PreviewMode) return "模拟采样";
        double seconds = (DateTimeOffset.UtcNow - sampled).TotalSeconds;
        return seconds < -5 ? "采样时间异常" : seconds < 1 ? "刚刚采样" : $"{seconds:0} 秒前采样";
    }

    internal static List<PowerPoint> History(JsonNode? history)
    {
        var result = new List<PowerPoint>();
        if (history is not JsonArray samples) return result;
        foreach (var sample in samples.OfType<JsonObject>())
        {
            if (sample["Source"]?.ToString() is "AC" or "PD") { result.Clear(); continue; }
            if (!DateTimeOffset.TryParse(sample["SampledUtc"]?.ToString(), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var instant)) continue;
            if (result.Count > 0)
            {
                if (instant == result[^1].Time) continue;
                if (instant < result[^1].Time) result.Clear();
            }
            double? watts = Number(sample["Watts"]);
            string tier = sample["Tier"]?.ToString() is string raw ? Tier(raw) : "";
            result.Add(new PowerPoint(instant, watts is >= 0 and <= 250 ? watts : null, tier));
        }
        return result;
    }

    internal static float? HaloWatts()
    {
        if (Watts == null) return null;
        if (Value("Diagnostics.Endurance.DischargeWatts") is double average && average is > 0 and <= 250)
            return (float)average;
        var history = History(Node("History"));
        if (history.Count == 0 || !DateTimeOffset.TryParse(PilotState.Get("Energy.SampledUtc"), out var last)
            || history[^1].Time != last) return Watts;
        double sum = 0;
        int count = 0;
        for (int i = history.Count - 1; i >= 0 && count < 5; i--)
        {
            if (history[i].Watts is not double watts || (last - history[i].Time).TotalSeconds > 25) break;
            sum += watts;
            count++;
            last = history[i].Time;
        }
        return count > 0 ? (float)(sum / count) : Watts;
    }

    internal static DateTimeOffset? BoostEnd => DateTimeOffset.TryParse(PilotState.Get("Options.BoostUntilUtc"), out var end)
        && end > DateTimeOffset.UtcNow ? end.ToLocalTime() : null;
    internal static string Boost => !Connected ? "状态待确认" : BoostEnd is DateTimeOffset end ? $"限时释放至 {end:HH:mm}" : "未启用";
    internal static string ControlMode
    {
        get
        {
            if (!bool.TryParse(PilotState.Get("Options.Enabled"), out bool enabled)) return "";
            if (!enabled) return "pause";
            string mode = PilotState.Get("Options.Mode");
            return mode is "manual" or "auto" ? mode : "";
        }
    }
    internal static string ModeLabel => ControlMode switch
    {
        "auto" => "自动", "manual" => "手动", "pause" => "暂停", _ => "调度待确认"
    };

    internal static string Tier(string tier) => tier switch
    {
        "Fixed" or "0" => "固定档", "Idle" or "1" => "空闲", "Light" or "2" => "轻载",
        "Work" or "3" => "办公", "Compute" or "4" => "计算", "Graphics" or "5" => "图形", _ => "待确认"
    };

    internal static string CategoryName(string? category) => category switch
    {
        "game" => "游戏", "video" => "视频", "browser" => "浏览器",
        "development" => "开发", "remote" => "远程", "office" => "办公",
        "other" => "其他", _ => "分类未知"
    };

    internal static string Decision => PilotState.Get("Decision", "") switch
    {
        "" => "等待守护进程状态",
        var text when text.StartsWith("帧时间反馈") => "帧时间反馈 · " + Tier(PilotState.Get("LoadTier")),
        var text => text
    };

    internal static string Action => PilotState.Get("LastAction") switch
    {
        "StartupReclaimAC" or "ReclaimedAC" or "ReclaimedStrayAC" => "已接管电源管理",
        "StartupYieldAC" => "已交由奥创控制",
        "OwnershipPending" => "等待奥创服务停止",
        "Starting" => "正在启动",
        var action when action.StartsWith("Applied ") => "已应用" + Tier(action.Split(' ')[^1]) + "策略",
        var action when action.StartsWith("Incomplete ") => "部分设置未确认",
        var action when action.StartsWith("YieldToAC") => "已交由奥创控制",
        var action when action.StartsWith("TriggerSleep") => "已请求睡眠",
        _ => "尚无操作记录"
    };

    internal static bool AppPaused => Node("Options.PausedApps") is JsonArray apps &&
        apps.Any(item => item?.ToString() == PilotState.Get("AppId"));

    internal static string TaskHint
    {
        get
        {
            if (!Connected) return "等待连接";
            if (PilotClient.Legacy) return "计量请使用托盘菜单";
            if (PilotState.Get("Diagnostics.Learning.StorageError", "") is { Length: > 0 } error) return error;
            if (PilotState.GetBool("Diagnostics.Learning.Measuring")) return "完成相同工作量后确认，至少 30 秒";
            if (!PilotState.GetBool("Options.Learn")) return "本机学习已关闭";
            if (AppPaused) return "已暂停此应用的学习";
            if (PilotState.Get("Options.LearnMode") == "frozen") return "已冻结样本";
            if (!BatteryMode || !PilotState.GetBool("LidOpen")) return "离电开盖后可计量";
            if (Battery is null or <= 20) return "电量高于 20% 时可计量";
            if (!PilotState.GetBool("Options.Enabled") || PilotState.Get("Options.Mode") != "manual") return "先选择固定的手动档";
            if (PilotState.GetBool("Diagnostics.ThermalHold")) return "温度保护中";
            if (BoostEnd != null) return "等待限时释放结束";
            if (PilotState.GetBool("Diagnostics.BackgroundCritical")) return "正在保护重要任务";
            return PilotState.GetBool("Diagnostics.Learning.Eligible") ? "每组只记录相同工作量" : "等待应用和档位确认";
        }
    }

    internal static string TaskStatus
    {
        get
        {
            string status = PilotState.Get("Diagnostics.TaskStatus", "等待样本");
            foreach (string tier in new[] { "Fixed", "Idle", "Light", "Work", "Compute", "Graphics" })
                status = status.Replace(tier, Tier(tier), StringComparison.Ordinal);
            return status;
        }
    }

    internal static (double? Slow, double? Fast) FirmwareLimits
    {
        get
        {
            if (PilotState.Get("Sensors.Source") != "ZenStates.PowerTable" ||
                PilotState.Get("Sensors.Quality") is not ("valid" or "partial")) return default;
            static double? InWatts(string name) => PilotState.Get("Sensors.Units." + name) == "W" &&
                Value("Sensors." + name) is double w && w is >= 1 and <= 300 ? w : null;
            return (InWatts("SlowLimitW"), InWatts("FastLimitW"));
        }
    }

    // The ASUS request, the sampled SMU limits and the battery control check have different clocks.
    internal static string LimitReadout
    {
        get
        {
            var (slow, fast) = FirmwareLimits;
            string limits;
            if (Node("Sensors") == null) limits = Missing("Sensors");
            else if (slow == null && fast == null) limits = "等待固件上限读数";
            else
            {
                static string Format(double? value) => value is double w ? $"{w:0.#} W" : "—";
                limits = $"慢 {Format(slow)} · 快 {Format(fast)} · {Age("Sensors.SampledUtc")}";
            }
            return BatteryMode ? limits + Environment.NewLine + PptStatus : limits;
        }
    }

    internal static string PptStatus
    {
        get
        {
            if (!Connected) return "等待读数";
            if (!BatteryMode) return "离电时校验功率上限";
            string stamp = PilotState.Get("Diagnostics.PptReadUtc", "");
            var status = SnapshotFreshness.Check(stamp, DateTimeOffset.UtcNow);
            if (status.State == SnapshotAgeState.Stale) return "上次回读已过期";
            if (status.State != SnapshotAgeState.Fresh) return "等待功率上限回读";
            return PilotState.Get("Diagnostics.PptMatched").ToLowerInvariant() switch
            {
                "true" => "功率上限一致 · " + Age("Diagnostics.PptReadUtc"),
                "false" => "功率上限不匹配 · " + Age("Diagnostics.PptReadUtc"),
                _ => "暂时无法回读功率上限"
            };
        }
    }
    internal static string CoStatus => PilotState.Get("AppliedCoStatus") switch
    {
        "MP1_ACCEPTED_16_NO_READBACK" => "驱动已接受 · 无独立回读",
        "SMU_UNAVAILABLE" => "固件接口不可用", "UNSUPPORTED_PROFILE" => "设备未支持这组配置",
        "OK" or "Success" => "请求已接受", _ => "回读待确认"
    };

    internal static string Wake => PilotState.Get("WakeSource") switch
    {
        "activity" => "交互活动", "pilot" => "客户端设置", "lid" => "开合盖变化", "source" => "供电切换",
        "frames" => "新一批显示帧", "start" => "服务启动", "resume" => "恢复运行", "timer" => "定时检查", _ => "来源待确认"
    };

    internal static string LocationSourceLabel
    {
        get
        {
            if (!Connected) return "等待连接";
            string source = PilotState.Get("LocationSource", "");
            int count = (int)(Value("HomeSsidCount") ?? 0);
            string suffix = count > 0 ? $" · 已绑定 {count} 个" : "";
            return source switch
            {
                "manual_home" => "手动在家" + suffix,
                "manual_away" => "手动外出" + suffix,
                "config_home" => "配置固定在家",
                "config_away" => "配置固定外出",
                "ethernet" => "有线网络视作在家" + suffix,
                "wifi" => "家庭 Wi-Fi" + suffix,
                "away" => "未匹配家庭网络 · 外出" + suffix,
                _ => (PilotState.GetBool("IsHomeWifi") ? "在家" : "外出") + suffix
            };
        }
    }
}
