using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RogxPowerDaemon;

internal readonly record struct SettingResult(string? Error, string? Notice = null);

internal static class PilotClient
{
    private const int Protocol = 2;
    internal static bool Legacy => Readings.Node("Protocol") == null && PilotState.Get("Version") == "3.0";
    internal static bool Writable => Readings.Connected && (PilotState.PreviewMode || Legacy ||
        PilotState.GetInt("Protocol", -1) == Protocol && PilotState.GetBool("Diagnostics.ControlReady") &&
        Guid.TryParse(PilotState.Get("InstanceId"), out _) && long.TryParse(PilotState.Get("ConfigRevision"), out _));
    private static async Task<JsonObject> Exchange(object request)
    {
        using var pipe = new NamedPipeClientStream(".", "RogxPilot.v3", PipeDirection.InOut, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await pipe.ConnectAsync(deadline.Token);
        await pipe.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request) + "\n"), deadline.Token);
        using var input = new StreamReader(pipe);
        return ParseReply(await input.ReadLineAsync().WaitAsync(deadline.Token));
    }

    internal static async Task<NetworkDirectory> ReadNetworks()
    {
        if (PilotState.PreviewMode) return PilotState.PreviewNetworks();
        var reply = await Exchange(new { ReadHomeNetworks = true });
        var list = reply.Deserialize<NetworkDirectory>();
        if (list is not { Ok: true, Bound: not null, Connected: not null, Restorable: not null } ||
            list.Bound.Concat(list.Connected).Any(name => !PilotOptions.ValidSsid(name))) throw new InvalidDataException();
        return list;
    }

    internal static JsonObject ParseReply(string? line)
    {
        if (line == null) throw new EndOfStreamException();
        if (JsonNode.Parse(line) is not JsonObject reply || reply["Ok"] is not JsonValue ok || !ok.TryGetValue<bool>(out _))
            throw new JsonException("缺少有效的设置回执");
        return reply;
    }

    internal static SettingResult? CheckReceipt(JsonObject state, Guid instance, Guid request, long expected)
    {
        if (state.Count == 0) return null;
        if (!Guid.TryParse(state["InstanceId"]?.ToString(), out var current) || current != instance)
            return new("服务已重启，请核对当前设置");
        if (!long.TryParse(state["ConfigRevision"]?.ToString(), out var revision) || revision < expected) return null;
        var receipt = state["LastCommand"] as JsonObject;
        if (revision != expected || !Guid.TryParse(receipt?["RequestId"]?.ToString(), out var id) || id != request)
            return new("当前设置已被更新，请重新核对");
        if (receipt?["Status"]?.ToString() != "accepted" || receipt["Ok"]?.ToString().ToLowerInvariant() != "true" ||
            !long.TryParse(receipt["ConfigRevision"]?.ToString(), out long recorded) || recorded != expected ||
            !Guid.TryParse(receipt["InstanceId"]?.ToString(), out var acceptedBy) || acceptedBy != instance)
            return new("设置回执不完整，请核对当前状态");
        var fields = receipt?["Fields"] as JsonArray;
        bool Has(string key) => fields?.Any(field => field?.ToString() == key) == true;
        if (Has("ForgetApp")) return new(null, "已清除此应用的本机学习记录");
        if (Has("ClearChart")) return new(null, "已清除放电历史");
        if (Has("Task")) return new(null, "已处理计量请求 · 详见应用策略");
        if (Has("ResetPerCore")) return new(null, "已请求逐核回退 · 详见诊断");
        if (Has("LocationMode")) return new(null, "位置判定模式已更新");
        if (Has("HomeWifiSsid") && Has("TrustWifi")) return new(null, "家庭网络已更新");
        if (state["OwnerMode"]?.ToString() == "AcActive") return new(null, "已保存 · 当前由奥创管理");
        if (state["OwnerMode"]?.ToString() != "DaemonOwned") return new(null, "已保存 · 等待控制权确认");
        if (Has("RefreshHz")) return new(null, "设置已保存 · 等待显示器确认");
        if (Has("ChargeLimit"))
        {
            var diagnostics = state["Diagnostics"] as JsonObject;
            var charge = diagnostics?["ChargeLimit"]?.ToString();
            var target = (state["Options"] as JsonObject)?["ChargeLimit"]?.ToString();
            var status = diagnostics?["ChargeStatus"]?.ToString();
            if (status == "unmanaged") return new(null, "已保存 · 自动上限未启用");
            if (state["PowerSource"]?.ToString() == "BAT") return new(null, "已保存 · 接电后下发上限");
            if (status == "retry") return new(null, "已保存 · 驱动未接受，稍后重试");
            if (status == "rejected") return new(null, "已保存 · 驱动未接受，请重新提交");
            if (target == "0") return new(null, "已保存 · 跟随场景调整上限");
            return new(null, charge != null && charge == target ? "驱动已接受上限 · 请查看充电状态" : "已保存 · 充电请求待确认");
        }
        if (bool.TryParse((state["Diagnostics"] as JsonObject)?["ThermalHold"]?.ToString(), out bool held) && held) return new(null, "已保存 · 温度保护优先");
        if (Has("Bias") || Has("ManualTier") || Has("BoostMinutes"))
        {
            if (state["Options"] is JsonObject options)
            {
                if (Has("BoostMinutes") && options["BoostUntilUtc"] == null) return new(null, "限时释放已取消");
                if (bool.TryParse(options["Enabled"]?.ToString(), out bool enabled) && !enabled) return new(null, "已保存 · 自动调度已暂停");
                if (Has("Bias") && options["Mode"]?.ToString() == "manual") return new(null, "已保存 · 恢复自动后使用");
            }
            if (state["PowerSource"]?.ToString() is not ("AC" or "PD" or "BAT")) return new(null, "已保存 · 等待供电状态确认");
            if (bool.TryParse(state["LidKnown"]?.ToString(), out bool known) && !known ||
                !bool.TryParse(state["LidOpen"]?.ToString(), out bool open))
                return new(null, "已保存 · 等待开合盖确认");
            if (state["PowerSource"]?.ToString() != "BAT" || !open) return new(null, "已保存 · 离电开盖时使用");
            if (!int.TryParse(state["BatteryPercent"]?.ToString(), out int percent) || percent is < 0 or > 100)
                return new(null, "已保存 · 等待电量确认");
            if (percent <= 20)
                return new(null, "已保存 · 低电量保护优先");
        }
        return new(null, "服务已确认设置");
    }

    internal static async Task<SettingResult> Send(object patch, Guid request)
    {
        try
        {
            if (!Writable) return new("控制接口不可用 · 只读模式");
            if (Legacy)
            {
                var reply = await Exchange(patch);
                return reply["Ok"]?.GetValue<bool>() == true ? new(null, "旧版服务已受理") : new(reply["Error"]?.ToString() ?? "未收到有效回复");
            }
            if (!Guid.TryParse(PilotState.Get("InstanceId"), out var instance) ||
                !long.TryParse(PilotState.Get("ConfigRevision"), out var expected)) return new("服务版本信息不完整");
            JsonObject answer;
            try
            {
                answer = await Exchange(new { Protocol, InstanceId = instance, RequestId = request, ExpectedRevision = expected, Patch = patch });
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or JsonException)
            {
                // A lost reply is not permission to repeat an action. Query the same request once.
                answer = await Exchange(new { Protocol, InstanceId = instance, RequestId = request });
            }
            if (answer["Ok"]?.GetValue<bool>() != true) return new(answer["Error"]?.ToString() ?? "未收到有效回复");
            if (answer["Status"]?.ToString() == "superseded") return new("当前设置已被更新，请重新核对");
            if (answer["Status"]?.ToString() != "accepted" || !Guid.TryParse(answer["RequestId"]?.ToString(), out var id) || id != request ||
                !Guid.TryParse(answer["InstanceId"]?.ToString(), out var owner) || owner != instance ||
                !long.TryParse(answer["ConfigRevision"]?.ToString(), out var version) || version != expected + 1)
                return new("回执与本次设置不符");
            PilotState.Notify("已受理 · 正在核对设置");
            var ready = new TaskCompletionSource<SettingResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Observe()
            {
                var result = CheckReceipt(PilotState.Data, instance, request, version);
                if (result.HasValue) ready.TrySetResult(result.Value);
            }
            PilotState.Changed += Observe;
            try
            {
                PilotState.RefreshSync();
                Observe();
                // Widget-only mode has no continuous file subscription.
                if (await Task.WhenAny(ready.Task, Task.Delay(1200)) == ready.Task) return await ready.Task;
                PilotState.RefreshSync();
                if (await Task.WhenAny(ready.Task, Task.Delay(3500)) == ready.Task) return await ready.Task;
                PilotState.RefreshSync();
                return ready.Task.IsCompleted ? await ready.Task : new("服务已受理 · 暂未收到新状态");
            }
            finally { PilotState.Changed -= Observe; }
        }
        catch (Exception e) when (e is IOException or JsonException or OperationCanceledException or InvalidOperationException or UnauthorizedAccessException)
        { return new("守护服务暂时不可用，请稍后再试"); }
    }
}
