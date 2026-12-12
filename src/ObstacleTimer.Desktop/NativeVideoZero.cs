using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public sealed partial class TimingHub
{
    public sealed record NativeClockProof(string SessionId,long FrameClientUs,long MappedHostUs,
        JsonElement Map,JsonElement Anchor,JsonElement? Start,long DelayCorrectionUs,string ClockImplementation);
    public sealed record NativeZeroSubmission(string RequestId,long FramePtsUs,int ExpectedVersion);
    public sealed record NativeVideoZero(string RequestId,string RecordingId,long FramePtsUs,int Version,
        long? DeviceUs,long? StartDeviceUs,string Reason,NativeClockProof? Proof,string TimingEvidenceHash,
        string RequestHash,string CreatedUtc,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NativeSyncBounds? SyncBounds=null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? GateVersion=null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ClockEpoch=null);

    // Only the zero frame uses archived clock mapping. Later frames advance from
    // that frozen T0 using actual file PTS, without consulting later USB/maps.
    public static NativeFrameTime CalculateNativeFromZero(JsonElement frames,JsonElement alignment,NativeVideoZero zero,long framePts)
        =>new NativeFrameIndex(frames,alignment).FromZero(zero,framePts);

    private void MapNativeVideoZero(WebApplication app)
    {
        app.MapGet("/api/native-view/recordings/{id}/zeros",(string id,HttpContext c)=>{
            if(!NativeViewer(c))return Results.StatusCode(403);ReadNative(id);
            lock(gate)return Results.Json(store.NativeRows<NativeVideoZero>("nativeVideoZero",id).ToArray(),Wire.Json);
        });
        app.MapPost("/api/native-view/recordings/{id}/zeros",async(string id,HttpContext c)=>{
            if (!NativeViewer(c)) return Results.StatusCode(403);
            _ = ReadNative(id);
            if (c.Request.ContentLength is not (>0 and <=4096)) return Results.StatusCode(413);
            var request = await JsonSerializer.DeserializeAsync<NativeZeroSubmission>(c.Request.Body, Wire.Json, c.RequestAborted)
                ?? throw new DomainException("缺少片段基准");
            if (!SafeId(request.RequestId) || request.ExpectedVersion < 0) throw new DomainException("片段基准请求无效");
            bool automatic = c.Request.Query["automatic"] == "true";
            string hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request, Wire.Json))).ToLowerInvariant();
            if (automatic) hash = "automatic:" + hash;

            IResult? Replay()
            {
                var row = store.NativeRows<NativeVideoZero>("nativeVideoZero", id: request.RequestId).SingleOrDefault();
                if (row == null) return null;
                return row.RecordingId == id && row.RequestHash == hash
                    ? Results.Json(row, Wire.Json)
                    : ZeroError(409, "request-content-conflict", "片段基准请求内容冲突，旧基准保留");
            }

            lock (gate)
            {
                if (Replay() is { } replay) return replay;
                if (ReadNative(id).HeatId is {} heatId && Engine.GetHeat(heatId).Deleted) return ZeroError(410,"heat-deleted","本组已删除，请先恢复");
                if (!store.HasEvidence("native-" + id, "video", id) || !store.HasEvidence("native-" + id, "frames", id))
                    return ZeroError(412, "evidence-precondition", "请等待原片和帧索引完整接收");
            }

            CachedNativeClock clock;
            try { clock = ReadNativeClock(id); }
            catch (Exception ex) when (ex is DomainException or IOException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                return ZeroError(412, "evidence-precondition", "原片时间索引无效，原文件保留");
            }

            lock (gate)
            {
                if (Replay() is { } replay) return replay;
                if (clock.FramesReceipt != store.EvidenceHash("native-" + id, "frames", id) ||
                    clock.AlignmentReceipt != store.EvidenceHash("native-" + id, "alignment", id))
                    return ZeroError(412, "evidence-precondition", "原片时间记录已更新，请重试原请求");
                var recording = ReadNative(id);
                if (recording.HeatId is {} deletedId && Engine.GetHeat(deletedId).Deleted) return ZeroError(410,"heat-deleted","本组已删除，请先恢复");
                var latest = store.NativeRows<NativeVideoZero>("nativeVideoZero", id).MaxBy(row => row.Version);
                int version = latest?.Version ?? 0;
                NativeFrameTime time;
                NativeSyncBounds? syncBounds;
                string? candidateEpoch;
                try
                {
                    var startImpulse = recording.HeatId is { } heatId ? Engine.GetHeat(heatId).Start : null;
                    var alignment = AlignmentWithStart(clock.Index.Alignment, startImpulse);
                    candidateEpoch = alignment.TryGetProperty("clockEpoch", out var epoch) && epoch.ValueKind == JsonValueKind.String ? epoch.GetString() : null;
                    long? frame = clock.Index.PrecisionClientAt(request.FramePtsUs);
                    long? step = ClockEpochEnd(recording, alignment);
                    if (automatic)
                    {
                        if (version != request.ExpectedVersion)
                            return ZeroError(409, "version-stale", "时间基准已更新，请重新读取后核对");
                        if (startImpulse == null || frame == null || step != null && frame >= step)
                            return ZeroError(412, "evidence-precondition", "缺少起跑记录或本帧对时中断，请复核");
                        if (latest is { SyncBounds: {} bounds, Proof: {} prior } &&
                            latest.TimingEvidenceHash == clock.EvidenceHash &&
                            latest.StartDeviceUs == startImpulse.DeviceTimeUs &&
                            prior.Start is {} originalStart && originalStart.GetProperty("eventId").GetString() == startImpulse.EventId &&
                            latest.FramePtsUs <= request.FramePtsUs &&
                            bounds.SupportsDuration(request.FramePtsUs - latest.FramePtsUs) &&
                            bounds.SupportsDuration(frame.Value - prior.FrameClientUs) &&
                            VerifyZeroBounds(recording,alignment,prior,step) == bounds &&
                            clock.Index.FromZero(latest,request.FramePtsUs).ElapsedUs != null)
                            return Results.Json(latest, Wire.Json);
                    }
                    time = CalculateNativeFrame(clock.Index.Frames, alignment, request.FramePtsUs,
                        map => (step == null || frame < step && map.GetProperty("sampledClientUs").GetInt64() < step) &&
                               VerifiedNativeBounds(recording, alignment, map, frame) != null);
                    syncBounds = time.Proof is { } proof ? VerifyZeroBounds(recording, alignment, proof, step) : null;
                    if (startImpulse != null && (time.Proof?.Start is not { } archivedStart ||
                        !archivedStart.TryGetProperty("eventId", out var startId) || startId.GetString() != startImpulse.EventId))
                        syncBounds = null;
                    if (automatic && (syncBounds == null || time.ElapsedUs == null))
                        return ZeroError(412, "evidence-precondition", "当前画面没有可核验的对时记录，请复核或使用独立光电备份");
                    if (syncBounds == null)
                    {
                        // Preserve legacy numerical estimates for judging while recording
                        // that the new zero is ineligible for adoption.
                        time = CalculateNativeFrame(clock.Index.Frames, alignment, request.FramePtsUs,
                            step == null ? null : map => frame < step && map.GetProperty("sampledClientUs").GetInt64() < step);
                        time = time with { Reason = "精度待核验：未通过当前时钟分段/同步门限 · " + time.Reason };
                    }
                }
                catch (Exception ex) when (ex is DomainException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
                {
                    return ZeroError(412, "evidence-precondition", ex is DomainException ? ex.Message : "原片时间索引无效，原文件保留");
                }

                long? start = time.Proof?.Start is JsonElement proofStart &&
                    proofStart.TryGetProperty("deviceTimeUs", out var startValue) &&
                    startValue.TryGetInt64(out long value) && value is >= 0 and < 86400000000 ? value : null;
                var proposed = new NativeVideoZero(request.RequestId, id, request.FramePtsUs, version + 1,
                    time.DeviceUs, start, time.Reason, time.Proof, clock.EvidenceHash, hash, DateTimeOffset.UtcNow.ToString("O"), syncBounds, NativeClockPrecision.Version, candidateEpoch);

                if (request.ExpectedVersion != version)
                {
                    bool sameBasis = latest != null && latest.FramePtsUs == proposed.FramePtsUs &&
                        latest.TimingEvidenceHash == proposed.TimingEvidenceHash &&
                        latest.DeviceUs == proposed.DeviceUs && latest.StartDeviceUs == proposed.StartDeviceUs && latest.SyncBounds == proposed.SyncBounds &&
                        JsonSerializer.Serialize(latest.Proof, Wire.Json) == JsonSerializer.Serialize(proposed.Proof, Wire.Json);
                    return Results.Json(new { error = "片段基准已改变", reason = "version-stale", current = latest, sameBasis }, Wire.Json, statusCode: 409);
                }

                store.Log("nativeVideoZero", proposed, eventId: "native-zero-" + request.RequestId);
                return Results.Json(proposed, Wire.Json);
            }
        });
    }

    private string NativeSyncProof(string session, string device, string epoch, string id, long t1, long t2, long t3) =>
        Convert.ToHexString(HMACSHA256.HashData(syncProofKey,
            Encoding.UTF8.GetBytes($"native-epoch-v1|{session}|{device}|{epoch}|{id}|{t1}|{t2}|{t3}"))).ToLowerInvariant();

    private NativeSyncBounds? VerifiedNativeBounds(NativeRecording recording, JsonElement alignment, JsonElement map, long? frameUs)
    {
        static string? ReadString(JsonElement value, string name) =>
            value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
        string? epoch = ReadString(alignment, "clockEpoch");
        if (frameUs is not long frame || epoch == null || !SafeId(epoch) || ReadString(map, "clockEpoch") != epoch ||
            ReadString(alignment, "sessionId") != recording.SessionId || ReadString(map, "sessionId") != recording.SessionId ||
            alignment.TryGetProperty("invalidFromClientUs", out var end) && end.ValueKind == JsonValueKind.Number && frame >= end.GetInt64())
            return null;
        var fit = NativeClockMapping.Replay(map, frame);
        if (fit == null) return null;
        var samples = map.GetProperty("samples").Deserialize<SignedSyncSample[]>(Wire.Json) ?? [];
        if (!samples.All(s => AuthenticatedNativeSample(recording, epoch, s))) return null;

        return NativeClockPrecision.Check(fit, map.GetProperty("sampledClientUs").GetInt64(), frame, epoch);
    }

    private bool AuthenticatedNativeSample(NativeRecording recording, string epoch, SignedSyncSample s) =>
        s != null && s.T1 > 0 && s.T2 > 0 && s.T3 >= s.T2 && s.T4 >= s.T1 &&
        s.Proof == NativeSyncProof(recording.SessionId, recording.DeviceId, epoch, s.Id, s.T1, s.T2, s.T3);

    private long? ClockEpochEnd(NativeRecording recording, JsonElement alignment)
    {
        long? step = ArchivedStepBoundary(recording, alignment);
        if (alignment.TryGetProperty("clockEpoch", out var epoch) && epoch.ValueKind == JsonValueKind.String &&
            alignment.TryGetProperty("invalidFromClientUs", out var end) && end.ValueKind == JsonValueKind.Number)
            return Math.Min(step ?? long.MaxValue, end.GetInt64());
        return step;
    }

    private long? ArchivedStepBoundary(NativeRecording recording, JsonElement alignment)
    {
        // Search the signed observations across maps as well as within each fit.
        // Client T4 is the phone's local receive measurement.
        if (!alignment.TryGetProperty("clockEpoch", out var e) || e.ValueKind != JsonValueKind.String ||
            e.GetString() is not { } epoch || !alignment.TryGetProperty("maps", out var maps)) return null;
        return NativeClockPrecision.StepBoundary(maps.EnumerateArray()
            .Where(map => map.TryGetProperty("clockEpoch", out var value) && value.ValueKind == JsonValueKind.String && value.GetString() == epoch)
            .SelectMany(map => map.GetProperty("samples").Deserialize<SignedSyncSample[]>(Wire.Json) ?? [])
            .DistinctBy(s => s?.Id).Where(s => AuthenticatedNativeSample(recording, epoch, s)));
    }

    private NativeSyncBounds? VerifyZeroBounds(NativeRecording recording, JsonElement alignment, NativeClockProof proof, long? epochEnd)
    {
        if (proof.DelayCorrectionUs != 0 || proof.SessionId != recording.SessionId ||
            epochEnd is long step &&
            (proof.FrameClientUs >= step || proof.Map.GetProperty("sampledClientUs").GetInt64() >= step)) return null;
        var anchor = proof.Anchor;
        var original = store.FindDeviceClock(anchor.GetProperty("id").GetString() ?? "");
        if (original == null || original.SessionId != proof.SessionId || original.HostUs != anchor.GetProperty("hostUs").GetInt64() ||
            original.DeviceTimeUs != anchor.GetProperty("deviceTimeUs").GetInt64() || original.DeviceId != anchor.GetProperty("deviceId").GetString() ||
            original.ConnectionId != anchor.GetProperty("connectionId").GetString() || original.Source != anchor.GetProperty("source").GetString()) return null;
        return VerifiedNativeBounds(recording, alignment, proof.Map, proof.FrameClientUs);
    }

    private static IResult ZeroError(int status, string reason, string error) =>
        Results.Json(new { error, reason }, Wire.Json, statusCode: status);
}
