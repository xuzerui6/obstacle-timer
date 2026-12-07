using System.Text.Json;
using Microsoft.Data.Sqlite;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public sealed partial class Store : IDisposable
{
    private readonly SqliteConnection db;
    private readonly FileStream instanceLock;
    public string DirectoryPath { get; }
    public Store(string directory)
    {
        DirectoryPath = directory;
        Directory.CreateDirectory(directory);
        try { instanceLock = new FileStream(Path.Combine(directory, "host.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { throw new DomainException("这个数据目录的计时程序已在运行，请回到已打开的窗口"); }
        db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory, "timing.sqlite"), Mode = SqliteOpenMode.ReadWriteCreate }.ToString());
        try {
        db.Open();
        using (var version = db.CreateCommand())
        {
            version.CommandText = "PRAGMA user_version";
            long current = (long)version.ExecuteScalar()!;
            if (current > 5) throw new DomainException("数据由更新版本创建，请使用对应版本程序");
            if (current is >=1 and <=4)
            {
                using var backup = new SqliteConnection(new SqliteConnectionStringBuilder {
                    DataSource = Path.Combine(directory, (current<4?"timing.pre-v4-":"timing.pre-v5-") + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-ffff") + ".sqlite") }.ToString());
                backup.Open(); db.BackupDatabase(backup);
                string proof=Path.Combine(directory,"sync-proof.key");if(File.Exists(proof))File.Copy(proof,Path.ChangeExtension(backup.DataSource,"sync-proof.key"),true);
            }
        }
        using var migration = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction=migration;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS athletes(id TEXT PRIMARY KEY, json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS runs(id TEXT PRIMARY KEY, json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS events(id TEXT PRIMARY KEY, created TEXT NOT NULL, kind TEXT NOT NULL, json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS evidence(id TEXT NOT NULL, kind TEXT NOT NULL, run_id TEXT NOT NULL,
              sha256 TEXT NOT NULL, length INTEGER NOT NULL, path TEXT NOT NULL, PRIMARY KEY(id,kind));
            CREATE TABLE IF NOT EXISTS heats(id TEXT PRIMARY KEY, json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS device_impulses(id TEXT PRIMARY KEY, json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS binding_history(id TEXT PRIMARY KEY, json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS validation_profiles(id TEXT PRIMARY KEY, json TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS events_kind ON events(kind);
            CREATE TABLE IF NOT EXISTS native_capture_states(id TEXT PRIMARY KEY, version INTEGER NOT NULL, json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS native_recording_links(id TEXT PRIMARY KEY, heat_id TEXT NOT NULL, json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS native_recordings(id TEXT PRIMARY KEY, heat_id TEXT, created TEXT NOT NULL, json TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS native_recordings_heat ON native_recordings(heat_id,created);
            CREATE TABLE IF NOT EXISTS native_video_zeros(id TEXT PRIMARY KEY, recording_id TEXT NOT NULL, version INTEGER NOT NULL, json TEXT NOT NULL, UNIQUE(recording_id,version));
            CREATE TABLE IF NOT EXISTS native_manual_reviews(id TEXT PRIMARY KEY, recording_id TEXT NOT NULL, run_id TEXT NOT NULL, version INTEGER NOT NULL, json TEXT NOT NULL, UNIQUE(recording_id,run_id,version));
            CREATE INDEX IF NOT EXISTS native_reviews_run ON native_manual_reviews(run_id,version);
            INSERT INTO native_video_zeros SELECT json_extract(json,'$.requestId'),json_extract(json,'$.recordingId'),json_extract(json,'$.version'),json FROM events WHERE kind='nativeVideoZero' ON CONFLICT(id) DO NOTHING;
            INSERT INTO native_manual_reviews SELECT json_extract(json,'$.requestId'),json_extract(json,'$.recordingId'),json_extract(json,'$.runId'),json_extract(json,'$.version'),json FROM events WHERE kind='nativeManualReview' ON CONFLICT(id) DO NOTHING;
            PRAGMA user_version=5;
            """;
        cmd.ExecuteNonQuery();
        foreach(var folder in Directory.Exists(Path.Combine(directory,"native-recordings"))?Directory.GetDirectories(Path.Combine(directory,"native-recordings")):[]){
            try{string path=Path.Combine(folder,"manifest.json");if(File.Exists(path)){using var doc=JsonDocument.Parse(File.ReadAllText(path));IndexRecording(doc.RootElement,migration);}}
            catch(Exception ex)when(ex is IOException or JsonException or KeyNotFoundException){}
        }
        migration.Commit();
        using var settings=db.CreateCommand();settings.CommandText="PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON;";settings.ExecuteNonQuery();
        }catch{db.Dispose();instanceLock.Dispose();throw;}
    }
    public void Load(RaceEngine engine)
    {
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = "SELECT json FROM athletes ORDER BY rowid";
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) engine.Athletes.Add(JsonSerializer.Deserialize<Athlete>(reader.GetString(0), Wire.Json)!);
        }
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = "SELECT json FROM runs ORDER BY rowid";
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) engine.Runs.Add(JsonSerializer.Deserialize<RaceRun>(reader.GetString(0), Wire.Json)!);
        }
        LoadRows("heats", engine.Heats); LoadRows("device_impulses", engine.DeviceImpulses); LoadRows("binding_history", engine.BindingHistory);
        LoadRows("validation_profiles", engine.ValidationProfiles);
        engine.RecoverAfterRestart();
    }
    private void LoadRows<T>(string table, List<T> target)
    {
        using var cmd = db.CreateCommand(); cmd.CommandText = "SELECT json FROM " + table + " ORDER BY rowid";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) target.Add(JsonSerializer.Deserialize<T>(reader.GetString(0), Wire.Json)!);
    }
    public void Save(RaceEngine engine, string kind, object detail,Action<SqliteTransaction>? extra=null)
    {
        using var tx = db.BeginTransaction();
        foreach (var a in engine.Athletes) Upsert("athletes", a.Id, JsonSerializer.Serialize(a, Wire.Json), tx);
        foreach (var r in engine.Runs) Upsert("runs", r.Id, JsonSerializer.Serialize(r, Wire.Json), tx);
        foreach (var h in engine.Heats) Upsert("heats", h.Id, JsonSerializer.Serialize(h, Wire.Json), tx);
        foreach (var i in engine.DeviceImpulses) Upsert("device_impulses", i.EventId, JsonSerializer.Serialize(i, Wire.Json), tx);
        foreach (var b in engine.BindingHistory) Upsert("binding_history", b.Id, JsonSerializer.Serialize(b, Wire.Json), tx);
        foreach (var p in engine.ValidationProfiles) Upsert("validation_profiles", p.Id, JsonSerializer.Serialize(p, Wire.Json), tx);
        extra?.Invoke(tx);
        Log(kind, detail, tx);
        tx.Commit();
    }
    private void Upsert(string table, string id, string json, SqliteTransaction tx)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = $"INSERT INTO {table}(id,json) VALUES($id,$json) ON CONFLICT(id) DO UPDATE SET json=excluded.json";
        cmd.Parameters.AddWithValue("$id", id); cmd.Parameters.AddWithValue("$json", json); cmd.ExecuteNonQuery();
    }
    public void Log(string kind, object detail, SqliteTransaction? tx = null, string? eventId = null)
    {
        if(tx==null){using var own=db.BeginTransaction();Log(kind,detail,own,eventId);own.Commit();return;}
        string json=JsonSerializer.Serialize(detail,Wire.Json);
        using var cmd=db.CreateCommand();cmd.Transaction=tx;cmd.CommandText="INSERT INTO events VALUES($id,$created,$kind,$json)";
        cmd.Parameters.AddWithValue("$id",eventId??Wire.Id());cmd.Parameters.AddWithValue("$created",DateTimeOffset.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$kind",kind);cmd.Parameters.AddWithValue("$json",json);cmd.ExecuteNonQuery();
        if(kind is "nativeVideoZero" or "nativeManualReview"){
            using var doc=JsonDocument.Parse(json);var row=doc.RootElement;
            using var index=db.CreateCommand();index.Transaction=tx;
            index.CommandText=kind=="nativeVideoZero"?"INSERT INTO native_video_zeros VALUES($id,$recording,$version,$json)":"INSERT INTO native_manual_reviews VALUES($id,$recording,$run,$version,$json)";
            index.Parameters.AddWithValue("$id",row.GetProperty("requestId").GetString());index.Parameters.AddWithValue("$recording",row.GetProperty("recordingId").GetString());
            if(kind=="nativeManualReview")index.Parameters.AddWithValue("$run",row.GetProperty("runId").GetString());
            index.Parameters.AddWithValue("$version",row.GetProperty("version").GetInt32());index.Parameters.AddWithValue("$json",json);index.ExecuteNonQuery();
        }
    }
    private void IndexRecording(JsonElement row,SqliteTransaction? tx=null){
        using var cmd=db.CreateCommand();cmd.Transaction=tx;cmd.CommandText="INSERT OR IGNORE INTO native_recordings VALUES($id,$heat,$created,$json)";
        cmd.Parameters.AddWithValue("$id",row.GetProperty("recordingId").GetString());
        cmd.Parameters.AddWithValue("$heat",row.TryGetProperty("heatId",out var heat)&&heat.ValueKind==JsonValueKind.String?(object)heat.GetString()!:DBNull.Value);
        cmd.Parameters.AddWithValue("$created",row.GetProperty("createdUtc").GetString());cmd.Parameters.AddWithValue("$json",row.GetRawText());cmd.ExecuteNonQuery();
    }
    public void IndexRecording(object row)=>IndexRecording(JsonSerializer.SerializeToElement(row,Wire.Json));
    public List<T> NativeRecordings<T>(string? heat=null,int limit=1000){using var cmd=db.CreateCommand();cmd.CommandText="SELECT json FROM native_recordings WHERE ($heat IS NULL OR heat_id=$heat OR heat_id IS NULL) ORDER BY created DESC LIMIT $limit";cmd.Parameters.AddWithValue("$heat",(object?)heat??DBNull.Value);cmd.Parameters.AddWithValue("$limit",limit);return ReadJsonRows<T>(cmd);}
    public List<T> NativeRows<T>(string kind,string? recording=null,string? id=null){
        string table=kind switch{"nativeVideoZero"=>"native_video_zeros","nativeManualReview"=>"native_manual_reviews",_=>throw new ArgumentException("Unknown native record kind")};
        using var cmd=db.CreateCommand();var predicates=new List<string>();
        if(recording!=null){predicates.Add("recording_id=$recording");cmd.Parameters.AddWithValue("$recording",recording);}
        if(id!=null){predicates.Add("id=$id");cmd.Parameters.AddWithValue("$id",id);}
        cmd.CommandText="SELECT json FROM "+table+(predicates.Count>0?" WHERE "+string.Join(" AND ",predicates):"")+" ORDER BY rowid";
        return ReadJsonRows<T>(cmd);
    }
    public List<T> NativeReviewsForRun<T>(string run){using var cmd=db.CreateCommand();cmd.CommandText="SELECT json FROM native_manual_reviews WHERE run_id=$run ORDER BY rowid";cmd.Parameters.AddWithValue("$run",run);return ReadJsonRows<T>(cmd);}
    public long EvidenceLength(string id,string kind,string owner){using var cmd=db.CreateCommand();cmd.CommandText="SELECT length FROM evidence WHERE id=$id AND kind=$kind AND run_id=$run";cmd.Parameters.AddWithValue("$id",id);cmd.Parameters.AddWithValue("$kind",kind);cmd.Parameters.AddWithValue("$run",owner);return cmd.ExecuteScalar() is long n?n:-1;}
    private static List<T> ReadJsonRows<T>(SqliteCommand cmd){using var reader=cmd.ExecuteReader();var rows=new List<T>();while(reader.Read())rows.Add(JsonSerializer.Deserialize<T>(reader.GetString(0),Wire.Json)!);return rows;}
    public DeviceClockReading? FindDeviceClock(string id)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT json FROM events WHERE id=$id AND kind='deviceClock'";
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteScalar() is string json ? JsonSerializer.Deserialize<DeviceClockReading>(json, Wire.Json) : null;
    }
    public List<T> ReadEvents<T>(string kind)
    {
        using var cmd=db.CreateCommand();cmd.CommandText="SELECT json FROM events WHERE kind=$kind ORDER BY rowid";cmd.Parameters.AddWithValue("$kind",kind);
        using var reader=cmd.ExecuteReader();var rows=new List<T>();while(reader.Read())rows.Add(JsonSerializer.Deserialize<T>(reader.GetString(0),Wire.Json)!);return rows;
    }
    public void AddEvidence(string id, string kind, string runId, string hash, long length, string path)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT OR IGNORE INTO evidence VALUES($id,$kind,$run,$hash,$length,$path)";
        cmd.Parameters.AddWithValue("$id", id); cmd.Parameters.AddWithValue("$kind", kind); cmd.Parameters.AddWithValue("$run", runId);
        cmd.Parameters.AddWithValue("$hash", hash); cmd.Parameters.AddWithValue("$length", length); cmd.Parameters.AddWithValue("$path", path); cmd.ExecuteNonQuery();
    }
    public bool HasEvidence(string id, string kind, string runId)
    {
        using var cmd = db.CreateCommand(); cmd.CommandText = "SELECT COUNT(*) FROM evidence WHERE id=$id AND kind=$kind AND run_id=$run";
        cmd.Parameters.AddWithValue("$id", id); cmd.Parameters.AddWithValue("$kind", kind); cmd.Parameters.AddWithValue("$run", runId);
        return (long)cmd.ExecuteScalar()! > 0;
    }
    public string EvidenceHash(string id,string kind,string owner)
    {
        using var cmd=db.CreateCommand();cmd.CommandText="SELECT sha256 FROM evidence WHERE id=$id AND kind=$kind AND run_id=$owner";
        cmd.Parameters.AddWithValue("$id",id);cmd.Parameters.AddWithValue("$kind",kind);cmd.Parameters.AddWithValue("$owner",owner);
        return cmd.ExecuteScalar() as string ?? "";
    }
    public void Dispose() { db.Dispose(); instanceLock.Dispose(); }
}
