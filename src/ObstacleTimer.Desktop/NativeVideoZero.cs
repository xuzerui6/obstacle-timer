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
            if(!NativeViewer(c))return Results.StatusCode(403);ReadNative(id);
            if(c.Request.ContentLength is not (>0 and <=4096))return Results.StatusCode(413);
            var request=await JsonSerializer.DeserializeAsync<NativeZeroSubmission>(c.Request.Body,Wire.Json,c.RequestAborted)??throw new DomainException("缺少片段基准");
            if(!SafeId(request.RequestId)||request.ExpectedVersion<0)throw new DomainException("片段基准请求无效");
            string hash=Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request,Wire.Json))).ToLowerInvariant();
            lock(gate){
                var history=store.NativeRows<NativeVideoZero>("nativeVideoZero");var replay=history.FirstOrDefault(z=>z.RequestId==request.RequestId);
                if(replay!=null){if(replay.RecordingId!=id||replay.RequestHash!=hash)throw new DomainException("片段基准请求内容冲突，旧基准保留");return Results.Json(replay,Wire.Json);}
                int version=history.Where(z=>z.RecordingId==id).Select(z=>z.Version).DefaultIfEmpty(0).Max();
                if(request.ExpectedVersion!=version)throw new DomainException("片段基准已改变，请重新打开原片核对；旧判读保留原基准");
                if(!store.HasEvidence("native-"+id,"video",id)||!store.HasEvidence("native-"+id,"frames",id))throw new DomainException("请等待原片和帧索引完整接收");
                var clock=ReadNativeClock(id);
                NativeFrameTime time;try{time=CalculateNativeFrame(clock.Index.Frames,AlignmentWithStart(clock.Index.Alignment,ReadNative(id).HeatId is {} heatId?Engine.GetHeat(heatId).Start:null),request.FramePtsUs);}
                catch(Exception ex)when(ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException){throw new DomainException("原片时间索引无效，原文件保留");}
                long? start=time.Proof?.Start is JsonElement s&&s.TryGetProperty("deviceTimeUs",out var startValue)&&startValue.TryGetInt64(out long value)&&value is >=0 and <86400000000?value:null;
                string evidenceHash=clock.EvidenceHash;
                var zero=new NativeVideoZero(request.RequestId,id,request.FramePtsUs,version+1,time.DeviceUs,start,time.Reason,time.Proof,evidenceHash,hash,DateTimeOffset.UtcNow.ToString("O"));
                store.Log("nativeVideoZero",zero,eventId:"native-zero-"+request.RequestId);
                return Results.Json(zero,Wire.Json);
            }
        });
    }
}
