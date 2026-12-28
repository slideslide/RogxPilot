using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RogxPowerDaemon;

internal sealed record PilotOptions
{
    public bool Enabled { get; init; } = true;
    public string Mode { get; init; } = "auto";
    public string ManualTier { get; init; } = "Work";
    public int Bias { get; init; }
    public int TargetMinutes { get; init; }
    public int ChargeLimit { get; init; }
    public int RefreshHz { get; init; }
    public int TargetFps { get; init; } = 60;
    public DateTime? BoostUntilUtc { get; init; }
    public bool Learn { get; init; }
    public bool SoftPlacement { get; init; }
    public HashSet<string> PlacementApps { get; init; } = new();
    public bool AdaptiveFrames { get; init; }
    public bool EcoBackground { get; init; }
    public Dictionary<string, int> SceneBiases { get; init; } = new();
    public Dictionary<string, string> Corrections { get; init; } = new();

    public PilotOptions Merge(JsonElement update)
    {
        var next = this;
        string scene = null, feedback = null, app = null;
        int? offset = null;
        string placement = null;
        bool? allow = null;
        var keys = new HashSet<string>();
        foreach (var field in update.EnumerateObject())
        {
            if (!keys.Add(field.Name)) throw new InvalidDataException();
            var value = field.Value;
            switch (field.Name)
            {
                case "Mode" when value.GetString() is "manual" or "auto": next = next with { Mode = value.GetString() }; break;
                case "ManualTier" when value.GetString() is "Idle" or "Light" or "Work" or "Compute" or "Graphics":
                    next = next with { ManualTier = value.GetString() };
                    break;
                case "Enabled": next = next with { Enabled = value.GetBoolean() }; break;
                case "Learn": next = next with { Learn = value.GetBoolean() }; break;
                case "SoftPlacement": next = next with { SoftPlacement = value.GetBoolean() }; break;
                case "PlacementApp": placement = value.GetString() ?? throw new InvalidDataException(); break;
                case "AllowPlacement": allow = value.GetBoolean(); break;
                case "AdaptiveFrames": next = next with { AdaptiveFrames = value.GetBoolean() }; break;
                case "EcoBackground": next = next with { EcoBackground = value.GetBoolean() }; break;
                case "TargetMinutes" when value.GetInt32() is >= 0 and <= 720:
                    next = next with { TargetMinutes = value.GetInt32() }; break;
                case "Bias" when value.GetInt32() is >= -2 and <= 2: next = next with { Bias = value.GetInt32() }; break;
                case "ChargeLimit" when value.GetInt32() is 0 or >= 60 and <= 100:
                    next = next with { ChargeLimit = value.GetInt32() }; break;
                case "RefreshHz" when value.GetInt32() is 0 or 60 or 180: next = next with { RefreshHz = value.GetInt32() }; break;
                case "TargetFps" when value.GetInt32() is >= 30 and <= 180: next = next with { TargetFps = value.GetInt32() }; break;
                case "BoostMinutes" when value.GetInt32() is 0 or 5 or 15 or 30 or 60:
                    next = next with { BoostUntilUtc = value.GetInt32() == 0 ? null : DateTime.UtcNow.AddMinutes(value.GetInt32()) };
                    break;
                case "Scene": scene = value.GetString() ?? throw new InvalidDataException(); break;
                case "SceneBias" when value.GetInt32() is >= -2 and <= 2: offset = value.GetInt32(); break;
                case "AppId": app = value.GetString() ?? throw new InvalidDataException(); break;
                case "Feedback" when value.GetString() is "auto" or "game" or "video" or "browser" or "development" or "remote" or "office" or "other":
                    feedback = value.GetString(); break;
                default: throw new InvalidDataException();
            }
        }
        if (keys.Count == 0 || (scene == null) != (offset == null) || (app == null) != (feedback == null))
            throw new InvalidDataException();
        if ((placement == null) != (allow == null)) throw new InvalidDataException();
        if (placement != null)
        {
            if (!Regex.IsMatch(placement, @"\A[0-9a-f]{32}\z")) throw new InvalidDataException();
            next = next with { PlacementApps = new(PlacementApps) };
            if (allow.Value) next.PlacementApps.Add(placement);
            else next.PlacementApps.Remove(placement);
            if (next.PlacementApps.Count > 64) throw new InvalidDataException();
        }
        if (scene != null)
        {
            if (!Regex.IsMatch(scene, @"\A(Home|Away)_(AC|PD|BAT)_(Open|Closed)\z")) throw new InvalidDataException();
            next = next with { SceneBiases = new(SceneBiases) { [scene] = offset.Value } };
        }
        if (app != null)
        {
            if (!Regex.IsMatch(app, @"\A[0-9a-f]{32}\z")) throw new InvalidDataException();
            next = next with { Corrections = new(Corrections) };
            if (feedback == "auto") next.Corrections.Remove(app);
            else next.Corrections[app] = feedback;
            if (next.Corrections.Count > 256) throw new InvalidDataException();
        }
        return next;
    }
}

