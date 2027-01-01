using System.Text.Json;
using Microsoft.Data.Sqlite;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;
public sealed partial class Store
{
    public sealed record NativeManifestIssue(string RecordingId, string Directory, string Reason);
    private readonly Dictionary<string, NativeManifestIssue> nativeManifestIssues = new(StringComparer.Ordinal);
    private readonly HashSet<string> validNativeManifests = new(StringComparer.Ordinal);

    public NativeManifestIssue[] NativeManifestIssues() => nativeManifestIssues.Values.ToArray();

    internal bool HostedSession(string session)
    {
        using var query = db.CreateCommand();
        query.CommandText = "SELECT 1 FROM events WHERE kind='hostStarted' AND json_extract(json,'$.sessionId')=$session LIMIT 1";
        query.Parameters.AddWithValue("$session", session);
        return query.ExecuteScalar() != null;
    }

    internal static bool ValidNativeManifest(TimingHub.NativeRecording row, string directoryId) =>
        TimingHub.SafeId(row.RecordingId) && row.RecordingId == directoryId &&
        TimingHub.SafeId(row.DeviceId) && TimingHub.SafeId(row.SessionId) &&
        (row.HeatId == null || TimingHub.SafeId(row.HeatId)) &&
        (row.ComputerId == null || TimingHub.SafeId(row.ComputerId)) &&
        DateTimeOffset.TryParse(row.CreatedUtc, out _);

    internal static TimingHub.NativeRecording ReadNativeManifest(string path)
    {
        string id = Path.GetFileName(Path.GetDirectoryName(path))!;
        var row = JsonSerializer.Deserialize<TimingHub.NativeRecording>(File.ReadAllText(path), Wire.Json);
        if (row == null || !ValidNativeManifest(row, id)) throw new DomainException("录像清单身份、目录或时间无效");
        return row;
    }

    internal string RecordingDirectory => Path.Combine(DirectoryPath, "终点录像");

    private void PrepareRecordingDirectory(SqliteTransaction transaction)
    {
        string legacy = Path.Combine(DirectoryPath, "native-recordings");
        string target = RecordingDirectory;
        if (Directory.Exists(legacy))
        {
            if (!Directory.Exists(target)) Directory.Move(legacy, target);
            else
            {
                // A previous version may have written new recordings after the upgrade.
                var entries = Directory.GetFileSystemEntries(legacy);
                foreach (string entry in entries)
                    if (Path.Exists(Path.Combine(target, Path.GetFileName(entry))))
                        throw new DomainException("新旧录像目录中有同名项目，请先备份并核对：" + entry);
                foreach (string entry in entries)
                {
                    string destination = Path.Combine(target, Path.GetFileName(entry));
                    if (Directory.Exists(entry)) Directory.Move(entry, destination);
                    else File.Move(entry, destination);
                }
                Directory.Delete(legacy, recursive: false);
            }
        }
        Directory.CreateDirectory(target);

        // Repeat on reopen if a crash separated the filesystem move and SQLite commit.
        using var update = db.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = """
            UPDATE evidence SET path = $new || substr(path, length($old) + 1)
            WHERE substr(path, 1, length($old)) = $old COLLATE NOCASE
            """;
        update.Parameters.AddWithValue("$old", legacy + Path.DirectorySeparatorChar);
        update.Parameters.AddWithValue("$new", target + Path.DirectorySeparatorChar);
        update.ExecuteNonQuery();
    }

    private void ScanNativeManifests(SqliteTransaction transaction)
    {
        string root = RecordingDirectory;
        using var heatQuery = db.CreateCommand();
        heatQuery.Transaction = transaction;
        heatQuery.CommandText = "SELECT json FROM heats";
        var heats = ReadJsonRows<Heat>(heatQuery).ToDictionary(h => h.Id);

        foreach (string folder in Directory.EnumerateDirectories(root))
        {
            string id = Path.GetFileName(folder);
            string path = Path.Combine(folder, "manifest.json");
            TimingHub.NativeRecording row;
            try
            {
                row = ReadNativeManifest(path);
                if (row.HeatId is { } heatId &&
                    (!heats.TryGetValue(heatId, out var heat) || heat.DeviceId != row.DeviceId || heat.SessionId != row.SessionId))
                    throw new DomainException("录像身份与登记组次不符");
            }
            catch (Exception ex) when (ex is JsonException or DomainException or IOException or UnauthorizedAccessException)
            {
                RecordNativeManifestIssue(id, folder, ex.Message);
                continue;
            }
            if (IndexedManifest(id, transaction) is { } registered && registered != row)
            {
                RecordNativeManifestIssue(id, folder, "录像清单与已登记身份不符");
                continue;
            }
            IndexRecording(row, transaction);
        }
    }

