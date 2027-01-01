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
            all.Any(s => s == null || string.IsNullOrEmpty(s.Id) || string.IsNullOrEmpty(s.Proof)) ||
            all.Select(s => s.Id).Distinct(StringComparer.Ordinal).Count() != all.Length) return null;
        var history = all.Where(s => s.T1 > 0 && s.T2 > 0 && s.T3 >= s.T2 && s.T4 >= s.T1 &&
            s.T3 <= 9_000_000_000_000_000 && s.T4 <= now && now - s.T4 <= 60_000_000 && Rtt(s) is >= 0 and <= 2_000_000).ToArray();
        var recent = Best(history.Where(s => now - s.T4 <= 5_000_000)).Take(5).ToArray();
        if (recent.Length < 5) return null;
        var offsets = recent.Select(Offset).Order().ToArray();
        double offset = offsets[2], rtt = recent.Min(Rtt), jitter = offsets[4] - offsets[0];
        var buckets = history.GroupBy(s => (now - s.T4) / 2_000_000).Select(g => Best(g).First()).ToArray();
        // Preserve the newest qualified observations even when lower-RTT bucket
        // winners are older. They are independent evidence of support near P0.
        var support = history.Where(s => now - Mid(s) <= NativeClockPrecision.SupportAgeUs && Rtt(s) <= NativeClockPrecision.MaxRttUs)
            .OrderByDescending(s => s.T4).ThenBy(s => s.Id, StringComparer.Ordinal).Take(3);
        var evidence = buckets.Concat(recent).Concat(support).DistinctBy(s => s.Id).OrderBy(s => s.T4).ThenBy(s => s.Id, StringComparer.Ordinal).ToArray();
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

// Initial precision gates pending bench refill. Times are in microseconds.
// Keep the iPhone readiness mirror in NativeClockPrecision synchronized.
public sealed record NativeSyncBounds(string Version, string ClockEpoch, double AsymmetryUs,
    double FitToSupportUs, double AgeRateUs, double MarginUs, double PredictionUs,
    double RateBoundPpm, long MaxDurationUs)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string Grade => SupportsDuration(0) ? PredictionUs <= NativeClockPrecision.GradeAUs ? "A" : "B" : "待核验";
    public bool SupportsDuration(long durationUs) =>
        ((Version == NativeClockPrecision.LegacyVersion && AsymmetryUs == 750 && FitToSupportUs == 350) ||
         (Version == NativeClockPrecision.FixedVersion && AsymmetryUs is 750 or 875 && FitToSupportUs == 350) ||
         (Version == NativeClockPrecision.LocalVersion && AsymmetryUs is >= 750 and <= 1175 && FitToSupportUs is >= 150 and <= 350) ||
         (Version == NativeClockPrecision.Version && AsymmetryUs is >= 750 and <= NativeClockPrecision.AsymmetryBudgetUs &&
          FitToSupportUs is >= 150 and <= NativeClockPrecision.FitBudgetUs)) &&
        !string.IsNullOrEmpty(ClockEpoch) &&
        AgeRateUs is >= 0 and <= NativeClockPrecision.RateBudgetUs && MarginUs == NativeClockPrecision.MarginUs &&
        PredictionUs is > 0 and <= NativeClockPrecision.PredictionLimitUs &&
        (Version == NativeClockPrecision.Version || PredictionUs <= NativeClockPrecision.GradeAUs) &&
        Math.Abs(PredictionUs - (AsymmetryUs + FitToSupportUs + AgeRateUs + MarginUs)) <= .001 &&
        RateBoundPpm > 0 && double.IsFinite(RateBoundPpm) &&
        durationUs >= 0 && durationUs <= MaxDurationUs && durationUs * RateBoundPpm / 1_000_000 <= NativeClockPrecision.RateBudgetUs;
}

public static class NativeClockPrecision
{
    public const string LegacyVersion = "native-clock-gate-initial-v1", FixedVersion = "native-clock-gate-rtt-v2", LocalVersion = "native-clock-gate-local-v3", Version = "native-clock-gate-graded-v4";
    public const int MinimumPoints = 10;
    public const long MinimumSpanUs = 20_000_000, MaximumSpanUs = 60_000_000, MaximumGapUs = 5_000_000, SupportAgeUs = 1_000_000;
    public const double PreferredRttUs = 1_500, MaxRttUs = 3_600, MaxSpreadUs = 900, FitBudgetUs = 550, RateBudgetUs = 250,
        MarginUs = 150, GradeAUs = 1_500, PredictionLimitUs = 2_500, MaxHardwareDriftPpm = 200;
    public const double AsymmetryBudgetUs = MaxRttUs / 2;

