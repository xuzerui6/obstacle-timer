using System.Text.Json;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public static class NativeClockMapping
{
    // Pure, reproducible computation. Authentication of the signed samples is
    // separately required by VerifyManualProof before adopting a result.
    public static double OffsetAt(JsonElement map, long clientUs)
    {
        double Value(string name) => map.TryGetProperty(name, out var v) && v.TryGetDouble(out var n) ? n : double.NaN;
        if (!map.TryGetProperty("algorithm", out var algorithm) || algorithm.ValueKind == JsonValueKind.Null)
            return Value("offsetUs"); // Preserve historical v1/v2 timing semantics.
        if (algorithm.GetString() != NativeAutoSync.Algorithm) return double.NaN;
        var samples = map.GetProperty("samples").Deserialize<SignedSyncSample[]>(Wire.Json) ?? [];
        long sampled = map.GetProperty("sampledClientUs").GetInt64();
        var fit = NativeAutoSync.Estimate(samples, sampled);
        bool Same(string name, double value) => double.IsFinite(Value(name)) && Math.Abs(Value(name) - value) <= .001;
        if (fit == null || !Same("offsetUs", fit.OffsetUs) || !Same("rttUs", fit.RttUs) ||
            !Same("jitterUs", fit.JitterUs) || !Same("driftPpm", fit.DriftPpm) ||
            !Same("fitResidualUs", fit.FitResidualUs) || !Same("sampleSpanUs", fit.SampleSpanUs) ||
            !map.TryGetProperty("driftState", out var state) || state.GetString() != fit.DriftState ||
            Math.Abs((double)clientUs - sampled) > 5_000_000) return double.NaN;
        return fit.OffsetAt(clientUs, sampled);
    }
}