    private void RecordNativeManifestIssue(string id, string folder, string reason)
    {
        nativeManifestIssues[id] = new(id, folder, reason);
        System.Diagnostics.Trace.TraceWarning("Native manifest {0} ({1}): {2}", id, folder, reason);
    }

    private TimingHub.NativeRecording? IndexedManifest(string id, SqliteTransaction? transaction)
    {
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT json FROM native_recordings WHERE id=$id";
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteScalar() is string json ? JsonSerializer.Deserialize<TimingHub.NativeRecording>(json, Wire.Json) : null;
    }

    public void IndexRecording(TimingHub.NativeRecording row) => IndexRecording(row, null);

    private void IndexRecording(TimingHub.NativeRecording row, SqliteTransaction? transaction)
    {
        if (transaction == null && IndexedManifest(row.RecordingId, null) is { } indexed && indexed != row)
            throw new DomainException("录像清单与已登记身份不符");
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO native_recordings VALUES($id,$heat,$created,$json)
            ON CONFLICT(id) DO UPDATE SET
                heat_id=COALESCE((SELECT heat_id FROM native_recording_links WHERE id=$id),$heat),
                created=$created,json=$json
            """;
        command.Parameters.AddWithValue("$id", row.RecordingId);
        command.Parameters.AddWithValue("$heat", (object?)row.HeatId ?? DBNull.Value);
        command.Parameters.AddWithValue("$created", row.CreatedUtc);
        command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(row, Wire.Json));
        command.ExecuteNonQuery();
        validNativeManifests.Add(row.RecordingId);
        nativeManifestIssues.Remove(row.RecordingId);
    }

    public TimingHub.NativeRecording? NativeRecording(string id)
    {
        if (!validNativeManifests.Contains(id)) return null;
        using var command = db.CreateCommand();
        command.CommandText = "SELECT json,heat_id FROM native_recordings WHERE id=$id";
        command.Parameters.AddWithValue("$id", id);
        using var rows = command.ExecuteReader();
        return rows.Read() ? ReadIndexedRecording(rows) : null;
    }

    public List<TimingHub.NativeRecording> NativeRecordings(string? heat = null, int limit = 1000, bool includeDeleted = false)
    {
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT json,heat_id,id FROM native_recordings
            WHERE ($heat IS NULL OR heat_id=$heat)
            AND ($deleted=1 OR NOT EXISTS(SELECT 1 FROM heats WHERE heats.id=native_recordings.heat_id AND json_extract(heats.json,'$.deleted')=1))
            ORDER BY created DESC
            """;
        command.Parameters.AddWithValue("$heat", (object?)heat ?? DBNull.Value);
        command.Parameters.AddWithValue("$deleted", includeDeleted ? 1 : 0);
        using var rows = command.ExecuteReader();
        var recordings = new List<TimingHub.NativeRecording>();
        while (recordings.Count < limit && rows.Read())
            if (validNativeManifests.Contains(rows.GetString(2))) recordings.Add(ReadIndexedRecording(rows));
        return recordings;
    }

    private static TimingHub.NativeRecording ReadIndexedRecording(SqliteDataReader reader)
    {
        var manifest = JsonSerializer.Deserialize<TimingHub.NativeRecording>(reader.GetString(0), Wire.Json)
            ?? throw new JsonException("Indexed recording manifest is missing.");
        return manifest with { HeatId = reader.IsDBNull(1) ? null : reader.GetString(1) };
    }

