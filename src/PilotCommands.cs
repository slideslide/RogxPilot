using System.Text.Json;

namespace RogxPowerDaemon;

internal sealed class BoostWindow
{
    private DateTime? _until;
    private long _deadline;

    public bool Active(DateTime? until, DateTime now, long tick)
    {
        if (until != _until)
        {
            _until = until;
            _deadline = until.HasValue ? tick + (long)Math.Clamp((until.Value - now).TotalMilliseconds, 0, 3600000) : tick;
        }
        if (!until.HasValue || until.Value <= now) _deadline = tick;
        return _deadline > tick;
    }
}

internal sealed record PilotReply(bool Ok, string Error, Guid InstanceId, Guid? RequestId,
    long ConfigRevision, string Status, string[] Fields);

// Commands and controller ticks share the engine gate. Queries never schedule a hardware write.
internal sealed class PilotCommands
{
    public const int Protocol = 2;
    private readonly string _file;
    private readonly Dictionary<Guid, (string Patch, PilotReply Reply)> _recent = new();
    private readonly Queue<Guid> _order = new();
    public Guid InstanceId { get; } = Guid.NewGuid();
    public PilotOptions Current { get; private set; }
    public PilotReply Last { get; private set; }
    public long ConfigRevision { get; private set; }

    private readonly string[] _baseline;
    private string[] _connected = Array.Empty<string>();
    public long NetworkRevision { get; private set; }

    public PilotCommands(string file, PilotOptions options, string[] baseline = null)
    {
        _file = file;
        _baseline = baseline ?? Array.Empty<string>();
        Current = options;
    }

    public void ObserveNetworks(string[] connected)
    {
        if (_connected.SequenceEqual(connected, StringComparer.Ordinal)) return;
        _connected = connected;
        NetworkRevision++;
    }

    // Read only, on the same operator-only pipe as settings. Never attach names to receipts.
    public NetworkDirectory ReadNetworks() => new(true, InstanceId, ConfigRevision, NetworkRevision,
        Current.HomeNetworks(_baseline), _connected, _baseline.Intersect(Current.ExcludedHomeSsids, StringComparer.Ordinal).ToArray(),
        PilotOptions.MaxExtraNetworks - Current.ExtraHomeSsids.Count);

    public PilotOptions GetEffectiveOptions(BoostWindow boost, DateTime utc, long tick)
    {
        if (!boost.Active(Current.BoostUntilUtc, utc, tick) && Current.BoostUntilUtc != null)
        {
            Current = Current with { BoostUntilUtc = null };
            ConfigRevision++;
            try { Save(Current); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Logger.Warn($"Expired boost could not be cleared on disk: {e.GetType().Name}");
            }
        }
        return Current;
    }

    private void Save(PilotOptions options)
    {
        string temporary = _file + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(options));
            File.Move(temporary, _file, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public PilotReply Handle(JsonElement root, Action<string> task, Action<bool> applied,
        Action<string> forget = null, Action clearChart = null)
    {
        Guid? requestId = null;
        PilotReply Reject(string message) => new(false, message, InstanceId, requestId, ConfigRevision, "rejected", Array.Empty<string>());
        if (root.ValueKind != JsonValueKind.Object) return Reject("请求格式无效");
        JsonElement patch = root;
        if (root.TryGetProperty("Protocol", out var version))
        {
            if (root.TryGetProperty("RequestId", out var id) && id.ValueKind == JsonValueKind.String &&
                id.TryGetGuid(out var parsed) && parsed != Guid.Empty) requestId = parsed;
            if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var protocol) || protocol != Protocol)
                return Reject("控制协议版本不兼容");
            if (!root.TryGetProperty("InstanceId", out var instance) || instance.ValueKind != JsonValueKind.String ||
                !instance.TryGetGuid(out var owner) || owner != InstanceId) return Reject("服务已重启，请刷新后重试");
            if (!requestId.HasValue) return Reject("缺少请求编号");
            bool query = !root.TryGetProperty("Patch", out patch);
            long expected = 0;
            if (root.EnumerateObject().Count() != (query ? 3 : 5) || !query &&
                (!root.TryGetProperty("ExpectedRevision", out var revision) || revision.ValueKind != JsonValueKind.Number ||
                !revision.TryGetInt64(out expected))) return Reject("请求字段无效");
            if (_recent.TryGetValue(requestId.Value, out var previous))
            {
                if (!query && previous.Patch != patch.GetRawText()) return Reject("请求编号已使用");
                return previous.Reply.ConfigRevision == ConfigRevision ? previous.Reply :
                    previous.Reply with { Status = "superseded" };
            }
            if (query) return Reject("没有这次请求的记录");
            if (expected != ConfigRevision) return Reject("设置已变更，请核对后重试");
        }
        if (patch.ValueKind != JsonValueKind.Object) return Reject("设置格式无效");
        var fields = patch.EnumerateObject().Select(field => field.Name).ToArray();
        bool reset = fields.Length == 1 && patch.TryGetProperty("ResetPerCore", out var flag) && flag.ValueKind == JsonValueKind.True;
        try
        {
            if (fields.Length == 1 && patch.TryGetProperty("Task", out var command))
            {
                if (task == null || command.ValueKind != JsonValueKind.String || command.GetString() is not ("start" or "complete" or "cancel"))
                    return Reject("任务操作无效");
                task(command.GetString());
            }
            else if (fields.Length == 1 && patch.TryGetProperty("ForgetApp", out var app))
            {
                if (!requestId.HasValue || forget == null || app.ValueKind != JsonValueKind.String || !PilotOptions.ValidApp(app.GetString()))
                    return Reject("请重新选择应用后再删除");
                forget(app.GetString());
            }
            else if (fields.Length == 1 && patch.TryGetProperty("ClearChart", out var clear))
            {
                if (!requestId.HasValue || clearChart == null || clear.ValueKind != JsonValueKind.True) return Reject("清除历史请求无效");
                clearChart();
            }
            else if (!reset)
            {
                var next = Current.Merge(patch, _baseline);
                if (patch.TryGetProperty("BoostMinutes", out _) && next.BoostUntilUtc.HasValue && Current.BoostUntilUtc > DateTime.UtcNow)
                    return Reject("限时释放已在运行，请先取消");
                Save(next);
                Current = next;
            }
        }
        catch (InvalidOperationException) when (fields.Length == 1 && fields[0] == "Task")
        {
            return Reject("任务条件已变化，请核对当前应用、供电和采样时长");
        }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or FormatException or ArgumentException)
        {
            return Reject("设置值无效，请检查后重试");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return Reject("无法保存，请检查本机数据目录");
        }
        Last = new PilotReply(true, "", InstanceId, requestId, ++ConfigRevision, "accepted", fields);
        if (requestId is Guid key)
        {
            if (_order.Count == 64) _recent.Remove(_order.Dequeue());
            _recent.Add(key, (patch.GetRawText(), Last));
            _order.Enqueue(key);
        }
        // A wake-up failure cannot roll back the persisted change or erase its receipt.
        try { applied(reset); }
        catch (Exception e) { Logger.Warn($"Pilot notification: {e.GetType().Name}"); }
        return Last;
    }
}
