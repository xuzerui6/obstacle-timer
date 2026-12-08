using ObstacleTimer.Core;

internal static class OptionalNotesTests
{
 public static void Run(Action<bool,string> check){
  long now=1_000_000;var e=new RaceEngine("optional-notes",()=>now){OnlinePhone="phone",TimyOnline=true};
  e.Athletes.Add(new("a","1","甲",""));e.Athletes.Add(new("b","2","乙",""));
  var h=e.PrepareHeat(["a","b"],"无需备注",new(10000,RoundingMode.Cut,true));e.ArmHeat(h.Id);
  foreach(var raw in new[]{"0001 C0 12:00:00.00 00","0001 C1 12:00:01.00 00","0002 C1 12:00:02.00 00"})e.OnImpulse(TimyParser.Parse(raw,"timy","usb",++now)!);
  var r=e.Members(h).ToArray();var f=h.Finishes;
  e.AssignFinish(h.Id,f[0].Id,r[0].Id,h.Version,"");e.AssignFinish(h.Id,f[1].Id,r[1].Id,h.Version,"");
  e.SwapFinishes(h.Id,r[0].Id,r[1].Id,h.Version,"");e.UnassignFinish(h.Id,f[0].Id,h.Version,"");
  check(r[1].FinishEventId==null&&e.BindingHistory.Last().Note.Contains("撤销"),"swap and unassign require no typed note and still append history");
  e.IgnoreFinish(h.Id,f[0].Id,h.Version,true,"");e.IgnoreFinish(h.Id,f[0].Id,h.Version,false,"");
  e.ReviewEvent(h.Id,f[0].Id,h.Version,false,"");e.AssignFinish(h.Id,f[0].Id,r[1].Id,h.Version,"");
  check(f[0].ReviewNote.Length>0&&!f[0].Ignored,"explicit event review with no note records confirmation separately from missing review");
  e.SelectOfficialSource(h.Id,r[1].Id,h.Version,"photocell-backup","");
  check(r[1].OfficialSource=="photocell-backup"&&r[1].ElapsedUs==1_000_000,"explicit backup adoption accepts no note without changing one-to-one ownership");
  var backup=new ManualResultCommand("backup-no-note",h.Id,r[0].Id,h.Version,r[0].Revision,"","");e.AdoptManualBackup(backup);e.AdoptManualBackup(backup);
  check(r[0].OfficialSource=="photocell-backup"&&r[0].Revisions.Count==1&&r[0].Revisions[0].Note.Length>0,"backup command without note remains idempotent and records its action");
  foreach(var state in new[]{RunState.Dns,RunState.Dnf,RunState.Dsq}){
   e.SetStatus(r[0].Id,state,"");check(r[0].State==state&&r[0].Revisions.Last().Note.Length>0,"terminal status without note retains history: "+state);
   e.RestoreRunner(h.Id,r[0].Id,h.Version,"");
  }
  e.DeclareRecordingLost(h.Id,h.Version,"");e.CloseHeatForReview(h.Id,h.Version,"");e.ReopenHeat(h.Id,h.Version,"");
  check(h.State==HeatState.Pending&&h.EvidenceIncomplete&&h.RecordingNote.Length>0,"recording loss, closure and reopen accept empty notes without losing evidence or history");
 }
}
