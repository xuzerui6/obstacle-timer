using ObstacleTimer.Core;
using ObstacleTimer.Desktop;
using Microsoft.Data.Sqlite;
using System.Text.Json;

internal static class ManualResultTests
{
    internal static NativeSyncBounds FixtureBounds { get; } =
        new(NativeClockPrecision.Version, "fixture-epoch", 750, 350, 0, 150, 1250, 40, 6_250_000);

    public static void Run(Action<bool,string> check,Action<Action,string> reject)
    {
        long now=1_000_000_000;var e=new RaceEngine("manual-session",()=>now){OnlinePhone="phone",TimyOnline=true};
        for(int i=0;i<100;i++)e.Athletes.Add(new("m"+i,i.ToString(),"manual athlete "+i,""));
        var h=e.PrepareHeat(e.Athletes.Select(a=>a.Id),"100 manual runners",new(10000,RoundingMode.Cut,true));e.ArmHeat(h.Id);
        var start=TimyParser.Parse("0001 C0 12:00:00.0000 00","timy","usb",now+10)!;e.OnImpulse(start);
        ManualVideoProof Proof(RaceRun r,long us)=>new("original", "review-"+r.Id,"zero",1,8333,43200008333,8333+us,43200008333+us,8333+us,start.EventId,new string('a',64),new string('b',64),SyncBounds:FixtureBounds);
        var firstRunner = e.Members(h).First();
        reject(() => e.AdoptManualResult(new("legacy-proof",h.Id,firstRunner.Id,h.Version,firstRunner.Revision,"review-"+firstRunner.Id,""),
            Proof(firstRunner,1_000_000) with { SyncBounds=null }), "a new manual adoption requires a known synchronization bound");
        foreach(var r in e.Members(h).Reverse())e.AdoptManualResult(new("adopt-"+r.Id,h.Id,r.Id,h.Version,r.Revision,"review-"+r.Id,""),Proof(r,1_000_000));
        check(e.Ranking().Count()==100&&e.Members(h).All(r=>r.OfficialSource=="manual-video"&&r.Quality.Contains("精度未验收")),"100 reverse-order manual results share one hardware start and retain unverified quality");
        check(e.Members(h).All(r=>RaceEngine.RankOf(r,e.Members(h))==1),"manual results use the same group CUT profile and competition ties");
        var duplicate=e.Members(h).Last();int duplicateVersion=duplicate.Revision;
        e.AdoptManualResult(new("another-same-result",h.Id,duplicate.Id,h.Version,duplicate.Revision,"review-"+duplicate.Id,""),Proof(duplicate,1_000_000));
        check(duplicate.Revision==duplicateVersion,"reconfirming identical native evidence under a new request does not add a duplicate result version");
        var first=e.Members(h).First();int version=h.Version;var correction=new ManualResultCommand("manual-correction",h.Id,first.Id,h.Version,first.Revision,"review-"+first.Id,"");
        e.AdoptManualResult(correction,Proof(first,2_000_000));int revision=first.Revision;
        e.AdoptManualResult(correction,Proof(first,2_000_000));
        check(first.Revision==revision&&first.Revisions[0].ManualVideo!.ElapsedUs==1_008_333,"manual correction appends a frozen proof and immutable retry does not create another version");
        reject(()=>e.AdoptManualResult(correction with{Note="changed request"},Proof(first,2_000_000)),"same manual operation ID cannot change contents");
        reject(()=>e.AdoptManualResult(correction with{RequestId="stale"},Proof(first,3_000_000)),"stale manual adoption cannot replace a newer result");
        var revoke=new ManualResultCommand("revoke",h.Id,first.Id,h.Version,first.Revision,"review-"+first.Id,"");e.RevokeManualResult(revoke);e.RevokeManualResult(revoke);
        check(first.ElapsedUs==null&&first.State==RunState.Pending&&first.Revisions.Count==3,"manual revoke is atomic, repeatable and preserves former results");
        e.SetStatus(first.Id,RunState.Dnf,"did not finish");
        reject(()=>e.AdoptManualResult(new("dnf-adopt",h.Id,first.Id,h.Version,first.Revision,"review-"+first.Id,""),Proof(first,2_000_000)),"manual adoption cannot silently restore DNF");
        var restore=new ManualResultCommand("empty-note-restore",h.Id,first.Id,h.Version,first.Revision,"","");e.RestoreManualRunner(restore);e.RestoreManualRunner(restore);
        check(first.State==RunState.Pending&&first.Revisions.Last().Note.Contains("裁判恢复"),"manual restore accepts no note and retains automatic history with immutable replay");
        e.CloseHeatForReview(h.Id,h.Version,"finished group; review later");
        var second=e.Members(h).Skip(1).First();
        e.AdoptManualResult(new("closed-review",h.Id,second.Id,h.Version,second.Revision,"review-"+second.Id,"closed group correction"),Proof(second,4_000_000));
        check(h.State==HeatState.Closed&&second.ElapsedUs==4_008_333,"closed group can be explicitly reviewed without reopening or blocking the next group");
        for(int i=0;i<50;i++){
            now+=1000000;var next=e.PrepareHeat(["m0"],"cycle "+i,new(10000,RoundingMode.Cut,true));e.ArmHeat(next.Id);
            var impulse=start with{EventId=Wire.Id(),DeviceNumber=(i+2).ToString(),HostUs=now+10,DeviceTimeUs=start.DeviceTimeUs+i+1};e.OnImpulse(impulse);
            e.CloseHeatForReview(next.Id,next.Version,"preserve unresolved");
        }
        check(e.Heats.Count==51&&e.Members(h).Count(r=>r.ElapsedUs!=null)==99,"50 subsequent groups do not steal the prior group's manual results or athlete identity");

        string folder=Path.Combine(Path.GetTempPath(),"manual-v5-"+Wire.Id());Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder,"sync-proof.key"),new byte[32]);
        using(var store=new Store(folder)){
            store.Save(e,"test",true);
            store.Log("nativeVideoZero",new TimingHub.NativeVideoZero("zero","original",0,1,null,null,"pending",null,"hash","request","now"));
            store.Log("nativeManualReview",new TimingHub.NativeManualReview("review","original",first.Id,0,1,"","hash","request",null,null,"pending","now"));
        }
        using(var db=new SqliteConnection("Data Source="+Path.Combine(folder,"timing.sqlite"))){db.Open();using var cmd=db.CreateCommand();cmd.CommandText="DROP TABLE native_video_zeros; DROP TABLE native_manual_reviews; PRAGMA user_version=4";cmd.ExecuteNonQuery();}
        using(var store=new Store(folder)){
            check(store.NativeRows<TimingHub.NativeVideoZero>("nativeVideoZero","original").Count==1&&store.NativeReviewsForRun<TimingHub.NativeManualReview>(first.Id).Count==1,"v5 migration indexes old native events without changing immutable records");
            var restored=new RaceEngine("restored");store.Load(restored);check(restored.Get(second.Id).Revisions.Last().ManualVideo!.ElapsedUs==4_008_333,"adopted manual proof survives SQLite restart");
        }
        string backup=Directory.GetFiles(folder,"timing.pre-v5-*.sqlite").Single();
        check(File.Exists(Path.ChangeExtension(backup,"sync-proof.key")),"v5 migration backs up proof key alongside consistent SQLite snapshot");
        using(var db=new SqliteConnection("Data Source="+backup)){db.Open();using var cmd=db.CreateCommand();cmd.CommandText="PRAGMA user_version";check((long)cmd.ExecuteScalar()! ==4,"v5 backup remains readable by previous-version recovery tooling");}
        string broken=Path.Combine(Path.GetTempPath(),"manual-failed-migration-"+Wire.Id());Directory.CreateDirectory(broken);
        string database=Path.Combine(broken,"timing.sqlite");
        using(var store=new Store(broken))store.Log("nativeVideoZero",new TimingHub.NativeVideoZero("old-zero","r",0,1,null,null,"pending",null,"hash","request","now"));
        using(var db=new SqliteConnection("Data Source="+database)){db.Open();using var cmd=db.CreateCommand();cmd.CommandText="DROP TABLE native_video_zeros; PRAGMA user_version=4; UPDATE events SET json='{}' WHERE kind='nativeVideoZero'";cmd.ExecuteNonQuery();}
        bool failed=false;try{using var store=new Store(broken);}catch(SqliteException){failed=true;}
        using(var db=new SqliteConnection("Data Source="+database)){db.Open();using var cmd=db.CreateCommand();cmd.CommandText="PRAGMA user_version";check(failed&&(long)cmd.ExecuteScalar()! ==4,"failed migration rolls back schema version and leaves the pre-upgrade database intact");cmd.CommandText="DELETE FROM events WHERE kind='nativeVideoZero'";cmd.ExecuteNonQuery();}
        using(var retry=new Store(broken))check(true,"failed migration releases the instance lock so corrected data can be retried");
    }
}
