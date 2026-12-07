namespace ObstacleTimer.Desktop;

public sealed record SmoothedClockValue(long? DeviceUs,DeviceClockReading? Anchor,bool Running,string Status);

// Presentation only. Raw USB samples and all timing calculations stay untouched.
public sealed class SmoothedDeviceClock
{
    private DeviceClockReading? anchor;
    private string session="";
    private long? value,lastReadUs;
    private bool realigned,stationary;
    public void Reset(){anchor=null;value=null;lastReadUs=null;realigned=false;stationary=false;}
    public SmoothedClockValue Read(string currentSession,long nowUs,DeviceClockReading? reading,bool online=true)
    {
        if(session!=currentSession){Reset();session=currentSession;}
        SmoothedClockValue Held(string why)=>new(value,anchor,false,why);
        if(!online)return Held("USB未连接 · 平滑显示已保持");
        if(reading==null)return Held("等待 USB 设备时钟");
        if(reading.SessionId.Length>0&&reading.SessionId!=currentSession)return Held("设备时钟会话已改变 · 已保持");
        if(reading.HostUs<=0||reading.DeviceTimeUs is <0 or >=86_400_000_000||nowUs<reading.HostUs)
            return Held("设备时钟时间依据无效 · 已保持");
        bool changedConnection=anchor==null||anchor.DeviceId!=reading.DeviceId||anchor.ConnectionId!=reading.ConnectionId||anchor.Source!=reading.Source;
        bool newReading=anchor!=reading;
        if(!changedConnection&&newReading&&reading.HostUs<=anchor!.HostUs)return Held("旧USB报文 · 平滑显示已保持");
        if(changedConnection){anchor=reading;value=reading.DeviceTimeUs;lastReadUs=reading.HostUs;realigned=false;stationary=false;}
        else if(newReading){
            long deviceDelta=reading.DeviceTimeUs-anchor!.DeviceTimeUs,hostDelta=reading.HostUs-anchor.HostUs;
            // A real clock edit/midnight must remain visible. Only ordinary
            // receipt jitter is slewed; never conceal a device discontinuity.
            realigned=deviceDelta<0||deviceDelta-hostDelta>2_000_000;
            stationary=deviceDelta==0&&hostDelta>=250_000;
            if(realigned||stationary){value=reading.DeviceTimeUs;lastReadUs=reading.HostUs;}
            anchor=reading;
        }
        if(nowUs-reading.HostUs>LiveRaceClock.StaleAfterUs)return Held("USB超过3秒未更新 · 平滑显示已保持");
        if(stationary)return Held("设备读数未推进 · 平滑显示已保持");
        if(lastReadUs.HasValue&&nowUs<lastReadUs)return Held("单调时钟异常 · 平滑显示已保持");
        long delta=nowUs-(lastReadUs??nowUs),target=reading.DeviceTimeUs+nowUs-reading.HostUs;
        long natural=(value??target)+delta;
        // Correct phase at no more than 10% of the elapsed monotonic interval.
        // Late USB arrivals therefore cannot make a normal display run backward.
        long correction=Math.Clamp(target-natural,-delta/10,delta/10);
        value=Math.Clamp(natural+correction,0,86_399_999_999);lastReadUs=nowUs;
        return new(value,anchor,true,realigned?"Timy3设备时间跳变 · 已重新跟随（仅显示）":"Timy3 平滑显示（估算）· USB持续校准");
    }
}
