using System.Text.Json;
using Microsoft.AspNetCore.Http;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public sealed partial class TimingHub
{
    // Replay metadata never populates native_recordings.heat_id or the result pipeline.
    private readonly Dictionary<string,(string Key, long First, long Last)> replayWindows = new();

    private (long First, long Last) ReplayWindow(NativeRecording recording)
    {
        var id = recording.RecordingId;
        string key;
        lock (gate)
        {
            var frames = store.EvidenceHash("native-" + id, "frames", id);
            var alignment = store.EvidenceHash("native-" + id, "alignment", id);
            if (frames.Length == 0 || alignment.Length == 0) return default;
            key = frames + alignment;
            if (replayWindows.TryGetValue(id, out var found) && found.Key == key)
                return (found.First, found.Last);
        }
        try
        {
            var index = ReadNativeClock(id).Index;
            var window = MapReplayWindow(index, recording.SessionId);
            lock (gate) replayWindows[id] = (key, window.First, window.Last);
            return window;
        }
        catch (Exception e) when (e is IOException or JsonException or DomainException or
            InvalidOperationException or KeyNotFoundException or FormatException or OverflowException or UnauthorizedAccessException)
        {
            return default;
        }
    }

    public static (long First, long Last) MapReplayWindow(NativeFrameIndex index, string session)
    {
        var a = index.Alignment;
        if (index.Pts.Length == 0 || a.ValueKind != JsonValueKind.Object ||
            a.GetProperty("sessionId").GetString() != session ||
            !index.Frames.TryGetProperty("cameraMappingVerified", out var valid) || valid.ValueKind != JsonValueKind.True ||
            index.PrecisionClientAt(index.Pts[0]) is not long first ||
            index.PrecisionClientAt(index.Pts[^1]) is not long last ||
            a.TryGetProperty("invalidFromClientUs", out var invalid) && invalid.ValueKind == JsonValueKind.Number && last >= invalid.GetInt64())
            return default;

        long Map(long client)
        {
            var map = a.GetProperty("maps").EnumerateArray()
                .Where(m => m.GetProperty("sessionId").GetString() == session &&
                    (!a.TryGetProperty("clockEpoch",out var epoch) || epoch.ValueKind != JsonValueKind.String ||
                     m.TryGetProperty("clockEpoch",out var value) && value.GetString() == epoch.GetString()) &&
                    m.GetProperty("rttUs").GetDouble() is >= 0 and <= 100000 &&
                    m.GetProperty("jitterUs").GetDouble() is >= 0 and <= 20000 &&
                    m.GetProperty("samples").GetArrayLength() >= 5)
                .OrderBy(m => Math.Abs(m.GetProperty("sampledClientUs").GetDouble() - client)).FirstOrDefault();
            if (map.ValueKind != JsonValueKind.Object) return 0;
            if (Math.Abs(map.GetProperty("sampledClientUs").GetDouble() - client) > 5_000_000) return 0;
            double host = client + NativeClockMapping.OffsetAt(map, client);
            return host is > 0 and < 9e15 ? (long)Math.Round(host) : 0;
        }
        long start = Map(first), end = Map(last);
        return start > 0 && end > start ? (start, end) : default;
    }

    public static string? UniqueReplayHeat((long First, long Last) window, string session,
        IEnumerable<(string Session, string Id, long Host)> finishes)
    {
        if (window.First <= 0 || window.Last <= window.First) return null;
        var matches = finishes.Where(f => f.Session == session &&
            f.Host >= window.First && f.Host <= window.Last).Select(f => f.Id).Distinct().Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    public sealed record CheckRequest(string RequestId,string HeatId,string RunId,int HeatVersion,int Revision,
        string StartId,string EvidenceHash,long FramePtsUs,string? PreviousId);
    public sealed record QualificationCheck(string RecordingId,CheckRequest Request,long ElapsedUs,long? OriginalUs,DateTimeOffset Saved);

    private async Task<IResult> SaveQualificationCheck(string id, HttpContext c)
    {
        if (!NativeViewer(c)) return Results.StatusCode(403);
        if (c.Request.ContentLength is not (>0 and <=16384)) return Results.StatusCode(413);
        var request = await JsonSerializer.DeserializeAsync<CheckRequest>(c.Request.Body, Wire.Json, c.RequestAborted);
        if (request == null || string.IsNullOrEmpty(request.RequestId) || !SafeId(request.RequestId))
            throw new DomainException("复核请求无效");
        var item = ReadNative(id);
        var clock = ReadNativeClock(id);
        var index = clock.Index;
        var window = ReplayWindow(item);
        lock (gate)
        {
            var heat = Engine.GetHeat(request.HeatId);
            var run = Engine.Get(request.RunId);
            if (heat.Phase != HeatPhase.Qualification || heat.Deleted || heat.Start is not { } start ||
                heat.SessionId != item.SessionId || heat.Version != request.HeatVersion || run.Revision != request.Revision ||
                run.HeatId != heat.Id || run.Start?.EventId != start.EventId || start.EventId != request.StartId ||
                run.State is RunState.Dnf or RunState.Dns or RunState.Dsq or RunState.Cancelled)
                throw new DomainException("组次或选手状态已变化，请重新核对");
            var linked = store.ReplayLinks().GetValueOrDefault(id) ?? UniqueReplayHeat(window,item.SessionId,QualificationFinishes());
            if (linked != heat.Id || item.HeatId != null || store.NativeLink<NativeRecordingLink>(id) != null ||
                !store.HasEvidence("native-"+id,"video",id) || clock.EvidenceHash != request.EvidenceHash ||
                clock.FramesReceipt != store.EvidenceHash("native-"+id,"frames",id) ||
                clock.AlignmentReceipt != store.EvidenceHash("native-"+id,"alignment",id))
                throw new DomainException("录像关联或时间依据已变化，请重新打开录像");
            var latest = store.LatestCheck(id,run.Id);
            if (latest?.Request == request) return Results.Json(latest,Wire.Json);
            if (latest?.Request.RequestId != request.PreviousId) throw new DomainException("已有新复核记录，请刷新后核对");
            var frame = CalculateNativeFrame(index.Frames,AlignmentWithStart(index.Alignment,start),request.FramePtsUs);
            if (frame.ElapsedUs is not long elapsed || elapsed <= 0 || frame.Proof?.SessionId != item.SessionId ||
                frame.Proof.Start?.GetProperty("eventId").GetString() != start.EventId)
                throw new DomainException("无法按本组起跑核验所选帧，请检查录像时间依据");
            var check = new QualificationCheck(id,request,elapsed,run.ElapsedUs,DateTimeOffset.UtcNow);
            store.AddCheck(check);
            return Results.Json(check,Wire.Json);
        }
    }

    private (string Session, string Id, long Host)[] QualificationFinishes() =>
        Engine.Heats.Where(h => !h.Deleted && h.Phase == HeatPhase.Qualification && h.Start != null)
            .SelectMany(h => h.Finishes.Where(f => !f.Ignored && f.RunId != null)
                .Select(f => (h.SessionId, h.Id, f.Impulse.HostUs))).ToArray();

    private object? ReplayNavigation(string? replay, string session, string recording)
    {
        if (replay == null) return null;
        var heat = Engine.GetHeat(replay);
        if (heat.SessionId != session || heat.Deleted || heat.Phase != HeatPhase.Qualification ||
            heat.RunIds.Count != 1 || heat.Start is not { } start) return null;
        var runner = Engine.Members(heat).Single();
        var target = Engine.QualificationReplayNavigation(heat, runner);
        var finish = heat.Finishes.Find(f => f.Id == runner.FinishEventId);
        return new {
            check = store.LatestCheck(recording,runner.Id),
            target.DeviceUs, target.BlockReason, sessionId = session, heatVersion = heat.Version,
            runId = runner.Id, runner.Athlete.Bib, runner.Athlete.Name, runner.Revision, runner.ElapsedUs,
            display = runner.ElapsedUs is long us ? runner.Profile?.Format(us) : null,
            manual = finish?.Impulse is { Channel:"C1M", Manual:true },
            start = new { start.EventId, start.DeviceId, start.ConnectionId, start.Source, start.DeviceTimeUs }
        };
    }

    private IResult ReplayLibrary(string? filter, int limit)
    {
        List<NativeRecording> clips;
        Dictionary<string,string> manual;
        Dictionary<string,string> names;
        (string Session, string Id, long Host)[] finishes;
        lock (gate)
        {
            clips = store.NativeRecordings(limit: filter == null ? limit : int.MaxValue);
            manual = store.ReplayLinks();
            names = Engine.Heats.Where(h => !h.Deleted).ToDictionary(h => h.Id,h => h.Name);
            finishes = QualificationFinishes();
        }
        var rows = new List<object>();
        var pending = new List<object>();
        foreach (var item in clips)
        {
            if (rows.Count >= limit) break;
            string id = item.RecordingId;
            string? replay = null;
            bool automatic = false;
            if (item.HeatId == null && !manual.TryGetValue(id, out replay) && finishes.Length > 0)
            {
                replay = UniqueReplayHeat(ReplayWindow(item), item.SessionId, finishes);
                automatic = replay != null;
            }
            if (replay != null && !names.ContainsKey(replay)) continue;
            var group = item.HeatId ?? replay;
            bool unmatched = filter != null && group == null;
            if (filter != null && group != filter && (!unmatched || pending.Count >= limit)) continue;
            lock (gate)
            {
                var upload = NativeUploadView(id, item.DeviceId, item.SessionId);
                bool video = upload.ConfirmedFiles.Contains("video");
                (unmatched ? pending : rows).Add(new {
                    item.RecordingId, item.CreatedUtc, item.SessionId, item.HeatId, replayHeatId = replay, automatic,
                    replayNavigation = ReplayNavigation(replay, item.SessionId,id),
                    name = group == null ? "未关联组次" : names[group], videoComplete = video,
                    timeEvidenceComplete = upload.ConfirmedFiles.Contains("frames") && upload.ConfirmedFiles.Contains("alignment"),
                    url = video ? $"/api/native-view/recordings/{id}/video" : null, upload
                });
            }
        }
        return Results.Json(rows.Concat(pending).ToArray(), Wire.Json);
    }
}
