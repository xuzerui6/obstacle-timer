using ObstacleTimer.Core;
using ObstacleTimer.Desktop;

internal static class SmoothedClockTests
{
    public static void Run(Action<bool,string> check)
    {
        const long start=43_200_000_000,host=1_000_000;
        DeviceClockReading Sample(long device,long at,string id="one",string connection="usb")=>new("timy",connection,device,at,"TIMY: raw","timy",id,"session");
        var sample=Sample(start,host);var display=new SmoothedDeviceClock();
        check(display.Read("session",host,sample).DeviceUs==start&&display.Read("session",host+500_000,sample).DeviceUs==start+500_000,"smooth device display fills between USB packets using monotonic elapsed");
        check(sample.DeviceTimeUs==start&&sample.Raw=="TIMY: raw","smoothing never rewrites the immutable USB sample");
        long previous=display.Read("session",host+900_000,sample).DeviceUs!.Value;
        var late=Sample(start+1_000_000,host+1_250_000,"two");
        long corrected=display.Read("session",host+1_250_000,late).DeviceUs!.Value;
        check(corrected>=previous&&corrected>=start+1_215_000,"late USB packet is gradually corrected without a backward jump");
        previous=corrected;bool bounded=true;
        for(long now=host+1_270_000;now<=host+2_000_000;now+=20_000){long value=display.Read("session",now,late).DeviceUs!.Value;bounded&=value>=previous&&value-previous is >=18000 and <=22000;previous=value;}
        check(bounded,"USB phase correction keeps display rate within 90–110 percent instead of jumping");
        var held=display.Read("session",host+4_250_001,late);
        check(!held.Running&&held.DeviceUs==previous&&held.Status.Contains("3秒"),"stale USB freezes last displayed value rather than extrapolating indefinitely");
        check(display.Read("session",host+8_000_000,null,false).DeviceUs==previous,"disconnect keeps display frozen even while PC time advances");
        var newConnection=Sample(12_000_000,host+9_000_000,"new","reconnected");
        check(display.Read("session",host+9_000_000,newConnection).DeviceUs==12_000_000,"new USB connection resets its display anchor without inheriting old extrapolation");
        check(display.Read("new-session",host+9_100_000,newConnection).DeviceUs==null,"PC restart rejects samples belonging to the prior clock session");
        var paused=new SmoothedDeviceClock();paused.Read("session",host,sample);
        check(!paused.Read("session",host+1_000_000,Sample(start,host+1_000_000,"pause")).Running,"repeated non-advancing hardware time cannot produce a fictitious running display");
        var midnight=new SmoothedDeviceClock();midnight.Read("session",host,Sample(86_399_900_000,host));
        check(midnight.Read("session",host+500_000,Sample(86_399_900_000,host)).DeviceUs==86_399_999_999,"projection does not invent a next-day hardware reading before USB confirms it");
        check(midnight.Read("session",host+1_000_000,Sample(900_000,host+1_000_000,"midnight")).Status.Contains("跳变"),"real midnight or device clock correction remains explicitly visible");
        var heat=new Heat{Id="heat",SessionId="session",State=HeatState.Running,AcceptingFinishes=true,Start=new("start","timy","usb","C0","C0",start,host,false,"timy")};
        var group=new LiveRaceClock(smoothDisplay:true);
        check(group.Read(heat,"session",host+500_000).Text=="00:00.50","shared START itself seeds smooth elapsed before the first post-start heartbeat");
        string before=group.Read(heat,"session",host+900_000).Text;heat.State=HeatState.Closed;
        check(group.Read(heat,"session",host+10_000_000).Text==before,"closed heat freezes only its presentation value");
        check(heat.Start.DeviceTimeUs==start&&heat.Finishes.Count==0,"smooth group clock cannot create a finish or alter the start device time");
        heat.State=HeatState.Running;var rollbackGroup=new LiveRaceClock(smoothDisplay:true);
        rollbackGroup.Read(heat,"session",host+500_000,Sample(start+500_000,host+500_000));
        check(rollbackGroup.Read(heat,"session",host+1_000_000,Sample(start-100_000,host+1_000_000,"rollback")).Status.Contains("回拨"),"real hardware rollback still blocks group time despite smooth display");
    }
}
