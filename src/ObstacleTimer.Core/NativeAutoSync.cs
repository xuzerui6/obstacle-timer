namespace ObstacleTimer.Core;

// Keep the numerical procedure identical to NativeClockMap.make (Swift).
// This estimates clock offset/rate, NOT unknown one-way camera or USB latency.
public sealed record NativeAutoSync(double OffsetUs, double RttUs, double JitterUs,
    double DriftPpm, double FitResidualUs, long SampleSpanUs, string DriftState,
    SignedSyncSample[] Samples)
{
    public const string Algorithm = "auto-clock-offset-drift-v1";
    public double OffsetAt(long clientUs, long sampledClientUs) =>
        OffsetUs + DriftPpm / 1_000_000 * ((double)clientUs - sampledClientUs);

    public static NativeAutoSync? Estimate(IEnumerable<SignedSyncSample> source, long now)
    {
        static double Rtt(SignedSyncSample s) => ((double)s.T4 - s.T1) - ((double)s.T3 - s.T2);
        static double Offset(SignedSyncSample s) => (((double)s.T2 - s.T1) + ((double)s.T3 - s.T4)) / 2;
        static double Mid(SignedSyncSample s) => s.T1 + ((double)s.T4 - s.T1) / 2;
        static double Median(IEnumerable<double> values) { var a = values.Order().ToArray(); return a[a.Length / 2]; }
        static IOrderedEnumerable<SignedSyncSample> Best(IEnumerable<SignedSyncSample> values) =>
            values.OrderBy(Rtt).ThenBy(s => s.T4).ThenBy(s => s.Id, StringComparer.Ordinal);
        var all = source.ToArray();
        if (now <= 0 || now > 9_000_000_000_000_000 || all.Length > 120 ||
            all.Any(s => string.IsNullOrEmpty(s.Id) || string.IsNullOrEmpty(s.Proof)) ||
            all.Select(s => s.Id).Distinct(StringComparer.Ordinal).Count() != all.Length) return null;
        var history = all.Where(s => s.T1 > 0 && s.T2 > 0 && s.T3 >= s.T2 && s.T4 >= s.T1 &&
            s.T3 <= 9_000_000_000_000_000 && s.T4 <= now && now - s.T4 <= 60_000_000 && Rtt(s) is >= 0 and <= 2_000_000).ToArray();
        var recent = Best(history.Where(s => now - s.T4 <= 5_000_000)).Take(5).ToArray();
        if (recent.Length < 5) return null;
        var offsets = recent.Select(Offset).Order().ToArray();
        double offset = offsets[2], rtt = recent.Min(Rtt), jitter = offsets[4] - offsets[0];
        var buckets = history.GroupBy(s => (now - s.T4) / 2_000_000).Select(g => Best(g).First()).ToArray();
        // At most 36 signed samples per map instead of copying 120 on every tick.
        var evidence = buckets.Concat(recent).DistinctBy(s => s.Id).OrderBy(s => s.T4).ThenBy(s => s.Id, StringComparer.Ordinal).ToArray();
        var points = buckets.Where(s => Rtt(s) <= Math.Min(100_000, rtt + 1_000)).OrderBy(Mid).ToArray();
        long span = points.Length == 0 ? 0 : (long)Math.Floor(Mid(points[^1]) - Mid(points[0]));
        double drift = 0, residual = 0;
        string state = "collecting";
        if (points.Length >= 10 && span >= 20_000_000)
        {
            state = "unstable";
            bool continuous = points.Zip(points.Skip(1)).All(p => Mid(p.Second) - Mid(p.First) <= 5_000_000);
            var slopes = new List<double>();
            for (int i = 0; i < points.Length; i++)
                for (int j = i + 1; j < points.Length; j++)
                    if (Mid(points[j]) - Mid(points[i]) >= 5_000_000)
                        slopes.Add((Offset(points[j]) - Offset(points[i])) / (Mid(points[j]) - Mid(points[i])));
            double rate = slopes.Count == 0 ? double.NaN : Median(slopes);
            if (continuous && double.IsFinite(rate) && Math.Abs(rate) <= .0002)
            {
                double intercept = Median(points.Select(s => Offset(s) - rate * (Mid(s) - now)));
                var errors = points.Select(s => Math.Abs(Offset(s) - intercept - rate * (Mid(s) - now))).Order().ToArray();
                residual = errors[(int)Math.Ceiling(errors.Length * .95) - 1];
                if (residual <= 1_000 && Math.Abs(intercept - offset) <= 2_000)
                { offset = intercept; drift = rate * 1_000_000; state = "tracking"; }
            }
        }
        return new(offset, rtt, jitter, drift, residual, span, state, evidence);
    }
}
