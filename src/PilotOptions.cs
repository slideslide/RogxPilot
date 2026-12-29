#nullable disable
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
    public string LearnMode { get; init; } = "adaptive";
    public int TaskSeries { get; init; } = 1;
    public HashSet<string> PausedApps { get; init; } = new();
    public bool ObserveFrames { get; init; }
    public bool SoftPlacement { get; init; }
    public HashSet<string> PlacementApps { get; init; } = new();
    public bool AdaptiveFrames { get; init; }
    public bool EcoBackground { get; init; }
    public string LocationMode { get; init; } = "auto";
    public const int MaxExtraNetworks = 16;
    public HashSet<string> ExcludedHomeSsids { get; init; } = new(StringComparer.Ordinal);
    public HashSet<string> ExtraHomeSsids { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, int> SceneBiases { get; init; } = new();
    public Dictionary<string, string> Corrections { get; init; } = new();

    internal static bool ValidApp(string id) => id != null && Regex.IsMatch(id, @"\A[0-9a-f]{32}\z");
    private static bool ValidScene(string scene) => Regex.IsMatch(scene, @"\A(Home|Away)_(AC|PD|BAT)_(Open|Closed)\z");
    private static bool ValidCategory(string category) => category is "auto" or "game" or "video" or "browser" or "development" or "remote" or "office" or "other";
    internal static bool ValidSsid(string ssid) =>
        !string.IsNullOrWhiteSpace(ssid) && !string.Equals(ssid, "YOUR_HOME_SSID", StringComparison.Ordinal) &&
        !ssid.Any(char.IsControl) && System.Text.Encoding.UTF8.GetByteCount(ssid) is >= 1 and <= 32;

    public PilotOptions Validate()
    {
        var mode = string.IsNullOrEmpty(LocationMode) ? "auto" : LocationMode;
        var extra = ExtraHomeSsids ?? new HashSet<string>(StringComparer.Ordinal);
        var excluded = ExcludedHomeSsids ?? new HashSet<string>(StringComparer.Ordinal);
        if (Mode is not ("manual" or "auto") || ManualTier is not ("Idle" or "Light" or "Work" or "Compute" or "Graphics") ||
            Bias is < -2 or > 2 || TargetMinutes is < 0 or > 720 || ChargeLimit is not (0 or >= 60 and <= 100) ||
            RefreshHz is not (0 or 60 or 180) || TargetFps is < 30 or > 180 || PlacementApps == null ||
            LearnMode is not ("adaptive" or "observe" or "frozen") || TaskSeries is < 1 or > 3 ||
            PausedApps == null || PausedApps.Count > 256 || PausedApps.Any(id => !ValidApp(id)) || ObserveFrames && AdaptiveFrames ||
            mode is not ("auto" or "home" or "away") || extra.Count > MaxExtraNetworks || extra.Any(s => !ValidSsid(s)) ||
            excluded.Count > 32 || excluded.Any(s => !ValidSsid(s)) || excluded.Overlaps(extra) ||
            SceneBiases == null || Corrections == null || PlacementApps.Count > 64 || Corrections.Count > 256 ||
            SceneBiases.Count > 12) throw new InvalidDataException();
        if (PlacementApps.Any(id => !ValidApp(id)) || Corrections.Any(kv => !ValidApp(kv.Key) || !ValidCategory(kv.Value)) ||
            SceneBiases.Any(kv => !ValidScene(kv.Key) || kv.Value is < -2 or > 2)) throw new InvalidDataException();
        // A clock change can invalidate a temporary release without invalidating the user’s saved settings.
        var normalized = LocationMode == mode && ExtraHomeSsids != null && ExcludedHomeSsids != null
            ? this
            : this with { LocationMode = mode, ExtraHomeSsids = extra, ExcludedHomeSsids = excluded };
        return normalized.BoostUntilUtc > DateTime.UtcNow.AddMinutes(60) ? normalized with { BoostUntilUtc = null } : normalized;
    }

    public PilotOptions ForSnapshot() => this with { ExtraHomeSsids = new(), ExcludedHomeSsids = new() };

    public string[] HomeNetworks(string[] baseline) => baseline.Except(ExcludedHomeSsids, StringComparer.Ordinal)
        .Union(ExtraHomeSsids, StringComparer.Ordinal).ToArray();

    public PilotOptions Merge(JsonElement update, string[] baseline = null)
    {
        var next = this;
        string scene = null, feedback = null, app = null;
        int? offset = null;
        string learningApp = null;
        bool? pause = null;
        string placement = null;
        bool? allow = null;
        string wifiSsid = null;
        bool? trustWifi = null;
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
                case "LocationMode" when value.GetString() is "auto" or "home" or "away":
                    next = next with { LocationMode = value.GetString() }; break;
                case "HomeWifiSsid": wifiSsid = value.GetString() ?? throw new InvalidDataException(); break;
                case "TrustWifi": trustWifi = value.GetBoolean(); break;
                case "Learn": next = next with { Learn = value.GetBoolean() }; break;
                case "LearnMode" when value.GetString() is "adaptive" or "observe" or "frozen":
                    next = next with { LearnMode = value.GetString() }; break;
                case "TaskSeries" when value.GetInt32() is >= 1 and <= 3: next = next with { TaskSeries = value.GetInt32() }; break;
                case "LearningApp": learningApp = value.GetString() ?? throw new InvalidDataException(); break;
                case "PauseLearning": pause = value.GetBoolean(); break;
                case "ObserveFrames": next = next with { ObserveFrames = value.GetBoolean() }; break;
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
                case "Feedback" when ValidCategory(value.GetString()):
                    feedback = value.GetString(); break;
                default: throw new InvalidDataException();
            }
        }
        if (keys.Count == 0 || (scene == null) != (offset == null) || (app == null) != (feedback == null))
            throw new InvalidDataException();
        if ((learningApp == null) != (pause == null)) throw new InvalidDataException();
        if (learningApp != null)
        {
            if (!ValidApp(learningApp)) throw new InvalidDataException();
            next = next with { PausedApps = new(PausedApps) };
            if (pause.Value) next.PausedApps.Add(learningApp);
            else next.PausedApps.Remove(learningApp);
        }
        if ((placement == null) != (allow == null)) throw new InvalidDataException();
        if (placement != null)
        {
            if (!ValidApp(placement)) throw new InvalidDataException();
            next = next with { PlacementApps = new(PlacementApps) };
            if (allow.Value) next.PlacementApps.Add(placement);
            else next.PlacementApps.Remove(placement);
            if (next.PlacementApps.Count > 64) throw new InvalidDataException();
        }
        if ((wifiSsid == null) != (trustWifi == null)) throw new InvalidDataException();
        if (wifiSsid != null)
        {
            if (!ValidSsid(wifiSsid)) throw new InvalidDataException();
            baseline ??= Array.Empty<string>();
            // Only retain exclusions for the current installation's base list.
            var removed = new HashSet<string>(ExcludedHomeSsids, StringComparer.Ordinal);
            removed.IntersectWith(baseline);
            var added = new HashSet<string>(ExtraHomeSsids, StringComparer.Ordinal);
            bool configured = baseline.Contains(wifiSsid, StringComparer.Ordinal);
            if (configured && !trustWifi.Value) removed.Add(wifiSsid);
            else removed.Remove(wifiSsid);
            if (!configured && trustWifi.Value) added.Add(wifiSsid);
            else added.Remove(wifiSsid);
            next = next with { ExtraHomeSsids = added, ExcludedHomeSsids = removed };
        }
        if (scene != null)
        {
            if (!ValidScene(scene)) throw new InvalidDataException();
            next = next with { SceneBiases = new(SceneBiases) { [scene] = offset.Value } };
        }
        if (app != null)
        {
            if (!ValidApp(app)) throw new InvalidDataException();
            next = next with { Corrections = new(Corrections) };
            if (feedback == "auto") next.Corrections.Remove(app);
            else next.Corrections[app] = feedback;
            if (next.Corrections.Count > 256) throw new InvalidDataException();
        }
        return next.Validate();
    }
}

internal sealed record NetworkDirectory(bool Ok, Guid InstanceId, long ConfigRevision, long NetworkRevision,
    string[] Bound, string[] Connected, string[] Restorable, int Slots);
