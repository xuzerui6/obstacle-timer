using Microsoft.Data.Sqlite;
using ObstacleTimer.Core;
using ObstacleTimer.Desktop;

internal static class ClosedFinishReviewTests
{
    public static async Task Run(Action<bool,string> check,Action<Action,string> reject)
    {
        string folder=Path.Combine(Path.GetTempPath(),"closed-finish-review-"+Wire.Id());
        string heatId,runId,finishId;int auditCount;
        await using(var hub=new TimingHub(folder,TestPorts.Pair(),true))
        {
            hub.Engine.OnlinePhone="closed-review-phone";hub.Engine.TimyOnline=true;
            var athletes=Enumerable.Range(1,3).Select(i=>hub.AddAthlete(i.ToString(),"选手"+i,"")).ToArray();
            var h=hub.PrepareHeat(athletes.Select(a=>a.Id).ToArray(),"赛后匹配",new(10000,RoundingMode.Cut,true));
            heatId=h.Id;hub.ArmHeat(h.Id);hub.Inject("0001 C0 12:00:00.00 00");
            for(int i=1;i<=4;i++)hub.Inject($"{i:0000} C1 12:00:{i+9:00}.00 00");
            var r=hub.Engine.Members(h).ToArray();runId=r[0].Id;
            hub.SetStatus(r[2].Id,RunState.Dnf,"");hub.CloseHeatForReview(h.Id,h.Version,"");
            var next=hub.PrepareHeat([athletes[0].Id],"下一组正在比赛",new(10000,RoundingMode.Cut,true));
            hub.ArmHeat(next.Id);hub.Inject("0002 C0 13:00:00.00 00");int nextVersion=next.Version;
            void Rejected(Action action,string name){reject(action,name);h=hub.Engine.GetHeat(heatId);r=hub.Engine.Members(h).ToArray();next=hub.Engine.GetHeat(next.Id);}
            // Reproduces the original bug: both the engine and UI blocked this.
            hub.AssignFinish(h.Id,h.Finishes[1].Id,r[0].Id,h.Version,"");
            hub.AssignFinish(h.Id,h.Finishes[0].Id,r[1].Id,h.Version,"");
            check(r[0].BackupElapsedUs==11_000_000&&r[1].BackupElapsedUs==10_000_000&&r.All(x=>x.ElapsedUs==null),
                "closed groups allow arbitrary-order backup matching without adopting a score");
            check(h.State==HeatState.Closed&&!h.AcceptingFinishes&&h.StopRecordingRequested&&
                hub.Engine.ActiveHeat?.Id==next.Id&&next.Version==nextVersion&&next.State==HeatState.Running,
                "post-race matching never reopens capture or alters the next live group");
            var proof=new ManualVideoProof("original","manual-review","zero",1,0,43_208_000_000,4_000_000,
                43_212_000_000,12_000_000,h.Start!.EventId,new('a',64),new('b',64),SyncBounds:ManualResultTests.FixtureBounds);
            hub.Engine.AdoptManualResult(new("manual-result",h.Id,r[0].Id,h.Version,r[0].Revision,"manual-review",""),proof);
            long? manual=r[0].ElapsedUs;
            hub.SwapFinishes(h.Id,r[0].Id,r[1].Id,h.Version,"");
            check(r[0].BackupElapsedUs==10_000_000&&r[1].BackupElapsedUs==11_000_000&&r[0].ElapsedUs==manual&&r[0].OfficialSource=="manual-video",
                "swapping closed-group backups preserves the adopted manual video result");
            finishId=r[0].FinishEventId!;hub.UnassignFinish(h.Id,finishId,h.Version,"");
            check(r[0].FinishEventId==null&&r[0].BackupElapsedUs==null&&r[0].ElapsedUs==manual,
                "undoing a closed-group backup cannot erase an independent video result");
            Rejected(()=>hub.AssignFinish(h.Id,finishId,r[2].Id,h.Version,""),"DNF remains protected after closure until explicitly restored");
            Rejected(()=>hub.AssignFinish(h.Id,finishId,hub.Engine.Members(next).Single().Id,h.Version,""),"closed-group backup cannot bind a runner from the next group");
            Rejected(()=>hub.AssignFinish(h.Id,finishId,r[0].Id,h.Version-1,""),"stale post-race binding cannot overwrite a newer review");
            hub.IgnoreFinish(h.Id,finishId,h.Version,true,"");hub.IgnoreFinish(h.Id,finishId,h.Version,false,"");
            hub.ReviewEvent(h.Id,finishId,h.Version,false,"");hub.AssignFinish(h.Id,finishId,r[0].Id,h.Version,"");
            check(!h.Finishes.Single(f=>f.Id==finishId).Ignored&&r[0].ElapsedUs==manual,
                "restoring and checking a closed-group event retains video timing and original impulse");
            Rejected(()=>hub.AssignFinish(h.Id,finishId,r[1].Id,h.Version,""),"one-to-one finish ownership remains enforced after closure");
            Rejected(()=>hub.SelectOfficial(h.Id,r[0].Id,h.Version,"camera","",r[0].Revision-1),"closed camera-source changes reject stale runner revisions");
            hub.SelectOfficial(h.Id,r[0].Id,h.Version,"photocell-backup","",r[0].Revision);int revision=r[0].Revision;
            hub.SelectOfficial(h.Id,r[0].Id,h.Version,"photocell-backup","",r[0].Revision);
            check(r[0].OfficialSource=="photocell-backup"&&r[0].ElapsedUs==10_000_000&&r[0].Revision==revision,
                "explicit post-race backup adoption works once and keeps former video history");
            hub.UnassignFinish(h.Id,finishId,h.Version,"");
            check(r[0].ElapsedUs==null&&r[0].State==RunState.Pending&&r[0].Revisions.Any(v=>v.ManualVideo==proof),
                "undoing an adopted backup appends pending history without silently selecting video");
            foreach(var state in new[]{RunState.Dns,RunState.Dnf,RunState.Dsq})
            {
                hub.SetStatus(r[2].Id,state,"",h.Version,r[2].Revision);
                Rejected(()=>hub.AssignFinish(h.Id,h.Finishes[2].Id,r[2].Id,h.Version,""),"terminal state cannot be restored by closed-group matching: "+state);
                hub.RestoreRunner(h.Id,r[2].Id,h.Version,"",r[2].Revision);
            }
            hub.AssignFinish(h.Id,h.Finishes[2].Id,r[2].Id,h.Version,"");
            hub.Inject("0003 C1 13:00:05.00 00");
            check(h.Finishes.Count==4&&next.Finishes.Count==1&&next.Finishes[0].RunId==null,
                "new hardware finishes go only to the active group during historical matching");
            // Transaction rollback must include historical bindings and audit.
            int before=h.Version,history=hub.Engine.BindingHistory.Count;
            using(var db=new SqliteConnection("Data Source="+Path.Combine(folder,"timing.sqlite")))
            {
                db.Open();using var cmd=db.CreateCommand();
                cmd.CommandText="CREATE TRIGGER fail_closed_review BEFORE UPDATE ON heats BEGIN SELECT RAISE(ABORT,'forced-storage-failure'); END;";cmd.ExecuteNonQuery();
                bool failed=false;try{hub.AssignFinish(h.Id,finishId,r[0].Id,h.Version,"");}catch(SqliteException){failed=true;}
                check(failed&&hub.Engine.GetHeat(h.Id).Version==before&&hub.Engine.Get(runId).FinishEventId==null&&hub.Engine.BindingHistory.Count==history,
                    "failed post-race save rolls back binding, heat version and audit together");
                cmd.CommandText="DROP TRIGGER fail_closed_review";cmd.ExecuteNonQuery();
            }
            h=hub.Engine.GetHeat(heatId);hub.AssignFinish(h.Id,finishId,runId,h.Version,"");
            auditCount=hub.Engine.BindingHistory.Count;
            hub.DeleteHeat(h.Id,h.Version);
            Rejected(()=>hub.UnassignFinish(h.Id,finishId,h.Version,""),"deleted groups remain protected from post-race changes");
            hub.RestoreHeat(h.Id,h.Version,h.Name);auditCount+=2;
            hub.CloseHeatForReview(next.Id,next.Version,"");
            var dns=hub.PrepareHeat([athletes[2].Id,athletes[1].Id],"起跑前DNS赛后恢复",new(10000,RoundingMode.Cut,true));
            var dnsRun=hub.Engine.Members(dns).Single(r=>r.Athlete.Id==athletes[2].Id);hub.SetStatus(dnsRun.Id,RunState.Dns,"");
            hub.ArmHeat(dns.Id);hub.Inject("0003 C0 14:00:00.00 00");hub.Inject("0001 C1 14:00:09.00 00");
            hub.CloseHeatForReview(dns.Id,dns.Version,"");hub.RestoreRunner(dns.Id,dnsRun.Id,dns.Version,"",dnsRun.Revision);
            hub.AssignFinish(dns.Id,dns.Finishes[0].Id,dnsRun.Id,dns.Version,"");
            check(dnsRun.Start?.EventId==dns.Start!.EventId&&dnsRun.BackupElapsedUs==9_000_000&&dnsRun.ElapsedUs==null,
                "explicit post-race restoration attaches the original shared start without auto-adopting backup");
        }
        await using(var restarted=new TimingHub(folder,TestPorts.Pair(),true))
        {
            var h=restarted.Engine.GetHeat(heatId);var r=restarted.Engine.Get(runId);
            check(h.State==HeatState.Closed&&!h.AcceptingFinishes&&r.FinishEventId==finishId&&r.BackupElapsedUs==10_000_000&&r.ElapsedUs==null&&
                restarted.Engine.BindingHistory.Count>=auditCount,"restart preserves post-race bindings, closed capture state and full audit");
            string recordingDirectory=Path.Combine(folder,"native-recordings","purge-recording");
            Directory.CreateDirectory(recordingDirectory);File.WriteAllText(Path.Combine(recordingDirectory,"recording.mp4"),"fixture");
            restarted.DeleteHeat(h.Id,h.Version);h.DeletedAt=DateTimeOffset.UtcNow.AddDays(-31);
            restarted.PurgeExpiredDeletedHeats();
            check(restarted.Engine.Heats.All(x=>x.Id!=heatId)&&restarted.Engine.Runs.All(x=>x.Id!=runId),
                "expired deleted heat purges from engine state");
        }
        await using(var purged=new TimingHub(folder,TestPorts.Pair(),true))
        {
            check(purged.Engine.Heats.All(x=>x.Id!=heatId)&&purged.Engine.Runs.All(x=>x.Id!=runId)&&
                purged.Engine.BindingHistory.All(b=>b.HeatId!=heatId),
                "30-day purge survives restart without resurrecting rows");
        }
    }
}
