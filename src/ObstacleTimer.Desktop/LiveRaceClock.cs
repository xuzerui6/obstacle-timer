using System.Globalization;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

// Display only: elapsed time is never written into a result, evidence, or device event.
public sealed class LiveRaceClock
{
    private readonly Dictionary<string, long> latest = [];
    private readonly HashSet<string> stopped = [];

    public (string Text, string Status) Read(Heat? heat, string sessionId, long nowUs)
    {
        if (heat == null) return ("00:00.00", "等待创建组次");
        if (heat.Start == null) return ("00:00.00", heat.State == HeatState.Closed ? "本组已结束" : "等待 Timy3 起跑");
        if (heat.SessionId != sessionId) return ("—", "历史组次");

        string key = heat.Id + ":" + heat.Start.EventId;
        if (heat.State == HeatState.Closed || !heat.AcceptingFinishes) stopped.Add(key);
        if (stopped.Contains(key))
            return (latest.TryGetValue(key, out long saved) ? Format(saved) : "—", "本组已结束");

        long elapsed = Math.Max(0, nowUs - heat.Start.HostUs);
        // Repeated snapshots and UI stalls must not reset or accumulate elapsed time.
        elapsed = Math.Max(elapsed, latest.GetValueOrDefault(key));
        latest[key] = elapsed;
        return (Format(elapsed), "Timy3 起跑 · 电脑走时");
    }

    public static string Format(long elapsedUs)
    {
        long hundredths = Math.Max(0, elapsedUs) / 10_000;
        long hours = hundredths / 360_000;
        long minutes = hundredths / 6000 % 60;
        long seconds = hundredths / 100 % 60;
        long fraction = hundredths % 100;
        return hours > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{hours:00}:{minutes:00}:{seconds:00}.{fraction:00}")
            : string.Create(CultureInfo.InvariantCulture, $"{minutes:00}:{seconds:00}.{fraction:00}");
    }
}
