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
            if (current > 6) throw new DomainException("数据由更新版本创建，请使用对应版本程序");
            if (current is >=1 and <=5)
            {
                using var backup = new SqliteConnection(new SqliteConnectionStringBuilder {
                    DataSource = Path.Combine(directory, (current<4?"timing.pre-v4-":current<5?"timing.pre-v5-":"timing.pre-v6-") + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-ffff") + ".sqlite") }.ToString());
                backup.Open(); db.BackupDatabase(backup);
                string proof=Path.Combine(directory,"sync-proof.key");if(File.Exists(proof))File.Copy(proof,Path.ChangeExtension(backup.DataSource,"sync-proof.key"),true);
            }
        }
        using var migration = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction=migration;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS athletes(id TEXT PRIMARY KEY, json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS competition_information(id TEXT PRIMARY KEY, json TEXT NOT NULL);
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
            CREATE TABLE IF NOT EXISTS qualification_checks(id TEXT PRIMARY KEY, recording_id TEXT, run_id TEXT, json TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS qualification_checks_run ON qualification_checks(recording_id,run_id);
            CREATE TABLE IF NOT EXISTS qualification_replays(id TEXT PRIMARY KEY, heat_id TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS native_recording_links(id TEXT PRIMARY KEY, heat_id TEXT NOT NULL, json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS native_recordings(id TEXT PRIMARY KEY, heat_id TEXT, created TEXT NOT NULL, json TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS native_recordings_heat ON native_recordings(heat_id,created);
            CREATE TABLE IF NOT EXISTS native_video_zeros(id TEXT PRIMARY KEY, recording_id TEXT NOT NULL, version INTEGER NOT NULL, json TEXT NOT NULL, UNIQUE(recording_id,version));
            CREATE TABLE IF NOT EXISTS native_manual_reviews(id TEXT PRIMARY KEY, recording_id TEXT NOT NULL, run_id TEXT NOT NULL, version INTEGER NOT NULL, json TEXT NOT NULL, UNIQUE(recording_id,run_id,version));
            CREATE INDEX IF NOT EXISTS native_reviews_run ON native_manual_reviews(run_id,version);
            INSERT INTO native_video_zeros SELECT json_extract(json,'$.requestId'),json_extract(json,'$.recordingId'),json_extract(json,'$.version'),json FROM events WHERE kind='nativeVideoZero' ON CONFLICT(id) DO NOTHING;
            INSERT INTO native_manual_reviews SELECT json_extract(json,'$.requestId'),json_extract(json,'$.recordingId'),json_extract(json,'$.runId'),json_extract(json,'$.version'),json FROM events WHERE kind='nativeManualReview' ON CONFLICT(id) DO NOTHING;
            PRAGMA user_version=6;
            """;
        cmd.ExecuteNonQuery();
        PrepareRecordingDirectory(migration);
        ScanNativeManifests(migration);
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
        foreach (var run in engine.Runs) run.HeatDeleted = run.HeatId != null && engine.Heats.Any(h => h.Id == run.HeatId && h.Deleted);
        using var flow = db.CreateCommand();
        flow.CommandText = "SELECT json FROM competition_information WHERE id='divisions'";
        if (flow.ExecuteScalar() is string json)
            engine.Divisions = JsonSerializer.Deserialize<List<Division>>(json, Wire.Json)!;
        flow.CommandText = "SELECT json FROM competition_information WHERE id='mixed'";
        if (flow.ExecuteScalar() is string mixed)
            engine.Teams = JsonSerializer.Deserialize<List<MixedEntry>>(mixed,Wire.Json)!;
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
        Upsert("competition_information","mixed",JsonSerializer.Serialize(engine.Teams,Wire.Json),tx);
        if (engine.Divisions.Count != 0 || kind=="athletesDeleted")
            Upsert("competition_information","divisions",JsonSerializer.Serialize(engine.Divisions,Wire.Json),tx);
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
    internal void RemoveRosterRows(HashSet<string> ids, SqliteTransaction tx)
    {
        using var cmd=db.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText="DELETE FROM athletes WHERE id=$id";
        var parameter=cmd.Parameters.Add("$id",SqliteType.Text);
        foreach(var id in ids)
        {
            parameter.Value=id;
            if(cmd.ExecuteNonQuery()!=1)throw new DomainException("名单已变更，请刷新后重试");
        }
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
    public void AddEvidence(string id, string kind, string runId, string hash, long length, string path, SqliteTransaction? transaction = null)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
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
    // Permanently removes purged heats: database rows first, then files.
    public void PurgeHeats(IReadOnlyList<RaceEngine.PurgedHeat> purged)
    {
        if (purged.Count == 0) return;
        var heatIds = purged.Select(p => p.HeatId).ToArray();
        var runIds = purged.SelectMany(p => p.RunIds).ToArray();
        var impulseIds = purged.SelectMany(p => p.ImpulseIds).ToArray();
        var recordingIds = new List<string>();
        var evidencePaths = new List<string>();
        using (var tx = db.BeginTransaction())
        {
            void Exec(string sql, params (string, object)[] parameters)
            {
                using var cmd = db.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = sql;
                foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
                cmd.ExecuteNonQuery();
            }
            string InList(string prefix, int count) => string.Join(",", Enumerable.Range(0, count).Select(i => "$" + prefix + i));
            (string, object)[] Params(string prefix, string[] values) => values.Select((v, i) => ("$" + prefix + i, (object)v)).ToArray();
            using (var cmd = db.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = $"SELECT id FROM native_recordings WHERE heat_id IN ({InList("h", heatIds.Length)})";
                foreach (var (name, value) in Params("h", heatIds)) cmd.Parameters.AddWithValue(name, value);
                using var reader = cmd.ExecuteReader(); while (reader.Read()) recordingIds.Add(reader.GetString(0));
            }
            if (recordingIds.Count > 0)
            {
                Exec($"DELETE FROM native_video_zeros WHERE recording_id IN ({InList("r", recordingIds.Count)})", Params("r", recordingIds.ToArray()));
                Exec($"DELETE FROM native_manual_reviews WHERE recording_id IN ({InList("r", recordingIds.Count)})", Params("r", recordingIds.ToArray()));
                Exec($"DELETE FROM events WHERE kind IN ('nativeVideoZero','nativeManualReview') AND json_extract(json,'$.recordingId') IN ({InList("r", recordingIds.Count)})", Params("r", recordingIds.ToArray()));
            }
            Exec($"DELETE FROM events WHERE json_extract(json,'$.heatId') IN ({InList("h", heatIds.Length)})", Params("h", heatIds));
            Exec($"DELETE FROM native_capture_states WHERE json_extract(json,'$.heatId') IN ({InList("h", heatIds.Length)})", Params("h", heatIds));
            Exec($"DELETE FROM native_recording_links WHERE heat_id IN ({InList("h", heatIds.Length)})", Params("h", heatIds));
            Exec($"DELETE FROM native_recordings WHERE heat_id IN ({InList("h", heatIds.Length)})", Params("h", heatIds));
            if (runIds.Length > 0)
            {
                using var cmd = db.CreateCommand(); cmd.Transaction = tx;
                cmd.CommandText = $"SELECT path FROM evidence WHERE run_id IN ({InList("u", runIds.Length)})";
                foreach (var (name, value) in Params("u", runIds)) cmd.Parameters.AddWithValue(name, value);
                using var reader = cmd.ExecuteReader(); while (reader.Read()) evidencePaths.Add(reader.GetString(0));
                Exec($"DELETE FROM evidence WHERE run_id IN ({InList("u", runIds.Length)})", Params("u", runIds));
                Exec($"DELETE FROM runs WHERE id IN ({InList("u", runIds.Length)})", Params("u", runIds));
            }
            if (impulseIds.Length > 0) Exec($"DELETE FROM device_impulses WHERE id IN ({InList("i", impulseIds.Length)})", Params("i", impulseIds));
            Exec($"DELETE FROM binding_history WHERE json_extract(json,'$.heatId') IN ({InList("h", heatIds.Length)})", Params("h", heatIds));
            Exec($"DELETE FROM heats WHERE id IN ({InList("h", heatIds.Length)})", Params("h", heatIds));
            tx.Commit();
        }
        foreach (var recordingId in recordingIds)
        {
            string directory = Path.Combine(RecordingDirectory, recordingId);
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
        foreach (var path in evidencePaths) if (File.Exists(path)) File.Delete(path);
    }
    public void Dispose() { db.Dispose(); instanceLock.Dispose(); }
}