    public List<T> NativeStates<T>(){using var cmd=db.CreateCommand();cmd.CommandText="SELECT json FROM native_capture_states ORDER BY rowid";return ReadJsonRows<T>(cmd);}
    public TimingHub.NativeCaptureState[] NativeCapturesFor(string? activeHeatId, string? viewedHeatId, string? recordingId)
    {
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT json FROM native_capture_states
            WHERE id=$recording OR json_extract(json,'$.heatId') IN ($active,$viewed)
            ORDER BY rowid
            """;
        command.Parameters.AddWithValue("$recording", (object?)recordingId ?? DBNull.Value);
        command.Parameters.AddWithValue("$active", (object?)activeHeatId ?? DBNull.Value);
        command.Parameters.AddWithValue("$viewed", (object?)viewedHeatId ?? DBNull.Value);
        return ReadJsonRows<TimingHub.NativeCaptureState>(command).ToArray();
    }

    public string? LatestNativeReviewId(string runId)
    {
        using var command = db.CreateCommand();
        command.CommandText = "SELECT id FROM native_manual_reviews WHERE run_id=$run ORDER BY rowid DESC LIMIT 1";
        command.Parameters.AddWithValue("$run", runId);
        return command.ExecuteScalar() as string;
    }

    public TimingHub.QualificationCheck? LatestCheck(string recording, string run)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT json FROM qualification_checks WHERE recording_id=$id AND run_id=$run ORDER BY rowid DESC LIMIT 1";
        cmd.Parameters.AddWithValue("$id", recording);
        cmd.Parameters.AddWithValue("$run", run);
        return cmd.ExecuteScalar() is string json ? JsonSerializer.Deserialize<TimingHub.QualificationCheck>(json, Wire.Json) : null;
    }

    public Dictionary<string,string> ReplayLinks()
    {
        using var cmd = db.CreateCommand();
        // Existing manual links take priority over earlier automatic review records.
        cmd.CommandText = """
            SELECT id, heat_id FROM qualification_replays
            UNION ALL
            SELECT recording_id, json_extract(json,'$.request.heatId')
            FROM qualification_checks WHERE rowid IN
                (SELECT MAX(rowid) FROM qualification_checks GROUP BY recording_id)
            AND recording_id NOT IN (SELECT id FROM qualification_replays)
            """;
        using var reader = cmd.ExecuteReader();
        var links = new Dictionary<string,string>();
        while (reader.Read()) links.Add(reader.GetString(0), reader.GetString(1));
        return links;
    }

    public T? NativeLink<T>(string recording){using var cmd=db.CreateCommand();cmd.CommandText="SELECT json FROM native_recording_links WHERE id=$id";cmd.Parameters.AddWithValue("$id",recording);return cmd.ExecuteScalar() is string json?JsonSerializer.Deserialize<T>(json,Wire.Json):default;}
    public void SaveNativeState(object row,string id,int version,SqliteTransaction? tx=null){
        if(tx==null){using var own=db.BeginTransaction();SaveNativeState(row,id,version,own);own.Commit();return;}
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="INSERT INTO native_capture_states VALUES($id,$version,$json) ON CONFLICT(id) DO UPDATE SET version=$version,json=$json";
        cmd.Parameters.AddWithValue("$id",id);cmd.Parameters.AddWithValue("$version",version);cmd.Parameters.AddWithValue("$json",JsonSerializer.Serialize(row,Wire.Json));cmd.ExecuteNonQuery();
        Log("nativeCaptureState",row,tx,"native-capture-"+id+"-"+version);
    }
    public void SaveNativeLink(object row,string recording,string heat){
        using var tx=db.BeginTransaction();using var cmd=db.CreateCommand();cmd.Transaction=tx;cmd.CommandText="INSERT INTO native_recording_links VALUES($id,$heat,$json); UPDATE native_recordings SET heat_id=$heat WHERE id=$id";
        cmd.Parameters.AddWithValue("$id",recording);cmd.Parameters.AddWithValue("$heat",heat);cmd.Parameters.AddWithValue("$json",JsonSerializer.Serialize(row,Wire.Json));cmd.ExecuteNonQuery();Log("nativeRecordingAssociated",row,tx);tx.Commit();
    }

    public HashSet<string> NativeFileReceipts(string id)
    {
        using var command = db.CreateCommand();
        command.CommandText = "SELECT kind FROM evidence WHERE id=$id AND run_id=$owner";
        command.Parameters.AddWithValue("$id", "native-" + id);
        command.Parameters.AddWithValue("$owner", id);
        using var rows = command.ExecuteReader();
        var kinds = new HashSet<string>(StringComparer.Ordinal);
        while (rows.Read()) kinds.Add(rows.GetString(0));
        return kinds;
    }

    public void ConfirmNativeFile(string id, string kind, string hash, long length, string path)
    {
        using var transaction = db.BeginTransaction();
        AddEvidence("native-" + id, kind, id, hash, length, path, transaction);
        Log("nativeFileReceived", new { id, kind, length, sha256 = hash }, transaction);
        transaction.Commit();
    }
}
