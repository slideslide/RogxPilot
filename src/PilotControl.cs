using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace RogxPowerDaemon;

internal sealed class PilotControl
{
    private readonly object _gate;
    public PilotCommands Commands { get; }
    public PilotOptions Current => Commands.Current;
    private readonly PipeSecurity _acl = new();
    private readonly bool _ready;
    public bool Ready => _ready;
    public Action<string> MarkTask { get; set; }
    public Action<string> ForgetApp { get; set; }
    public Action ClearChart { get; set; }
    public PilotControl(string directory, object gate, string[] baseline)
    {
        _gate = gate;
        string file = Path.Combine(directory, "options.json");
        Commands = new PilotCommands(file, new PilotOptions(), baseline);
        try
        {
            var owner = new SecurityIdentifier(File.ReadAllText(Path.Combine(directory, "operator.sid")).Trim());
            _acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
            using var identity = WindowsIdentity.GetCurrent();
            _acl.AddAccessRule(new PipeAccessRule(identity.User, PipeAccessRights.FullControl, AccessControlType.Allow));
            _acl.AddAccessRule(new PipeAccessRule(owner, PipeAccessRights.ReadWrite, AccessControlType.Allow));
            if (File.Exists(file))
            {
                var saved = JsonSerializer.Deserialize<PilotOptions>(File.ReadAllBytes(file));
                Commands = new PilotCommands(file, saved?.Validate() ?? throw new InvalidDataException(), baseline);
            }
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
                string response;
                try
                {
                    if (size == 0 || buffer[size - 1] != 10) throw new InvalidDataException();
                    using var doc = JsonDocument.Parse(buffer.AsMemory(0, size));
                    object result;
                    lock (_gate)
                    {
                        deadline.Token.ThrowIfCancellationRequested();
                        var root = doc.RootElement;
                        bool readNetworks = root.ValueKind == JsonValueKind.Object && root.EnumerateObject().Count() == 1 &&
                            root.TryGetProperty("ReadHomeNetworks", out var read) && read.ValueKind == JsonValueKind.True;
                        result = readNetworks ? Commands.ReadNetworks() : Commands.Handle(root, MarkTask, applied, ForgetApp, ClearChart);
                    }
                    response = JsonSerializer.Serialize(result);
                }
                catch (Exception ex) when (ex is JsonException or InvalidDataException)
                {
                    lock (_gate)
                    {
                        response = JsonSerializer.Serialize(new PilotReply(false, "请求格式无效", Commands.InstanceId,
                            null, Commands.ConfigRevision, "rejected", Array.Empty<string>()));
                    }
                }
                await pipe.WriteAsync(System.Text.Encoding.UTF8.GetBytes(response + "\n"), deadline.Token);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                Logger.Warn($"Pilot pipe: {ex.GetType().Name}");
                await Task.Delay(250, stop);
            }
        }
    }
}
