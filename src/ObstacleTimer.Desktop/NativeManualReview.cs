using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public sealed partial class TimingHub
{
    public sealed record NativeReviewSubmission(string RequestId,string RunId,long FramePtsUs,int ExpectedVersion,string Note,string ImageBase64,string? ZeroId=null,int? ZeroVersion=null,int? DisplayRotation=null,double? FinishLine=null);
    public sealed record NativeManualReview(string RequestId,string RecordingId,string RunId,long FramePtsUs,int Version,string Note,string ImageSha256,string RequestHash,long? DeviceUs,long? ElapsedUs,string Reason,string CreatedUtc,string? ZeroId=null,int? ZeroVersion=null,long? ZeroPtsUs=null,long? ZeroDeviceUs=null,long? RelativeUs=null,string TimingMethod="archived-frame-map-v1",int? DisplayRotation=null,double? FinishLine=null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? PrecisionEligible=null);
    public sealed record NativeFrameTime(long? DeviceUs,long? ElapsedUs,string Reason,NativeClockProof? Proof=null);
    public static NativeFrameTime CalculateNativeFrame(JsonElement f,JsonElement a,long framePts,Func<JsonElement,bool>? acceptMap=null)
    {
        const string unverified="录像时钟映射估算 · 未完成端到端精度验收";
        NativeFrameTime Missing(string why)=>new(null,null,why);
        long N(JsonElement e,string key)=>e.TryGetProperty(key,out var v)&&v.TryGetInt64(out var n)?n:0;
        double D(JsonElement e,string key)=>e.TryGetProperty(key,out var v)&&v.TryGetDouble(out var n)?n:double.NaN;
        string S(JsonElement e,string key)=>e.TryGetProperty(key,out var v)&&v.ValueKind==JsonValueKind.String?v.GetString()??"":"";
        var pts=f.GetProperty("framePtsUs").EnumerateArray().Select(x=>x.GetInt64()).ToArray();
        for(int i=0;i<pts.Length;i++)if(pts[i]<0||i>0&&pts[i]<=pts[i-1])throw new DomainException("原片帧索引重复或回拨");
        int index=Array.IndexOf(pts,framePts);if(index<0)throw new DomainException("所选帧不在原片索引中");
        if(!f.TryGetProperty("cameraMappingVerified",out var valid)||valid.ValueKind!=JsonValueKind.True||!f.TryGetProperty("frameClientUs",out var times)||times.GetArrayLength()!=pts.Length)return Missing("原片帧时钟待核验");
        long client=times[index].GetInt64();
        if(client<=0||a.TryGetProperty("invalidFromClientUs",out var invalid)&&invalid.ValueKind==JsonValueKind.Number&&client>=invalid.GetInt64())return Missing(S(a,"invalidReason").Length>0?S(a,"invalidReason"):"录像时钟会话已中断");
        string session=S(a,"sessionId"),epoch=S(a,"clockEpoch");
        if(!a.TryGetProperty("maps",out var mapArray))return Missing("所选帧附近缺少有效同步记录");
        var maps=mapArray.EnumerateArray().Where(m=>S(m,"sessionId")==session&&(epoch.Length==0||S(m,"clockEpoch")==epoch&&(N(a,"invalidFromClientUs")==0||N(m,"sampledClientUs")<N(a,"invalidFromClientUs")))&&m.TryGetProperty("samples",out var samples)&&samples.ValueKind==JsonValueKind.Array&&samples.GetArrayLength()>=5&&
            Math.Abs((double)client-N(m,"sampledClientUs"))<=5_000_000&&double.IsFinite(D(m,"offsetUs"))&&D(m,"rttUs") is >=0 and <=100000&&D(m,"jitterUs") is >=0 and <=20000).OrderBy(m=>Math.Abs((double)client-N(m,"sampledClientUs"))).ToArray();
        if(acceptMap!=null)maps=maps.Where(acceptMap).Take(1).ToArray();
        if(maps.Length==0)return Missing("所选帧附近缺少有效同步记录");
        double mapped=client+NativeClockMapping.OffsetAt(maps[0],client);if(!double.IsFinite(mapped)||mapped<0||mapped>9e15)return Missing("同步记录与自动对时计算不符，需要重新核验");long host=(long)Math.Floor(mapped+.5);
        bool hasStart=a.TryGetProperty("start",out var start)&&start.ValueKind==JsonValueKind.Object;bool v2=N(a,"version")>=2;
        if(!a.TryGetProperty("anchors",out var anchors))return Missing("缺少USB时间锚点");
        var choices=anchors.EnumerateArray().Where(c=>S(c,"sessionId")==session&&N(c,"hostUs")>0&&N(c,"deviceTimeUs") is >=0 and <86400000000&&Math.Abs((double)host-N(c,"hostUs"))<=(v2?10000000:3000000)&&
            (!hasStart||S(c,"connectionId")==S(start,"connectionId")&&S(c,"deviceId")==S(start,"deviceId")&&S(c,"source")==S(start,"source")))
            .OrderBy(c=>v2?N(c,"hostUs")-N(c,"deviceTimeUs"):Math.Abs((double)host-N(c,"hostUs"))).ToArray();
        if(choices.Length==0)return Missing("所选帧附近缺少同连接USB时间锚点");
        var anchor=choices[0];long device=N(anchor,"deviceTimeUs")+host-N(anchor,"hostUs")-N(a,"delayCorrectionUs");
        if(device is <0 or >=86400000000||hasStart&&N(anchor,"hostUs")>=N(start,"hostUs")&&N(anchor,"deviceTimeUs")<N(start,"deviceTimeUs"))return Missing("设备回拨或跨午夜，需人工核验");
        var proof=new NativeClockProof(session,client,host,maps[0].Clone(),anchor.Clone(),hasStart?start.Clone():null,N(a,"delayCorrectionUs"),S(a,"clockImplementation"));
        return new(device,hasStart&&device>=N(start,"deviceTimeUs")?device-N(start,"deviceTimeUs"):null,unverified,proof);
    }
    private void MapNativeManualReview(WebApplication app)
    {
        MapScheduledOrder(app);
        MapNativeVideoZero(app);
        MapManualWorkspace(app);
        app.MapGet("/api/native-view/recordings/{id}/reviews",(string id,HttpContext c)=>{
            if(!NativeViewer(c))return Results.StatusCode(403);
            lock(gate){var item=ReadNative(id);var heat=Engine.Heats.FirstOrDefault(h=>h.Id==item.HeatId);
                if(heat?.Deleted==true)return Results.Json(new{error="本组已删除；原片保留，请先在管理组次中恢复"},Wire.Json,statusCode:410);
                return Results.Json(new{recordingId=id,members=heat==null?[]:Engine.Members(heat).Select(r=>new{runId=r.Id,bib=r.Athlete.Bib,name=r.Athlete.Name,status=r.State.ToString()}).ToArray(),
                    reviews=store.NativeRows<NativeManualReview>("nativeManualReview",id).ToArray(),heatId=heat?.Id,heatVersion=heat?.Version,reviewList=ReviewListFor(heat),
                    advancing=heat!=null && Engine.Divisions.Any(d=>d.Next is {Size:>4} m && m.HeatId==heat.Id),
                    scheduled=heat!=null && Engine.Divisions.Any(d=>d.Next?.HeatId==heat.Id),heatName=heat?.ReplacedByHeatId==null ? heat?.Name : heat.Name+"（重跑前 · 只读）",phase=heat?.Phase,orderOnly=heat?.OrderOnly==true,
                    startEventId=heat?.Start?.EventId,zeroId=store.NativeRows<NativeVideoZero>("nativeVideoZero",id).LastOrDefault()?.RequestId,
                    results=heat==null?[]:Engine.Members(heat).Select(r=>ManualRunView(r,heat,item)).ToArray()},Wire.Json);}
        });
        app.MapPost("/api/native-view/recordings/{id}/reviews",async(string id,HttpContext c)=>{
            if(!NativeViewer(c))return Results.StatusCode(403);var item=ReadNative(id);
            if(c.Request.ContentLength is not (>0 and <=4*1024*1024))return Results.StatusCode(413);
            var request=await JsonSerializer.DeserializeAsync<NativeReviewSubmission>(c.Request.Body,Wire.Json,c.RequestAborted)??throw new DomainException("缺少人工判读");
            if(!SafeId(request.RequestId)||request.Note==null||request.Note.Length>2000||request.ImageBase64==null)throw new DomainException("判读请求无效");
            byte[] image;try{image=Convert.FromBase64String(request.ImageBase64);}catch(FormatException){throw new DomainException("截图无效");}
            if(image.Length is <4 or >2*1024*1024||image[0]!=255||image[1]!=216||image[^2]!=255||image[^1]!=217)throw new DomainException("需完整JPEG截图");
            if((request.ZeroId==null)!=(request.ZeroVersion==null)||request.ZeroId!=null&&!SafeId(request.ZeroId))throw new DomainException("片段基准标识无效");
            if(request.DisplayRotation is not (null or 0 or 90 or 180 or 270))throw new DomainException("判读画面方向无效");
            if(request.FinishLine is double line&&(!double.IsFinite(line)||line<0||line>1))throw new DomainException("终点参考线位置无效");
            // Preserve hashes of all previously queued request shapes.
            byte[] hashBytes=request.FinishLine!=null?JsonSerializer.SerializeToUtf8Bytes(request,Wire.Json):request.DisplayRotation!=null?JsonSerializer.SerializeToUtf8Bytes(new{request.RequestId,request.RunId,request.FramePtsUs,request.ExpectedVersion,request.Note,request.ImageBase64,request.ZeroId,request.ZeroVersion,request.DisplayRotation},Wire.Json):request.ZeroId==null?JsonSerializer.SerializeToUtf8Bytes(new{request.RequestId,request.RunId,request.FramePtsUs,request.ExpectedVersion,request.Note,request.ImageBase64},Wire.Json):JsonSerializer.SerializeToUtf8Bytes(new{request.RequestId,request.RunId,request.FramePtsUs,request.ExpectedVersion,request.Note,request.ImageBase64,request.ZeroId,request.ZeroVersion},Wire.Json);
            string requestHash=Convert.ToHexString(SHA256.HashData(hashBytes)).ToLowerInvariant();
            string imageHash = Convert.ToHexString(SHA256.HashData(image)).ToLowerInvariant();
            string folder = Path.Combine(NativeFolder(id), "desktop-reviews");
            string path = Path.Combine(folder, request.RequestId + ".jpg");
            var writer = uploadLocks.GetOrAdd("native-manual-review-" + id, _ => new SemaphoreSlim(1));
            await writer.WaitAsync(c.RequestAborted);
            NativeManualReview row;
            try
            {
                NativeManualReview? replay;
                int version;
                bool orderOnly = false;
                NativeVideoZero? zero;
                lock (gate)
                {
                    replay = store.NativeRows<NativeManualReview>("nativeManualReview", id: request.RequestId).SingleOrDefault();
                    if (replay != null && (replay.RecordingId != id || replay.RequestHash != requestHash))
                        throw new DomainException("判读请求内容冲突，旧记录保留");
                    version = 0;
                    zero = null;
                    if (replay == null)
                    {
                        var heat = Engine.Heats.FirstOrDefault(h => h.Id == item.HeatId)
                            ?? throw new DomainException("原片未关联组次，请先核对组次");
                        if (Engine.Divisions.Any(d=>d.Matches.Any(m=>m.HeatId==heat.Id)))
                            throw new DomainException("编排赛请按过线顺序点选并确认名次");
                        orderOnly = heat.OrderOnly;
                        if (orderOnly && request.ZeroId != null) throw new DomainException("PK 赛只记录名次，无需计时基准");
                        if (heat.ReplacedByHeatId!=null) throw new DomainException("原组已重跑，只能回看");
                        if (heat.Deleted) throw new DomainException("本组已删除，请先恢复后保存新判读");
                        if (!Engine.Members(heat).Any(r => r.Id == request.RunId))
                            throw new DomainException("选手不属于该录像组次");
                        version = store.NativeRows<NativeManualReview>("nativeManualReview", id).Where(r => r.RunId == request.RunId)
                            .Select(r => r.Version).DefaultIfEmpty(0).Max();
                        if (request.ExpectedVersion != version)
                            throw new DomainException("判读版本已改变，请刷新后核对；本次选帧仍保留");
                        if (!store.HasEvidence("native-" + id, "video", id) || !store.HasEvidence("native-" + id, "frames", id))
                            throw new DomainException("请等待原片和帧索引完整接收");
                        if (request.ZeroId != null)
                            zero = store.NativeRows<NativeVideoZero>("nativeVideoZero", id, request.ZeroId)
                                .FirstOrDefault(z => z.Version == request.ZeroVersion)
                                ?? throw new DomainException("找不到该原片的指定基准版本，请核对后重试");
                    }
                }

                if (replay != null)
                {
                    byte[] existing = File.Exists(path) ? await File.ReadAllBytesAsync(path, c.RequestAborted) : [];
                    if (!image.SequenceEqual(existing))
                        throw new DomainException("判读已保存，但审计截图缺失或损坏；原证据保留，请复核");
                    return Results.Json(replay, Wire.Json);
                }

                NativeFrameTime time;
                bool precisionEligible;
                try
                {
                    var clock = ReadNativeClock(id);
                    if (orderOnly && !clock.Index.Pts.Contains(request.FramePtsUs))
                        throw new DomainException("所选帧不在原片索引中");
                    time = orderOnly ? new NativeFrameTime(null, null, "PK 录像判名次") : zero == null ? CalculateNativeFrame(clock.Index.Frames, clock.Index.Alignment, request.FramePtsUs)
                        : clock.Index.FromZero(zero, request.FramePtsUs);
                    precisionEligible = zero?.SyncBounds is { } bounds && zero.Proof is { } proof && time.DeviceUs != null &&
                        clock.Index.PrecisionClientAt(request.FramePtsUs) is long finishClient &&
                        bounds.SupportsDuration(request.FramePtsUs - zero.FramePtsUs) &&
                        bounds.SupportsDuration(finishClient - proof.FrameClientUs) &&
                        (ClockEpochEnd(item, clock.Index.Alignment) is not long epochEnd || finishClient < epochEnd);
                    if (zero != null && time.DeviceUs != null && !precisionEligible)
                        time = time with { Reason = "精度待核验：时钟分段或速率误差预算不满足 · " + time.Reason };
                }
                catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
                {
                    throw new DomainException("原片时间索引无效，原文件保留");
                }
                row = new NativeManualReview(request.RequestId, id, request.RunId, request.FramePtsUs, version + 1,
                    request.Note, imageHash, requestHash, time.DeviceUs, time.ElapsedUs, time.Reason, DateTimeOffset.UtcNow.ToString("O"),
                    zero?.RequestId, zero?.Version, zero?.FramePtsUs, zero?.DeviceUs, zero == null ? null : request.FramePtsUs - zero.FramePtsUs,
                    orderOnly ? "video-order" : zero == null ? "archived-frame-map-v1" : "fixed-zero-pts-v1", request.DisplayRotation, request.FinishLine, precisionEligible);
                await WriteReviewImageAsync(path, image, c.RequestAborted);
                lock (gate)
                {
                    if (Engine.GetHeat(item.HeatId!).ReplacedByHeatId!=null) throw new DomainException("原组已重跑，只能回看");
                    if (Engine.GetHeat(item.HeatId!).Deleted) throw new DomainException("本组已删除，请先恢复后保存新判读");
                    // A different original can race for the global request ID.
                    if (store.NativeRows<NativeManualReview>("nativeManualReview", id: request.RequestId).Count != 0)
                        throw new DomainException("判读请求内容冲突，旧记录保留");
                    if (orderOnly)
                    {
                        var heat = Engine.GetHeat(item.HeatId!);
                        CommitMutation("pkFinishOrder",
                            () => Engine.SaveFinishOrder(heat, request.RunId, id, request.FramePtsUs, request.RequestId, request.Note),
                            tx => store.Log("nativeManualReview", row, tx, "native-manual-" + request.RequestId));
                    }
                    else store.Log("nativeManualReview", row, eventId: "native-manual-" + request.RequestId);
                }

            }
            finally { writer.Release(); }
            Notify();
            return Results.Json(row, Wire.Json);
        });
    }

    private static async Task WriteReviewImageAsync(string path, byte[] image, CancellationToken cancel)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path))
        {
            byte[] old = await File.ReadAllBytesAsync(path, cancel);
            if (old.SequenceEqual(image)) return; // Rename completed before the database commit.
            if (old is [255, 216, .., 255, 217]) throw new DomainException("已有不同截图，拒绝覆盖");
            // Only an unreferenced, incomplete screenshot can be replaced.
            File.Move(path, path + ".incomplete-" + Wire.Id());
        }

        string temporary = path + ".writing-" + Wire.Id();
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                await output.WriteAsync(image, cancel);
                await output.FlushAsync(cancel);
                output.Flush(flushToDisk: true);
            }
            cancel.ThrowIfCancellationRequested();
            File.Move(temporary, path);
        }
        finally { File.Delete(temporary); }
    }
}
