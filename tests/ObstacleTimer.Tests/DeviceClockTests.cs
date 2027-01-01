using ObstacleTimer.Core;
using ObstacleTimer.Desktop;
using ObstacleTimer.DeviceProtocol;

internal static class DeviceClockTests
{
    public static async Task Run(Action<bool,string> check)
    {
        check(TimyUsbClockDecoder.TryParse("TIMY: 657031900\r", out long actual) && actual == 65_703_190_000,
            "real USB heartbeat preserves 18:15:03.1900 rather than SDK's truncated tenth");
        check(TimyUsbClockDecoder.TryParse("TIMY: 0", out var zero) && zero == 0 &&
            TimyUsbClockDecoder.TryParse("TIMY: 863999999", out var last) && last == 86_399_999_900,
            "USB counter validates the full device time-of-day range at 100us units");
        foreach (string invalid in new[]{"TIMY: 864000000","TIMY: -1","TIMY: +1","TIMY: 1.0","TIMY: 1x","TIMY: ","TIMY: 99999999999999","TIMY: 1 2","0001 C0 12:00:00.00 00","?0003 RTM 00:59:17.49 00"})
            check(!TimyUsbClockDecoder.TryParse(invalid,out _),"clock decoder rejects non-clock/invalid input: "+invalid);
        const string frames="TIMY: 657031900\rTIMY: 657041900\r\n0001 C1M 18:15:04.20 00\r";
        bool splitSafe=true;
        for(int split=0;split<=frames.Length;split++)
        {
            var decoder=new TimyUsbClockDecoder();
            var found=decoder.Append(frames[..split]).Concat(decoder.Append(frames[split..])).ToArray();
            splitSafe &= found.SequenceEqual(new[]{"TIMY: 657031900","TIMY: 657041900"});
        }
        check(splitSafe,"every USB packet split and coalescing preserves complete clock frames only");
        var bounded=new TimyUsbClockDecoder();
        check(!bounded.Append(new string('x',200)+"TIMY: 1\r").Any()&&bounded.Append("TIMY: 2\r").Single()=="TIMY: 2",
            "oversized USB input is discarded through delimiter and next frame recovers");

        var start=TimyParser.Parse("0001 C0 12:00:00.00 00","usb","connection",1_000_000)!;
        var h=new Heat{SessionId="session",State=HeatState.Running,Start=start,AcceptingFinishes=true};
        DeviceClockReading Sample(long us,long host=2_000_000)=>new("usb","connection",start.DeviceTimeUs+us,host,"TIMY: test","timy");
        var clock=new LiveRaceClock();
        check(clock.Read(h,"session",2_000_000).Text=="00:00.00" && clock.Read(h,"session",99_000_000).Status.Contains("等待"),
            "PC elapsed alone cannot advance a device-only running display");
        var mixed=new Heat{Phase=HeatPhase.MixedTeam,SessionId="session",State=HeatState.Running,Start=start,AcceptingFinishes=true};
        var timer=new LiveRaceClock(true);
        var running=timer.Read(mixed,"session",2_000_000,Sample(1_000_000));
        mixed.RecordingStopped=true;
        var paused=timer.Read(mixed,"session",4_000_000,Sample(3_000_000,4_000_000));
        check(running.Text==paused.Text && paused.Status.Contains("已停录") && !timer.IsAdvancing && mixed.AcceptingFinishes,
            "mixed recording stop holds elapsed display without closing timing or creating results");
        var sample=Sample(12_345_600);
        check(clock.Read(h,"session",2_000_000,sample).Text=="00:12.34","running display subtracts device start from untruncated USB device clock");
        check(clock.Read(h,"session",4_000_000,sample).Text=="00:12.34","no interpolation between USB clock samples");
        check(clock.Read(h,"session",6_000_001,sample).Status.Contains("暂未更新")&&clock.Read(h,"session",6_000_001,sample).Text=="00:12.34",
            "stalled USB clock freezes and becomes visibly stale");
        check(clock.Read(h,"session",2_000_000,sample with{DeviceId="other"}).Status.Contains("等待")&&
            clock.Read(h,"session",2_000_000,sample with{ConnectionId="reconnect"}).Status.Contains("等待")&&
            clock.Read(h,"session",2_000_000,sample with{Source="simulation"}).Status.Contains("等待"),
            "clock must belong to the start's device, connection and source");
        check(new LiveRaceClock().Read(h,"session",3_000_000,Sample(12_345_600,3_000_000)).Text==
            new LiveRaceClock().Read(h,"session",9_000_000,Sample(12_345_600,9_000_000)).Text,
            "USB delivery latency never contributes to displayed device elapsed");
        check(clock.Read(h,"session",7_000_000,Sample(13_450_000,7_000_000)).Text=="00:13.45","same-connection fresh samples recover after a temporary stall");
        check(clock.Read(h,"session",8_000_000,Sample(12_000_000,8_000_000)).Status.Contains("回拨")&&
            clock.Read(h,"session",9_000_000,Sample(15_000_000,9_000_000)).Text=="00:13.45",
            "device rollback latches a review warning and never resumes silently");
        var midnight=new Heat{SessionId="session",Start=start with{DeviceTimeUs=86_399_000_000},State=HeatState.Running,AcceptingFinishes=true};
        check(new LiveRaceClock().Read(midnight,"session",2_000_000,sample with{DeviceTimeUs=100_000}).Status.Contains("跨午夜"),
            "midnight does not automatically wrap into a valid live elapsed");
        h.Interrupted=true;
        check(new LiveRaceClock().Read(h,"session",2_000_000,sample).Status.Contains("中断"),"interrupted device session cannot resume live elapsed");
        h.Interrupted=false;h.State=HeatState.Closed;
        check(clock.Read(h,"session",10_000_000,sample).Text=="00:13.45"&&clock.Read(h,"session",20_000_000).Status=="本组已结束",
            "closed group preserves last received elapsed without requiring the device");
        check(LiveRaceClock.FormatDeviceTime(65_703_190_000)=="18:15:03.19","device time is labeled separately from shared group elapsed");

        string directory=Path.Combine(Path.GetTempPath(),"ObstacleTimer-clock-"+Guid.NewGuid().ToString("N"));
        await using var hub=new TimingHub(directory,TestPorts.Pair(),true);
        hub.Engine.OnlinePhone="phone";hub.Engine.TimyOnline=true;
        var athlete=hub.AddAthlete("1","时钟回归","");
        var group=hub.PrepareHeat([athlete.Id],"设备时钟",new(10000,RoundingMode.Cut,true));hub.ArmHeat(group.Id);hub.Inject("0001 C0 12:00:00.00 00");
        int version=group.Version,events=hub.Engine.DeviceImpulses.Count;var run=hub.Engine.Members(group).Single();int revision=run.Revision;
        hub.Inject("TIMY: 432321900\r");var received=hub.GetDeviceClock(group.Start)!;
        check(new LiveRaceClock().Read(group,hub.Engine.SessionId,received.HostUs,received).Text=="00:32.19",
            "USB clock ingestion reaches the actual hub display without a timing event");
        check(group.Version==version&&hub.Engine.DeviceImpulses.Count==events&&run.Revision==revision&&run.ElapsedUs==null,
            "clock samples never mutate group, finish queue or result revisions");
        hub.Inject("0001 C1 12:00:03.57 00");
        check(group.Finishes.Single().Impulse.DeviceTimeUs-group.Start!.DeviceTimeUs==3_570_000&&run.ElapsedUs==null,
            "clock display cannot overwrite raw 3.57s backup finish or adopt a result");
    }
}
