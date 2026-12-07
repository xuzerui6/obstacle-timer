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
    {
        var pts=frames.GetProperty("framePtsUs").EnumerateArray().Select(x=>x.GetInt64()).ToArray();
        for(int i=0;i<pts.Length;i++)if(pts[i]<0||i>0&&pts[i]<=pts[i-1])throw new DomainException("原片帧索引重复或回拨");
        int index=Array.IndexOf(pts,framePts),origin=Array.IndexOf(pts,zero.FramePtsUs);
        if(index<0||origin<0)throw new DomainException("所选帧或基准帧不在原片索引中");
        NativeFrameTime Missing(string why)=>new(null,null,why);
        if(framePts<zero.FramePtsUs)return Missing("所选帧在片段0秒之前，请重新选择片段基准");
        if(zero.DeviceUs==null)return Missing("片段基准电计时间待核验："+zero.Reason);
        if(!frames.TryGetProperty("cameraMappingVerified",out var valid)||valid.ValueKind!=JsonValueKind.True||
            !frames.TryGetProperty("frameClientUs",out var clients)||clients.GetArrayLength()!=pts.Length)return Missing("原片帧时钟待核验");
        long originClient=clients[origin].GetInt64(),client=clients[index].GetInt64();
        if(originClient<=0||client<originClient)return Missing("片段采集时钟回拨，需人工核验");
        for(int i=origin+1;i<=index;i++)if(clients[i].GetInt64()<=clients[i-1].GetInt64())return Missing("片段采集时钟回拨，需人工核验");
        if(alignment.TryGetProperty("invalidFromClientUs",out var invalid)&&invalid.ValueKind==JsonValueKind.Number&&client>=invalid.GetInt64())
            return Missing("片段跨越时钟中断，需人工核验");
        long delta=framePts-zero.FramePtsUs;
        if(delta>=86400000000)return Missing("片段跨午夜，需人工核验");
        long device=zero.DeviceUs.Value+delta;
        if(device is <0 or >=86400000000)return Missing("片段跨午夜，需人工核验");
        long? elapsed=zero.StartDeviceUs is long start&&device>=start?device-start:null;
        return new(device,elapsed,"固定基准T₀＋原片实际PTS差 · 软件对齐估算，未完成0.01秒精度验收");
    }

    private void MapNativeVideoZero(WebApplication app)
    {
        app.MapGet("/api/native-view/recordings/{id}/zeros",(string id,HttpContext c)=>{
            if(!NativeViewer(c))return Results.StatusCode(403);ReadNative(id);
            lock(gate)return Results.Json(store.ReadEvents<NativeVideoZero>("nativeVideoZero").Where(z=>z.RecordingId==id).ToArray(),Wire.Json);
        });
        app.MapPost("/api/native-view/recordings/{id}/zeros",async(string id,HttpContext c)=>{
            if(!NativeViewer(c))return Results.StatusCode(403);ReadNative(id);
            if(c.Request.ContentLength is not (>0 and <=4096))return Results.StatusCode(413);
            var request=await JsonSerializer.DeserializeAsync<NativeZeroSubmission>(c.Request.Body,Wire.Json,c.RequestAborted)??throw new DomainException("缺少片段基准");
            if(!SafeId(request.RequestId)||request.ExpectedVersion<0)throw new DomainException("片段基准请求无效");
            string hash=Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request,Wire.Json))).ToLowerInvariant();
            lock(gate){
                var history=store.ReadEvents<NativeVideoZero>("nativeVideoZero");var replay=history.FirstOrDefault(z=>z.RequestId==request.RequestId);
                if(replay!=null){if(replay.RecordingId!=id||replay.RequestHash!=hash)throw new DomainException("片段基准请求内容冲突，旧基准保留");return Results.Json(replay,Wire.Json);}
                int version=history.Where(z=>z.RecordingId==id).Select(z=>z.Version).DefaultIfEmpty(0).Max();
                if(request.ExpectedVersion!=version)throw new DomainException("片段基准已改变，请重新打开原片核对；旧判读保留原基准");
                if(!store.HasEvidence("native-"+id,"video",id)||!store.HasEvidence("native-"+id,"frames",id))throw new DomainException("请等待原片和帧索引完整接收");
                string frameJson=File.ReadAllText(NativeFile(NativeFolder(id),"frames"));
                string alignmentJson=store.HasEvidence("native-"+id,"alignment",id)?File.ReadAllText(NativeFile(NativeFolder(id),"alignment")):"{}";
                using var frames=JsonDocument.Parse(frameJson);using var alignment=JsonDocument.Parse(alignmentJson);
                NativeFrameTime time;try{time=CalculateNativeFrame(frames.RootElement,alignment.RootElement,request.FramePtsUs);}
                catch(Exception ex)when(ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException){throw new DomainException("原片时间索引无效，原文件保留");}
                long? start=time.Proof?.Start is JsonElement s&&s.TryGetProperty("deviceTimeUs",out var startValue)&&startValue.TryGetInt64(out long value)&&value is >=0 and <86400000000?value:null;
                string evidenceHash=Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(frameJson+"\n"+alignmentJson))).ToLowerInvariant();
                var zero=new NativeVideoZero(request.RequestId,id,request.FramePtsUs,version+1,time.DeviceUs,start,time.Reason,time.Proof,evidenceHash,hash,DateTimeOffset.UtcNow.ToString("O"));
                store.Log("nativeVideoZero",zero,eventId:"native-zero-"+request.RequestId);
                return Results.Json(zero,Wire.Json);
            }
        });
    }
}
