using System.Text.Json;
using System.Text.Json.Nodes;

namespace RogxPowerDaemon;

// Retain only the fields involved in this client's reversible edits, never a copy of all options.
internal sealed record SettingUndo(string Scene, JsonElement Before, JsonElement After, string Description)
{
    private static string Describe(JsonElement patch)
    {
        string First(string name) => patch.TryGetProperty(name, out var value) ? value.ToString() : "";
        string OnOff(string name) => First(name) == "True" ? "开启" : "关闭";
        string Unit(string name, string unit) => First(name) == "0" ? "自动" : First(name) + unit;
        if (First("Scene") != "") return "场景偏好 " + First("SceneBias");
        if (First("Enabled") != "") return First("Enabled") == "False" ? "暂停调度" : First("Mode") switch
        {
            "auto" => "自动调度",
            "manual" when First("ManualTier") != "" => "手动 · " + Readings.Tier(First("ManualTier")),
            "manual" => "手动调度", _ => "启用调度"
        };
        if (First("ObserveFrames") != "") return First("ObserveFrames") == "True" ? "仅观察帧时间" :
            First("AdaptiveFrames") == "True" ? "按帧时间调档" : "关闭帧采集";
        return patch.EnumerateObject().First().Name switch
        {
            "Bias" => First("Bias") switch { "-2" => "续航优先", "-1" => "偏向续航", "0" => "均衡", "1" => "偏向性能", _ => "性能优先" },
            "TargetMinutes" => "目标续航 " + Unit("TargetMinutes", " 分钟"),
            "ChargeLimit" => "充电上限 " + Unit("ChargeLimit", "%"),
            "RefreshHz" => "刷新率 " + Unit("RefreshHz", " Hz"),
            "TargetFps" => "目标帧率 " + First("TargetFps"),
            "Learn" => OnOff("Learn") + "本机学习",
            "LearnMode" => First("LearnMode") switch { "frozen" => "冻结学习", "observe" => "仅观察学习", _ => "自适应学习" },
            "TaskSeries" => "任务第 " + First("TaskSeries") + " 组",
            "SoftPlacement" => OnOff("SoftPlacement") + "软调度",
            "EcoBackground" => OnOff("EcoBackground") + "后台节能",
            "LocationMode" => First("LocationMode") switch { "home" => "手动在家", "away" => "手动外出", _ => "自动位置判定" },
            _ => "上次设置"
        };
    }

    internal static SettingUndo? Capture(JsonElement patch, JsonObject? options)
    {
        if (options == null || patch.ValueKind != JsonValueKind.Object) return null;
        var old = new JsonObject();
        string scene = "";
        if (patch.TryGetProperty("Scene", out var name))
        {
            if (name.ValueKind != JsonValueKind.String || options["SceneBiases"] is not JsonObject scenes ||
                !patch.TryGetProperty("SceneBias", out _) || patch.EnumerateObject().Count() != 2) return null;
            scene = name.GetString()!;
            old["Scene"] = scene;
            old["SceneBias"] = JsonNode.Parse(scenes[scene]?.ToJsonString() ?? "0");
        }
        else foreach (var field in patch.EnumerateObject())
        {
            if (field.Name is not ("Enabled" or "Mode" or "ManualTier" or "Bias" or "TargetMinutes" or
                "ChargeLimit" or "RefreshHz" or "TargetFps" or "Learn" or "LearnMode" or "TaskSeries" or
                "ObserveFrames" or "AdaptiveFrames" or "EcoBackground" or "SoftPlacement" or "LocationMode")) return null;
            if (options[field.Name] is not JsonValue original) return null;
            old[field.Name] = JsonNode.Parse(original.ToJsonString());
        }
        var before = JsonSerializer.SerializeToElement(old);
        try { new PilotOptions().Merge(before); }
        catch (Exception e) when (e is InvalidDataException or InvalidOperationException or FormatException) { return null; }
        if (before.GetRawText() == patch.GetRawText()) return null;
        return new(scene, before, patch, Describe(before));
    }

    internal bool Matches(JsonObject? options)
    {
        if (options == null) return false;
        if (Scene.Length > 0) return options["SceneBiases"] is JsonObject scenes &&
            scenes[Scene]?.ToJsonString() == After.GetProperty("SceneBias").GetRawText();
        return After.EnumerateObject().All(field => options[field.Name]?.ToJsonString() == field.Value.GetRawText());
    }
}

// A new service instance, a lost snapshot or another client's edit invalidates the whole local chain.
internal sealed class UndoHistory
{
    private readonly Dictionary<string, SettingUndo> _edits = new();
    private Guid _instance, _request;
    private long _revision;

    internal void Clear() => _edits.Clear();

    internal SettingUndo? Get(string scene = "")
    {
        if (PilotState.Sending || !_edits.TryGetValue(scene, out var saved)) return null;
        if (PilotClient.Writable && !PilotClient.Legacy && PilotState.GetInt("Protocol") == 2 &&
            PilotClient.CheckReceipt(PilotState.Data, _instance, _request, _revision) is { Error: null } &&
            saved.Matches(PilotState.Data["Options"] as JsonObject)) return saved;
        Clear();
        return null;
    }

    internal void Confirm(Guid instance, Guid request, long previous, SettingUndo? candidate, SettingUndo? restoring)
    {
        if (instance == Guid.Empty || previous is < 0 or long.MaxValue ||
            PilotClient.CheckReceipt(PilotState.Data, instance, request, previous + 1) is not { Error: null })
        {
            Clear();
            return;
        }
        if (_instance != instance || previous != _revision) Clear();
        (_instance, _request, _revision) = (instance, request, previous + 1);
        _edits.Remove("");
        if (restoring != null) _edits.Remove(restoring.Scene);
        else if (candidate != null && candidate.Matches(PilotState.Data["Options"] as JsonObject))
            _edits[candidate.Scene] = candidate;
    }
}
