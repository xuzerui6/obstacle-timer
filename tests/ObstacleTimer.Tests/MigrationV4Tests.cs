using Microsoft.Data.Sqlite;
using ObstacleTimer.Core;
using ObstacleTimer.Desktop;
internal static class MigrationV4Tests
{
 public static void Run(Action<bool,string> check){
  var path=Path.Combine(Path.GetTempPath(),"ObstacleTimer-v3-migration-"+Wire.Id());Directory.CreateDirectory(path);
  var original=Path.Combine(path,"retained-original.bin");File.WriteAllText(original,"unchanged original recording fragments");
  var e=new RaceEngine("v3-session",()=>1000000){OnlinePhone="phone",TimyOnline=true};e.Athletes.Add(new("a","7","旧硬件成绩",""));
  var h=e.PrepareHeat(["a"],"旧组",new(10000,RoundingMode.Cut,true),false,"timy-device");e.ArmHeat(h.Id);
  e.OnImpulse(TimyParser.Parse("0001 C0M 12:00:00.00 00","timy","usb",1000000)!);e.OnImpulse(TimyParser.Parse("0001 C1M 12:00:03.57 00","timy","usb",2000000)!);
  var r=e.Members(h).Single();e.AssignFinish(h.Id,h.Finishes[0].Id,r.Id,h.Version,"旧版绑定");h.RecordingStopped=true;e.CloseHeat(h.Id,h.Version);
  using(var store=new Store(path))store.Save(e,"fixture","v3 source");
  using(var db=new SqliteConnection("Data Source="+Path.Combine(path,"timing.sqlite"))){db.Open();using var command=db.CreateCommand();command.CommandText="PRAGMA user_version=3";command.ExecuteNonQuery();}
  void Manifest(string id,string content){
   var directory=Path.Combine(path,"native-recordings",id);Directory.CreateDirectory(directory);
   File.WriteAllText(Path.Combine(directory,"manifest.json"),content);
  }
  var manifest=new TimingHub.NativeRecording("valid","phone",h.SessionId,h.Id,"2026-12-06T00:00:00Z");
  Manifest("valid",System.Text.Json.JsonSerializer.Serialize(manifest,Wire.Json));
  string oldVideo=Path.Combine(path,"native-recordings","valid","video.mp4");
  File.WriteAllText(oldVideo,"original");
  using(var db=new SqliteConnection("Data Source="+Path.Combine(path,"timing.sqlite"))){
   db.Open();using var cmd=db.CreateCommand();
   cmd.CommandText="INSERT INTO evidence VALUES('fixture','video','run','hash',8,$path)";
   cmd.Parameters.AddWithValue("$path",oldVideo);cmd.ExecuteNonQuery();
  }
  Manifest("broken","{");
  Manifest("wrong-type","""{"recordingId":"wrong-type","deviceId":99,"sessionId":"v3-session","createdUtc":"2026-12-06T00:00:00Z"}""");
  Manifest("wrong-folder",System.Text.Json.JsonSerializer.Serialize(manifest,Wire.Json));
  Manifest("wrong-owner",System.Text.Json.JsonSerializer.Serialize(manifest with{RecordingId="wrong-owner",DeviceId="other"},Wire.Json));
  using(var store=new Store(path)){
   check(store.NativeRecordings(h.Id).Single()==manifest&&store.NativeRecordings().Single()==manifest,"global and heat recording indexes retain the same valid manifest when neighbors are damaged");
   var issues=store.NativeManifestIssues();
   check(issues.Length==4&&issues.All(item=>item.Directory==Path.Combine(path,"终点录像",item.RecordingId)&&item.Reason.Length>0)
    &&issues.Select(item=>item.RecordingId).ToHashSet().SetEquals(["broken","wrong-type","wrong-folder","wrong-owner"]),
    "malformed JSON, wrong field types and identity mismatches are isolated with recording IDs and directories");
   var restored=new RaceEngine("v4-session");store.Load(restored);var result=restored.Get(r.Id);
   check(result.ElapsedUs==3570000&&result.TimingMethod=="timy-device"&&result.Revision==1,"v3 to v4 preserves original hardware score/source and revisions");
   check(restored.GetHeat(h.Id).State==HeatState.Closed&&restored.DeviceImpulses.Count==2&&restored.BindingHistory.Count==2,"v4 migration preserves raw impulses, closed state and binding history");
   store.Save(restored,"upgraded","v4");
  }
  using(var db=new SqliteConnection("Data Source="+Path.Combine(path,"timing.sqlite"))){
   db.Open();using var cmd=db.CreateCommand();cmd.CommandText="SELECT path FROM evidence WHERE id='fixture'";
   string migrated=(string)cmd.ExecuteScalar()!;
   check(migrated==Path.Combine(path,"终点录像","valid","video.mp4")&&File.ReadAllText(migrated)=="original"&&!Directory.Exists(Path.Combine(path,"native-recordings")),"legacy recordings and evidence paths move together without changing original bytes");
  }
  var backup=Directory.GetFiles(path,"timing.pre-v4-*.sqlite").Single();
  using(var db=new SqliteConnection("Data Source="+backup)){db.Open();using var command=db.CreateCommand();command.CommandText="PRAGMA user_version";check((long)command.ExecuteScalar()! ==3,"SQLite backup retains pre-migration schema before any v4 changes");command.CommandText="SELECT COUNT(*) FROM device_impulses";check((long)command.ExecuteScalar()! ==2,"SQLite backup includes all original device events");}
  using(var store=new Store(path))check(Directory.GetFiles(path,"timing.pre-v4-*.sqlite").Length==1,"reopening v4 never overwrites or duplicates migration backup");
  using(var db=new SqliteConnection("Data Source="+Path.Combine(path,"timing.sqlite"))){
   db.Open();using var command=db.CreateCommand();
   command.CommandText="CREATE TRIGGER fail_manifest_index BEFORE INSERT ON native_recordings BEGIN SELECT RAISE(ABORT,'forced-manifest-db-failure'); END";command.ExecuteNonQuery();
  }
  bool reportsDatabaseFailure=false;
  try{using var failed=new Store(path);}catch(SqliteException){reportsDatabaseFailure=true;}
  check(reportsDatabaseFailure,"database failure indexing a valid manifest is propagated");
  check(File.ReadAllText(original)=="unchanged original recording fragments","migration leaves existing original fragments untouched");
 }
}
