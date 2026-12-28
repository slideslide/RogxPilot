using System.Text.Json;

namespace RogxPowerDaemon;

internal sealed record CoreScore(int Core, int Ccd, double Mops, double W, double Cc6, double Efficiency, bool Stable);
internal sealed record CoreProfile(CoreScore[] Cores, double SameUs, double CrossUs, string Source)
{
    public static CoreProfile Load(string path)
    {
        try
        {
            var profile = JsonSerializer.Deserialize<CoreProfile>(File.ReadAllText(path));
            if (profile?.Cores?.Length == 16 && profile.Cores.All(c => c != null && c.Ccd == c.Core / 8 && c.Core is >= 0 and < 16) &&
                profile.Cores.Select(c => c.Core).Distinct().Count() == 16)
                return profile;
        }
        catch (Exception ex) { Logger.Warn($"No core profile: {ex.Message}"); }
        return null;
    }

    public int? Suggest(PowerSample sample, PilotOptions options)
    {
        var a = sample.Activity;
        if (!options.Enabled || options.Mode != "auto" || !options.SoftPlacement || !options.PlacementApps.Contains(a.AppId)
            || !sample.Owned || !sample.Open || sample.Online || sample.Battery <= 20 || a.IdleMs < 15000 || a.Launched
            || a.BackgroundCritical || a.Fullscreen || a.Category is not ("browser" or "office" or "video")
            || a.ProcessId <= 0 || sample.Cpu is null or < 0 or > 15 || SameUs <= 0 || CrossUs <= SameUs) return null;
        var groups = Cores.Where(c => c.Stable && c.W > 0 && c.Efficiency > 0).GroupBy(c => c.Ccd).Where(g => g.Count() >= 4)
            .Select(g => new { Ccd = g.Key, Score = g.Average(c => c.Efficiency) }).OrderByDescending(x => x.Score).ToArray();
        return groups.Length == 2 && groups[0].Score > groups[1].Score * 1.05 ? groups[0].Ccd : null;
    }
}
