using System.Text.Json;
using ObstacleTimer.Core;
using ObstacleTimer.Desktop;

internal static class NativeAutoSyncTests
{
    public static void Run(Action<bool, string> check)
    {
        const long origin = 100_000_000;
        static SignedSyncSample Sample(int i, double ppm = 80)
        {
            long t1 = origin + i * 500_000L;
            long offset = 1_000_000 + (long)Math.Round(ppm / 1_000_000 * (t1 + 1_000 - origin));
            return new("s" + i.ToString("D3"), t1, t1 + 1_000 + offset, t1 + 1_000 + offset, t1 + 2_000, "synthetic-not-acceptance");
        }
        var raw = Enumerable.Range(0, 120).Select(i => Sample(i)).ToArray();
        long now = raw[^1].T4;
        var fit = NativeAutoSync.Estimate(raw, now)!;
        check(fit.DriftState == "tracking" && Math.Abs(fit.DriftPpm - 80) < .01,
            "auto sync reproduces the old offset-only aging error and tracks an 80ppm clock rate");
        check(Math.Abs(fit.OffsetUs - (1_000_000 + .00008 * (now - origin))) < 1 &&
            Math.Abs(fit.OffsetAt(now - 2_000_000, now) - (1_000_000 + .00008 * (now - 2_000_000 - origin))) < 1,
            "estimated offset is evaluated at the historical frame time rather than message arrival");
        check(fit.Samples.Length <= 36 && fit.Samples.Select(s => s.Id).Distinct().Count() == fit.Samples.Length,
            "automatic correction retains compact unique signed input evidence");
        var replay = NativeAutoSync.Estimate(fit.Samples, now)!;
        check(replay.OffsetUs == fit.OffsetUs && replay.DriftPpm == fit.DriftPpm && replay.JitterUs == fit.JitterUs && replay.FitResidualUs == fit.FitResidualUs,
            "compact archived evidence reproduces the entire automatic fit exactly");
        var warm = NativeAutoSync.Estimate(raw[^10..], now)!;
        check(warm.DriftState == "collecting" && warm.DriftPpm == 0 && warm.RttUs == 2000,
            "short histories use recent measured clock offset without inventing a drift calibration");
        var burst = raw.Select((s, i) => i % 7 == 0 ? s with { T2 = s.T2 + 5_000, T3 = s.T3 + 5_000, T4 = s.T4 + 10_000 } : s).ToArray();
        var clean = NativeAutoSync.Estimate(burst, now)!;
        check(clean.DriftState == "tracking" && Math.Abs(clean.DriftPpm - 80) < .01,
            "queued high RTT samples cannot drag the clock rate estimate");
        var step = raw.Select((s, i) => i >= 100 ? s with { T2 = s.T2 + 8_000, T3 = s.T3 + 8_000 } : s).ToArray();
        var stepped = NativeAutoSync.Estimate(step, now)!;
        check(stepped.DriftState == "unstable" && stepped.DriftPpm == 0 && stepped.OffsetUs > fit.OffsetUs + 7_000,
            "abrupt path or clock changes are not smoothed into a false drift correction");
        var gap = NativeAutoSync.Estimate(raw.Where((_, i) => i < 40 || i > 70), now)!;
        check(gap.DriftState != "tracking" && gap.DriftPpm == 0,
            "a long sampling interruption prevents extrapolating a rate across the gap");
        check(NativeAutoSync.Estimate(raw, now + 6_000_000) == null && NativeAutoSync.Estimate(raw[^4..], now) == null,
            "stale or insufficient observations cannot create automatic clock correction");
        check(NativeAutoSync.Estimate([..raw[..119], raw[0]], now) == null && NativeAutoSync.Estimate([raw[0] with { Proof = "" }], now) == null,
            "duplicate sample identities and absent proof are rejected");
        var asymmetric = raw.Select(s => s with { T2 = s.T2 + 4_000, T3 = s.T3 + 4_000, T4 = s.T4 + 4_000 }).ToArray();
        var biased = NativeAutoSync.Estimate(asymmetric, now + 4_000)!;
        check(Math.Abs(biased.OffsetAt(now, now + 4_000) - fit.OffsetUs - 2_000) < 2,
            "persistent one-way asymmetry remains observable bias; RTT is never claimed as absolute latency calibration");
        JsonElement Map(double? changedOffset = null, string algorithm = NativeAutoSync.Algorithm) => JsonSerializer.SerializeToElement(new {
            sampledClientUs = now, algorithm, offsetUs = changedOffset ?? fit.OffsetUs, rttUs = fit.RttUs,
            jitterUs = fit.JitterUs, driftPpm = fit.DriftPpm, fitResidualUs = fit.FitResidualUs,
            sampleSpanUs = fit.SampleSpanUs, driftState = fit.DriftState, samples = fit.Samples
        }, Wire.Json);
        check(Math.Abs(NativeClockMapping.OffsetAt(Map(), now - 2_000_000) - fit.OffsetAt(now - 2_000_000, now)) < .001,
            "desktop independently recomputes the declared automatic offset and drift");
        check(double.IsNaN(NativeClockMapping.OffsetAt(Map(fit.OffsetUs + 50_000), now)) &&
            double.IsNaN(NativeClockMapping.OffsetAt(Map(algorithm: "unknown-fit"), now)) &&
            double.IsNaN(NativeClockMapping.OffsetAt(Map(), now + 5_000_001)),
            "tampered offsets, unknown algorithms and out-of-window rate extrapolation stay pending");
        var legacy = JsonSerializer.SerializeToElement(new { offsetUs = 12345 });
        check(NativeClockMapping.OffsetAt(legacy, now) == 12345,
            "legacy recorded mapping semantics remain unchanged");
        var tight = raw.Select(s => s with { T2=s.T2-500,T3=s.T3-500,T4=s.T4-1000 }).ToArray();
        long tightNow=tight[^1].T4;
        var tightFit=NativeAutoSync.Estimate(tight,tightNow)!;
        var bounds=NativeClockPrecision.Check(tightFit,tightNow,tightNow,"fixture-epoch");
        check(bounds is { PredictionUs: <=1500 } && !bounds.SupportsDuration(bounds.MaxDurationUs+1),
            "replayed tracking fit supplies a finite P0 and duration budget");
        check(NativeClockPrecision.Check(fit,now,now,"fixture-epoch") is {PredictionUs:<=1500} &&
            NativeClockPrecision.Check(warm,now,now,"fixture-epoch")==null &&
            NativeClockPrecision.Check(tightFit,tightNow,tightNow+1_001_000,"fixture-epoch")==null,
            "2ms accurate support qualifies while collecting maps and stale support fail");
        var jumped = tight[^1] with { Id="step", T2=tight[^1].T2+8_000, T3=tight[^1].T3+8_000 };
        check(NativeClockPrecision.StepBoundary([..tight,jumped]) == tightNow,
            "signed-support clock step at a matching frame timestamp terminates the old epoch");
        var mixed=tight.Select((s,i)=>i<80?s with{T2=s.T2+1400,T3=s.T3+1400,T4=s.T4+2800}:s).ToArray();
        var mixedFit=NativeAutoSync.Estimate(mixed,tightNow)!;
        check(mixedFit.RttUs<=1500 && NativeClockPrecision.Check(mixedFit,tightNow,tightNow,"fixture-epoch")==null,
            "one low RTT cannot certify higher RTT samples that the fit relied on");
        foreach(int rtt in new[]{1505,1506,1750,1751,2000,2300,2350,2351,3000,3600,3601})
        {
            var series=tight.Select(s=>s with{T1=s.T4-rtt,T2=s.T2+500-rtt/2,T3=s.T3+500-rtt/2}).ToArray();
            var seriesFit=NativeAutoSync.Estimate(series,tightNow)!;
            var result=NativeClockPrecision.Check(seriesFit,tightNow,tightNow,"test");
            if (rtt==3600)
                check(NativeClockPrecision.Check(seriesFit with { FitResidualUs=550 },tightNow,tightNow,"test")==null,
                    "high RTT plus residual cannot exceed the 2500 us prediction cap");
            check(rtt<=3600 ? result is {PredictionUs:<=2500} && result.Grade==(rtt>=3000?"B":"A") && result.AsymmetryUs==rtt/2d && result.SupportsDuration(0) : result==null,
                $"extended RTT evidence at {rtt} us retains prediction cap");
        }
        check((bounds! with {Version=NativeClockPrecision.LegacyVersion,FitToSupportUs=350,PredictionUs=1250+bounds.AgeRateUs}).SupportsDuration(0),"legacy zero remains readable");
        NativeSyncBounds At(double estimate) => new(NativeClockPrecision.Version,"fixture",estimate-700,550,0,150,estimate,100,1_000_000);
        check(At(1500).Grade=="A" && At(1500.1).Grade=="B" && At(2500).Grade=="B" &&
              !(At(2500) with {AgeRateUs=1,PredictionUs=2501}).SupportsDuration(0),"A/B boundaries and over-limit rejection");
        var poisoned = tight.Select((s, i) => i is >= 40 and <= 43 ? s with { T4 = s.T4 + 2800 } : s).ToArray();
        var poisonedFit = NativeAutoSync.Estimate(poisoned, tightNow)!;
        check(NativeClockPrecision.Check(poisonedFit, tightNow, tightNow, "fixture-epoch") != null,
            "one over-budget bucket is excluded from qualified points instead of poisoning the map");
        // At the observed 933.22 ms support age, the old fit expires before
        // the midpoint of a 200 ms pause. Test the desktop evidence gates on
        // both sides of the overlap, including a stale-only recovery attempt.
        long edge=tightNow+932_720;
        var oldFit=NativeAutoSync.Estimate(tight,edge)!;
        var last=tight[^1];
        long delta=edge+200_000-tightNow;
        var resumed=last with {Id="resumed", T1=last.T1+delta, T2=last.T2+delta+91,
            T3=last.T3+delta+91, T4=last.T4+delta};
        var newFit=NativeAutoSync.Estimate([..tight[1..],resumed],resumed.T4)!;
        check(NativeClockPrecision.Check(oldFit,edge,edge,"test")!=null &&
              NativeClockPrecision.Check(oldFit,edge,edge+100_000,"test")==null &&
              NativeClockPrecision.Check(newFit,resumed.T4,edge,"test")!=null &&
              NativeClockPrecision.Check(newFit,resumed.T4,edge+100_000,"test")!=null &&
              NativeClockPrecision.Check(oldFit,edge,resumed.T4,"test")==null,
              "933ms recovery needs fresh measured support, not an extended old clock");
        var minus = NativeAutoSync.Estimate(Enumerable.Range(0, 120).Select(i => Sample(i, -125)), now)!;
        check(minus.DriftState == "tracking" && Math.Abs(minus.DriftPpm + 125) < .1,
            "negative drift and fractional sample offsets remain numerically stable");
    }
}