    public static double Rtt(SignedSyncSample s) => ((double)s.T4 - s.T1) - ((double)s.T3 - s.T2);
    public static double Mid(SignedSyncSample s) => s.T1 + ((double)s.T4 - s.T1) / 2;
    public static double Offset(SignedSyncSample s) => (((double)s.T2 - s.T1) + ((double)s.T3 - s.T4)) / 2;
    public static bool IsStep(SignedSyncSample before, SignedSyncSample after) =>
        Mid(after) >= Mid(before) &&
        Math.Abs(Offset(after) - Offset(before)) > 1_850 + MaxHardwareDriftPpm / 1_000_000 * (Mid(after) - Mid(before));

    public static long? StepBoundary(IEnumerable<SignedSyncSample> samples)
    {
        var ordered = samples.Where(s => Rtt(s) is >= 0 and <= MaxRttUs).DistinctBy(s => s.Id).OrderBy(Mid).ToArray();
        foreach (var (before, after) in ordered.Zip(ordered.Skip(1)))
            if (IsStep(before, after)) return before.T4;
        return null;
    }

    public static NativeSyncBounds? Check(NativeAutoSync fit, long sampledUs, long frameUs, string epoch)
    {
        if (fit.DriftState != "tracking" || string.IsNullOrEmpty(epoch) || fit.FitResidualUs > FitBudgetUs ||
            fit.JitterUs > MaxSpreadUs || fit.SampleSpanUs is < MinimumSpanUs or > MaximumSpanUs ||
            StepBoundary(fit.Samples) != null) return null;

        // Reconstruct the fit inputs, including their RTTs. A low minimum RTT
        // cannot qualify a fit that actually relied on higher-RTT observations.
        // A bucket whose best observation exceeds the RTT budget simply does
        // not qualify as a fit point; it must not poison the whole map.
        var points = fit.Samples.GroupBy(s => (sampledUs - s.T4) / 2_000_000)
            .Select(bucket => bucket.OrderBy(Rtt).ThenBy(s => s.T4).ThenBy(s => s.Id, StringComparer.Ordinal).First())
            .Where(s => Rtt(s) is >= 0 and <= MaxRttUs).OrderBy(Mid).ToArray();
        if (points.Length < MinimumPoints || Mid(points[^1]) - Mid(points[0]) < MinimumSpanUs ||
            points.Zip(points.Skip(1)).Any(p => Mid(p.Second) - Mid(p.First) > MaximumGapUs)) return null;
        var recent = fit.Samples.Where(s => sampledUs - s.T4 <= MaximumGapUs)
            .OrderBy(Rtt).ThenBy(s => s.T4).ThenBy(s => s.Id, StringComparer.Ordinal).Take(5).ToArray();
        if (recent.Length!=5 || recent.Any(s => Rtt(s) is < 0 or > MaxRttUs)) return null;
        var support = fit.Samples.Where(s => Rtt(s) is >= 0 and <= MaxRttUs && Math.Abs(Mid(s) - frameUs) <= SupportAgeUs)
            .OrderBy(s => Math.Abs(Mid(s) - frameUs)).ThenBy(s=>s.T4).ToArray();
        if (support.Length == 0 || support.Max(Offset) - support.Min(Offset) > MaxSpreadUs) return null;

        double Deviation(SignedSyncSample s) => Math.Abs(Offset(s) - (fit.OffsetUs + fit.DriftPpm / 1_000_000 * (Mid(s) - sampledUs)));
        if (Deviation(support[0]) > FitBudgetUs) return null;
        // Match Swift: bound the drift from both endpoints conservatively. Each
        // independent local observation must pay its own RTT and fit error.
        double rate = Math.Abs(fit.DriftPpm) + 2 * (AsymmetryBudgetUs + FitBudgetUs) / fit.SampleSpanUs * 1_000_000;
        if (!double.IsFinite(rate)) return null;
        foreach (var point in support)
        {
            double asymmetry = Math.Max(PreferredRttUs / 2, Rtt(point) / 2);
            double error = Math.Max(150, Math.Max(fit.FitResidualUs, Deviation(point)));
            double age = rate / 1_000_000 * Math.Abs(Mid(point) - frameUs);
            double prediction = asymmetry + error + age + MarginUs;
            if (error <= FitBudgetUs && age <= RateBudgetUs && prediction <= PredictionLimitUs)
                return new(Version, epoch, asymmetry, error, age, MarginUs, prediction, rate,
                    (long)Math.Floor(RateBudgetUs / rate * 1_000_000));
        }
        return null;
    }
}