internal sealed class PilotControl
{
    private readonly string _file;
    private volatile PilotOptions _current = new();
    public PilotOptions Current => _current;
    private readonly PipeSecurity _acl = new();
    private readonly bool _ready;
    public Action<string> MarkTask { get; set; }
    public PilotControl(string directory)
    {
        _file = Path.Combine(directory, "options.json");
        try
        {
            var owner = new SecurityIdentifier(File.ReadAllText(Path.Combine(directory, "operator.sid")).Trim());
            _acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
            _acl.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User, PipeAccessRights.FullControl, AccessControlType.Allow));
            _acl.AddAccessRule(new PipeAccessRule(owner, PipeAccessRights.ReadWrite, AccessControlType.Allow));
            if (File.Exists(_file)) _current = JsonSerializer.Deserialize<PilotOptions>(File.ReadAllBytes(_file)) ?? new();
            _ready = true;
        }
        catch (Exception e) { Logger.Warn($"Pilot initialization: {e.Message}"); }
    }

    public async Task Listen(Action<bool> applied, CancellationToken stop)
    {
        while (_ready && !stop.IsCancellationRequested)
        {
            try
            {
                using var pipe = NamedPipeServerStreamAcl.Create("RogxPilot.v3", PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, _acl);
                await pipe.WaitForConnectionAsync(stop);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
                deadline.CancelAfter(2000);
                var buffer = new byte[4096];
                int size = 0;
                while (size < buffer.Length)
                {
                    int read = await pipe.ReadAsync(buffer.AsMemory(size), deadline.Token);
                    if (read == 0) break;
                    size += read;
                    if (buffer[size - 1] == 10) break;
                }
                bool ok = false;
                try
                {
                    if (size == 0 || buffer[size - 1] != 10) throw new InvalidDataException();
                    using var doc = JsonDocument.Parse(buffer.AsMemory(0, size));
                    var root = doc.RootElement;
                    bool reset = root.EnumerateObject().Count() == 1 && root.TryGetProperty("ResetPerCore", out var flag) && flag.GetBoolean();
                    if (root.EnumerateObject().Count() == 1 && root.TryGetProperty("Task", out var command)
                        && command.GetString() is "start" or "complete" or "cancel")
                        MarkTask(command.GetString());
                    else if (!reset)
                    {
                        var next = Current.Merge(root);
                        File.WriteAllBytes(_file + ".tmp", JsonSerializer.SerializeToUtf8Bytes(next));
                        File.Move(_file + ".tmp", _file, true);
                        _current = next;
                    }
                    applied(reset);
                    ok = true;
                }
                catch (Exception ex) { Logger.Warn($"Pilot request failed: {ex.GetType().Name}"); }
                var response = JsonSerializer.Serialize(new { Ok = ok, Error = ok ? "" : "参数无效或无法保存配置" });
                await pipe.WriteAsync(System.Text.Encoding.UTF8.GetBytes(response + "\n"), deadline.Token);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception ex) { Logger.Warn($"Pilot pipe: {ex.GetType().Name}"); }
            await Task.Delay(250, stop);
        }
    }
}
