using System.Globalization;
using System.Text.Json.Nodes;

namespace RogxPowerDaemon;

internal enum SnapshotAgeState
{
    Fresh,
    Missing,
    Invalid,
    Stale,
    Future
}

internal readonly record struct SnapshotFreshnessResult(
    SnapshotAgeState State,
    DateTimeOffset? UpdatedAtUtc,
    TimeSpan Age);

internal static class SnapshotFreshness
{
    private static readonly TimeSpan MaximumAge = TimeSpan.FromSeconds(18);
    private static readonly TimeSpan FutureTolerance = TimeSpan.FromSeconds(5);

    internal static SnapshotAgeState CheckSource(JsonObject? source, DateTimeOffset nowUtc, long uptimeMs)
    {
        var wall = Check(source?["SampledUtc"]?.ToString(), nowUtc);
        if (wall.State != SnapshotAgeState.Fresh || source == null) return wall.State;
        long limit = (long)MaximumAge.TotalMilliseconds;
        if (source["ValidMs"] is JsonNode ttl)
        {
            if (!long.TryParse(ttl.ToString(), out var requested) || requested <= 0) return SnapshotAgeState.Invalid;
            limit = Math.Min(limit, requested);
        }
        if (wall.Age.TotalMilliseconds > limit) return SnapshotAgeState.Stale;
        // Legacy 3.0 snapshots only carry the wall clock. New samples must also belong to this uptime.
        if (source["SampleMs"] is not JsonNode tick) return SnapshotAgeState.Fresh;
        if (!long.TryParse(tick.ToString(), out var sampled) || sampled < 0) return SnapshotAgeState.Invalid;
        if (sampled > uptimeMs) return SnapshotAgeState.Future;
        return uptimeMs - sampled > limit ? SnapshotAgeState.Stale : SnapshotAgeState.Fresh;
    }

    internal static SnapshotFreshnessResult Check(string? updatedAt, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(updatedAt))
            return new(SnapshotAgeState.Missing, null, TimeSpan.Zero);

        if (!DateTimeOffset.TryParse(
                updatedAt,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out DateTimeOffset sampleUtc))
            return new(SnapshotAgeState.Invalid, null, TimeSpan.Zero);

        TimeSpan age = nowUtc.ToUniversalTime() - sampleUtc.ToUniversalTime();
        SnapshotAgeState state = age > MaximumAge
            ? SnapshotAgeState.Stale
            : age < -FutureTolerance
                ? SnapshotAgeState.Future
                : SnapshotAgeState.Fresh;
        return new(state, sampleUtc.ToUniversalTime(), age);
    }
}
