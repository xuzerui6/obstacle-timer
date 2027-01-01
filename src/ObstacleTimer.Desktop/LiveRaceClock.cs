using System.Globalization;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

// Display only: elapsed time is never written into a result, evidence, or device event.
public sealed class LiveRaceClock(bool smoothDisplay=false)
{
    private readonly Dictionary<string,SmoothedDeviceClock> smoothClocks=[];
    private readonly Dictionary<string, long> latest = [];
    private readonly HashSet<string> stopped = [];
    private readonly Dictionary<string, long> deviceTimes = [];
    private readonly HashSet<string> clockFaults = [];
    public bool IsAdvancing { get; private set; }
    public const long StaleAfterUs = 3_000_000;

    public (string Text, string Status) Read(Heat? heat, string sessionId, long nowUs, DeviceClockReading? deviceClock = null,bool deviceOnline=true)
    {
        IsAdvancing=false;
        if (heat == null) return ("00:00.00", "等待创建组次");
        if (heat.Start == null) return ("00:00.00", heat.State == HeatState.Closed ? "本组已结束" : "等待 Timy3 起跑");
        if (heat.SessionId != sessionId) return ("—", "历史组次");

        string key = heat.Id + ":" + heat.Start.EventId;
        if (heat.Phase == HeatPhase.MixedTeam && heat.RecordingStopped && heat.State != HeatState.Closed)
            return (latest.TryGetValue(key, out var held) ? Format(held) : "—", "已停录 · 以回放帧为准");
        if (heat.State == HeatState.Closed || !heat.AcceptingFinishes) stopped.Add(key);
        if (stopped.Contains(key))
            return (latest.TryGetValue(key, out long saved) ? Format(saved) : "—", "本组已结束");

        string frozen = latest.TryGetValue(key, out long savedTime) ? Format(savedTime) : "00:00.00";
        if (heat.Interrupted) return (frozen, "设备连接曾中断 · 待核验");
        if (clockFaults.Contains(key)) return (frozen, "设备时钟回拨或跨午夜 · 待核验");
        if(smoothDisplay&&!deviceOnline)return(frozen,"USB未连接 · 平滑显示已保持");
        if(smoothDisplay&&(deviceClock==null||deviceClock.DeviceId==heat.Start.DeviceId&&deviceClock.ConnectionId==heat.Start.ConnectionId&&
            deviceClock.Source==heat.Start.Source&&deviceClock.HostUs<heat.Start.HostUs))
            deviceClock=new(heat.Start.DeviceId,heat.Start.ConnectionId,heat.Start.DeviceTimeUs,heat.Start.HostUs,heat.Start.Raw,heat.Start.Source,"start-"+heat.Start.EventId,sessionId);
        if (deviceClock == null || deviceClock.DeviceId != heat.Start.DeviceId ||
            deviceClock.ConnectionId != heat.Start.ConnectionId || deviceClock.Source != heat.Start.Source || deviceClock.HostUs < heat.Start.HostUs)
            return (frozen, "等待同一 Timy3 的设备走时");
        if (nowUs < deviceClock.HostUs || nowUs - deviceClock.HostUs > StaleAfterUs)
            return (frozen, "设备走时暂未更新 · 已保持");
        if (deviceClock.DeviceTimeUs < heat.Start.DeviceTimeUs ||
            deviceTimes.TryGetValue(key, out long previous) && deviceClock.DeviceTimeUs < previous)
        {
            clockFaults.Add(key);
            return (frozen, "设备时钟回拨或跨午夜 · 待核验");
        }
        deviceTimes[key] = deviceClock.DeviceTimeUs;
        long elapsed = deviceClock.DeviceTimeUs - heat.Start.DeviceTimeUs;
        if(smoothDisplay){
            if(!smoothClocks.TryGetValue(key,out var display))smoothClocks[key]=display=new();
            var projected=display.Read(sessionId,nowUs,deviceClock,deviceOnline);
            if(!projected.Running||projected.DeviceUs==null)return(frozen,projected.Status);
            elapsed=Math.Max(0,projected.DeviceUs.Value-heat.Start.DeviceTimeUs);
        }
        IsAdvancing=true;
        latest[key] = elapsed;
        return (Format(elapsed), smoothDisplay?"估算走时":"Timy3 设备走时");
    }

    public static string FormatDeviceTime(long us) => string.Create(CultureInfo.InvariantCulture,
        $"{us / 3_600_000_000:00}:{us / 60_000_000 % 60:00}:{us / 1_000_000 % 60:00}.{us / 10_000 % 100:00}");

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
