using System.Security.Cryptography;
using System.Text.Json;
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
        string RequestHash,string CreatedUtc);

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
            string hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request, Wire.Json))).ToLowerInvariant();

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
                try
                {
                    var startImpulse = recording.HeatId is { } heatId ? Engine.GetHeat(heatId).Start : null;
                    time = CalculateNativeFrame(clock.Index.Frames, AlignmentWithStart(clock.Index.Alignment, startImpulse), request.FramePtsUs);
                }
                catch (Exception ex) when (ex is DomainException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
                {
                    return ZeroError(412, "evidence-precondition", ex is DomainException ? ex.Message : "原片时间索引无效，原文件保留");
                }

                long? start = time.Proof?.Start is JsonElement proofStart &&
                    proofStart.TryGetProperty("deviceTimeUs", out var startValue) &&
                    startValue.TryGetInt64(out long value) && value is >= 0 and < 86400000000 ? value : null;
                var proposed = new NativeVideoZero(request.RequestId, id, request.FramePtsUs, version + 1,
                    time.DeviceUs, start, time.Reason, time.Proof, clock.EvidenceHash, hash, DateTimeOffset.UtcNow.ToString("O"));

                if (request.ExpectedVersion != version)
                {
                    bool sameBasis = latest != null && latest.FramePtsUs == proposed.FramePtsUs &&
                        latest.TimingEvidenceHash == proposed.TimingEvidenceHash &&
                        latest.DeviceUs == proposed.DeviceUs && latest.StartDeviceUs == proposed.StartDeviceUs &&
                        JsonSerializer.Serialize(latest.Proof, Wire.Json) == JsonSerializer.Serialize(proposed.Proof, Wire.Json);
                    return Results.Json(new { error = "片段基准已改变", reason = "version-stale", current = latest, sameBasis }, Wire.Json, statusCode: 409);
                }

                store.Log("nativeVideoZero", proposed, eventId: "native-zero-" + request.RequestId);
                return Results.Json(proposed, Wire.Json);
            }
        });
    }

    private static IResult ZeroError(int status, string reason, string error) =>
        Results.Json(new { error, reason }, Wire.Json, statusCode: status);
}
