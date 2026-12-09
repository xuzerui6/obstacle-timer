using System.Text.Json;
using Microsoft.Data.Sqlite;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public sealed partial class Store
{
    public void BackupTo(string path){
        using var target=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=path,Mode=SqliteOpenMode.ReadWriteCreate}.ToString());
        target.Open();db.BackupDatabase(target);
        string proof=Path.Combine(DirectoryPath,"sync-proof.key");
        if(File.Exists(proof))File.Copy(proof,Path.ChangeExtension(path,"sync-proof.key"),false);
    }
}

public sealed partial class TimingHub
{
    public void ExportAudit(string path){
        JsonElement body;
        lock (gate)
        {
            var recordings = store.NativeRecordings(limit:int.MaxValue,includeDeleted:true);
            body = JsonSerializer.SerializeToElement(new {appVersion=Wire.AppVersion,schema=5,nativeApiVersion=2,exportedUtc=DateTimeOffset.UtcNow,
            quality="人工视频／精度未验收",heats=Engine.Heats,runs=Engine.Runs,deviceImpulses=Engine.DeviceImpulses,
            bindings=Engine.BindingHistory,recordings,captureFingerprints=recordings.Select(r=>new{r.RecordingId,evidence=ReadNativeFingerprint(r.RecordingId)}),
            associations=store.ReadEvents<NativeRecordingLink>("nativeRecordingAssociated"),
            zeros=store.NativeRows<NativeVideoZero>("nativeVideoZero"),reviews=store.NativeRows<NativeManualReview>("nativeManualReview"),
            captures=NativeCaptureStates(),captureHistory=store.ReadEvents<NativeCaptureState>("nativeCaptureState")}, Wire.Json);
        }
        File.WriteAllText(path, JsonSerializer.Serialize(body, new JsonSerializerOptions(Wire.Json) { WriteIndented = true }));
    }
    public string BackupWorkspace(){
        lock(gate){
            if(Engine.ActiveHeat!=null||NativeCaptureStates().Any(s=>s.State is "starting" or "recording" or "stopping"))
                throw new DomainException("请先结束当前组次并确认手机停录，再备份数据");
            string folder=Path.Combine(DataDirectory,"backups",DateTime.Now.ToString("yyyyMMdd-HHmmss")+"-"+Wire.Id()[..8]);
            Directory.CreateDirectory(folder);store.BackupTo(Path.Combine(folder,"timing.sqlite"));
            ExportAudit(Path.Combine(folder,"audit.json"));
            File.WriteAllText(Path.Combine(folder,"READ-ME.txt"),"数据库与凭据一致性快照。原片保存在原数据目录的 native-recordings；恢复时须一并保留该目录。此快照未复制大原片，不可当作完整离线档案。\n原数据目录："+DataDirectory);
            return folder;
        }
    }
}
