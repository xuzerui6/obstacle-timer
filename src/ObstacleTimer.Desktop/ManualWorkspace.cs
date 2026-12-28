using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public sealed partial class TimingHub
{
    private object ManualRunView(RaceRun r) => ManualRunView(r, null, null);

    private object ManualRunView(RaceRun r, Heat? heat, NativeRecording? recording)
    {
        var (latest, adopted) = ManualReviewProgress(r);
        var photocell=heat!=null&&recording?.SessionId==heat.SessionId?Engine.ReviewPhotocellNavigation(heat,r):
            new RaceEngine.PhotocellNavigation(null,"录像未关联同组起跑，请先核对组次。");
        return new { runId = r.Id, bib = r.Athlete.Bib, name = r.Athlete.Name, state = r.State,
            revision = r.Revision, source = r.OfficialSource, elapsedUs = r.ElapsedUs,
            display = r.ElapsedUs is long us ? heat?.Mixed != null ? ScoreDisplay.Seconds(us) : r.Profile?.Display(us) : null,
            backupElapsedUs = r.BackupElapsedUs, rank = RaceEngine.RankOf(r, Engine.Runs.Where(x => x.HeatId == r.HeatId)),
            quality = r.Quality, adopted, latestReview = latest,
            photocellDeviceUs=photocell.DeviceUs,manualStopDeviceUs=photocell.ManualStopDeviceUs,photocellBlockReason=photocell.BlockReason };
    }

    private (string? Latest, ManualVideoProof? Adopted) ManualReviewProgress(RaceRun run) =>
        (store.LatestNativeReviewId(run.Id), run.Revisions.LastOrDefault()?.ManualVideo);

    public NativeManualReview? LatestNativeReview(string runId){lock(gate)return store.NativeReviewsForRun<NativeManualReview>(runId).LastOrDefault();}
    public int NativeReviewCount(string runId){lock(gate)return store.NativeReviewsForRun<NativeManualReview>(runId).Count;}

    private ManualVideoProof VerifyManualProof(NativeManualReview review,NativeRecording recording)
    {
        var heat=Engine.GetHeat(recording.HeatId??throw new DomainException("原片未关联组次"));
        if(review.TimingMethod!="fixed-zero-pts-v1"||review.ZeroId==null||review.DeviceUs==null||review.ElapsedUs==null||heat.Start==null)
            throw new DomainException("本判读缺少有效固定基准或起跑；请重新设零判读，不能采用旧版估算");
        var zero=store.NativeRows<NativeVideoZero>("nativeVideoZero",recording.RecordingId,review.ZeroId).SingleOrDefault()??throw new DomainException("基准版本不存在");
        var clock=ReadNativeClock(recording.RecordingId);
        string receipt=store.EvidenceHash("native-"+recording.RecordingId,"video",recording.RecordingId);
        if(!verifiedOriginals.TryGetValue(recording.RecordingId,out var verified)||verified!=receipt+":"+OriginalSignature(recording.RecordingId))throw new DomainException("原片需要重新校验，请重试确认采用");
        if(zero.TimingEvidenceHash!=clock.EvidenceHash)throw new DomainException("原片时间依据已改变，请重新核验基准");
        if(!store.HasEvidence("native-"+recording.RecordingId,"video",recording.RecordingId)||
            !File.Exists(NativeFile(NativeFolder(recording.RecordingId),"video")))throw new DomainException("原片尚未校验完整接收");
        if(zero.Proof is not {} proof||proof.SessionId!=heat.SessionId||recording.SessionId!=heat.SessionId||zero.StartDeviceUs!=heat.Start.DeviceTimeUs)
            throw new DomainException("历史时钟与本组起跑会话不符");
        var start=proof.Start;var actual=heat.Start;
        if(start==null||start.Value.GetProperty("eventId").GetString()!=actual.EventId||start.Value.GetProperty("deviceTimeUs").GetInt64()!=actual.DeviceTimeUs||
            start.Value.GetProperty("hostUs").GetInt64()!=actual.HostUs||start.Value.GetProperty("connectionId").GetString()!=actual.ConnectionId||
            start.Value.GetProperty("deviceId").GetString()!=actual.DeviceId||start.Value.GetProperty("source").GetString()!=actual.Source)
            throw new DomainException("基准起跑依据与原始Timy3事件不符");
        var anchor=proof.Anchor;var original=store.FindDeviceClock(anchor.GetProperty("id").GetString()??"");
        if(original==null||original.SessionId!=heat.SessionId||original.DeviceId!=actual.DeviceId||original.ConnectionId!=actual.ConnectionId||original.Source!=actual.Source||
            original.HostUs!=anchor.GetProperty("hostUs").GetInt64()||original.DeviceTimeUs!=anchor.GetProperty("deviceTimeUs").GetInt64())
            throw new DomainException("USB锚点未能与电脑原始记录对应");
        long? epochEnd = ClockEpochEnd(recording, clock.Index.Alignment);
        var bounds = VerifyZeroBounds(recording, clock.Index.Alignment, proof, epochEnd);
        if (bounds == null || zero.SyncBounds != bounds || zero.GateVersion != bounds.Version || zero.ClockEpoch != bounds.ClockEpoch)
            throw new DomainException("固定基准的时钟分段或同步精度待核验，请重新选择开始画面");
        if (clock.Index.PrecisionClientAt(review.FramePtsUs) is not long finishClientUs ||
            epochEnd is long step && finishClientUs >= step)
            throw new DomainException("撞线画面跨越时钟分段，精度待核验");
        if (!bounds.SupportsDuration(review.FramePtsUs - zero.FramePtsUs) ||
            !bounds.SupportsDuration(finishClientUs - proof.FrameClientUs))
            throw new DomainException("撞线画面超出该基准的时钟速率误差预算，精度待核验");
        double automaticOffset=NativeClockMapping.OffsetAt(proof.Map,proof.FrameClientUs);
        long mapped=(long)Math.Floor(proof.FrameClientUs+automaticOffset+.5);
        if(clock.Index.PrecisionClientAt(zero.FramePtsUs)!=proof.FrameClientUs||mapped!=proof.MappedHostUs||proof.DelayCorrectionUs!=0||
            zero.DeviceUs!=original.DeviceTimeUs+mapped-original.HostUs||review.ZeroVersion!=zero.Version||review.ZeroPtsUs!=zero.FramePtsUs||review.ZeroDeviceUs!=zero.DeviceUs)
            throw new DomainException("固定基准与采集帧/原始USB时间不能对应");
        var calculated=clock.Index.FromZero(zero,review.FramePtsUs);
        if(calculated.DeviceUs!=review.DeviceUs||calculated.ElapsedUs!=review.ElapsedUs)throw new DomainException("判读与固定基准计算不一致");
        string image=Path.Combine(NativeFolder(recording.RecordingId),"desktop-reviews",review.RequestId+".jpg");
        if(!File.Exists(image)||Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(image))).ToLowerInvariant()!=review.ImageSha256)
            throw new DomainException("判读截图缺失或校验失败");
        var capture = ReadNativeFingerprint(recording.RecordingId);
        if (capture?.Complete != true)
            throw new DomainException("原片采集配置或曝光记录不完整，精度待核验");
        return new(recording.RecordingId,review.RequestId,zero.RequestId,zero.Version,zero.FramePtsUs,zero.DeviceUs!.Value,
            review.FramePtsUs,review.DeviceUs.Value,review.ElapsedUs.Value,actual.EventId,zero.TimingEvidenceHash,review.ImageSha256,SyncBounds:bounds,Capture:capture);
    }
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string,string> verifiedOriginals=[];
    private string OriginalSignature(string recording){string path=NativeFile(NativeFolder(recording),"video");var info=new FileInfo(path);return info.Exists?info.Length+":"+info.LastWriteTimeUtc.Ticks:"missing";}
    public async Task<ResultRevision> AdoptNativeReviewAsync(ManualResultCommand command,CancellationToken cancel=default){
        NativeManualReview review;string sha;long size;
        lock(gate){if(Engine.ReplayManualResult(command,"adopt") is {} old)return old;
            review=store.NativeRows<NativeManualReview>("nativeManualReview",id:command.ReviewId).SingleOrDefault()??throw new DomainException("判读不存在");
            sha=store.EvidenceHash("native-"+review.RecordingId,"video",review.RecordingId);size=store.EvidenceLength("native-"+review.RecordingId,"video",review.RecordingId);}
        string path=NativeFile(NativeFolder(review.RecordingId),"video"),signature=OriginalSignature(review.RecordingId),key=sha+":"+signature;
        if(sha.Length!=64||size<1||!File.Exists(path)||new FileInfo(path).Length!=size)throw new DomainException("原片尚未校验完整接收");
        if(!verifiedOriginals.TryGetValue(review.RecordingId,out var existing)||existing!=key){
            await using var file=File.OpenRead(path);string actual=Convert.ToHexString(await SHA256.HashDataAsync(file,cancel)).ToLowerInvariant();
            if(actual!=sha||OriginalSignature(review.RecordingId)!=signature)throw new DomainException("原片校验失败，不能采用成绩；原文件保留");
            verifiedOriginals[review.RecordingId]=key;
        }
        return AdoptNativeReview(command);
    }
    public ResultRevision AdoptNativeReview(ManualResultCommand command)=>Mutate("manualVideoAdopted",()=>{
        if(Engine.ReplayManualResult(command,"adopt") is {} old)return old;
        var review=store.NativeRows<NativeManualReview>("nativeManualReview",id:command.ReviewId).SingleOrDefault()??throw new DomainException("判读不存在");
        var recording=ReadNative(review.RecordingId);
        if(recording.HeatId!=command.HeatId||review.RunId!=command.RunId)throw new DomainException("判读不属于当前组次或选手");
        try{return Engine.AdoptManualResult(command,VerifyManualProof(review,recording));}
        catch(Exception ex)when(ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException){throw new DomainException("判读的时间依据不完整，原文件保留");}
    });
    public ResultRevision RevokeNativeReview(ManualResultCommand command)=>Mutate("manualVideoRevoked",()=>Engine.RevokeManualResult(command));

    private void MapManualWorkspace(WebApplication app)
    {
        MapReviewClosingCheck(app);
        app.MapGet("/api/native-view/heats",(HttpContext c)=>{
            if(!NativeViewer(c))return Results.StatusCode(403);
            lock(gate)return Results.Json(Engine.Heats.Where(h=>!h.Deleted && h.Phase != HeatPhase.Qualification).Select(h=>new{h.Id,h.Name,h.State,h.Version,h.Phase,h.SessionId,h.OrderOnly,hasStart=h.Start!=null}).ToArray(),Wire.Json);
        });
        app.MapGet("/api/native-view/heats/{id}/manual-review",(string id,HttpContext c)=>{
            if(!NativeViewer(c))return Results.StatusCode(403);
            lock(gate){var heat=Engine.GetHeat(id);return Results.Json(new{heatId=id,heatVersion=heat.Version,heat.Name,heat.State,heat.Profile,
                results=Engine.Members(heat).Select(ManualRunView).ToArray(),
                recordings=store.NativeRecordings(heat:id,limit:10000)},Wire.Json);}
        });
        foreach(string action in new[]{"adopt","revoke","restore","backup"}){
            string operation=action;
            app.MapPost("/api/native-view/heats/{id}/manual-results/"+action,async(string id,HttpContext c)=>{
                if(!NativeViewer(c))return Results.StatusCode(403);
                if(c.Request.ContentLength is not (>0 and <=16384))return Results.StatusCode(413);
                var command=await JsonSerializer.DeserializeAsync<ManualResultCommand>(c.Request.Body,Wire.Json,c.RequestAborted)??throw new DomainException("缺少确认操作");
                if(command.HeatId!=id||!SafeId(command.RequestId))throw new DomainException("成绩操作标识无效");
                var revision=operation switch{
                    "adopt"=>await AdoptNativeReviewAsync(command,c.RequestAborted),"revoke"=>RevokeNativeReview(command),
                    "restore"=>Mutate("manualRunnerRestored",()=>Engine.RestoreManualRunner(command)),
                    _=>Mutate("manualBackupAdopted",()=>Engine.AdoptManualBackup(command))};
                return Results.Json(revision,Wire.Json);
            });
        }
        app.MapGet("/api/native/recordings/{id}/review-state",(string id,HttpContext c)=>{
            var item=ReadNative(id,Device(c));
            lock(gate){var heat=item.HeatId==null?null:Engine.GetHeat(item.HeatId);return Results.Json(new{nativeApiVersion=2,zero=store.NativeRows<NativeVideoZero>("nativeVideoZero",id).LastOrDefault(),
                heatId=item.HeatId,start=heat?.Start,sessionId=heat?.SessionId??item.SessionId,results=heat==null?[]:Engine.Members(heat).Select(ManualRunView).ToArray()},Wire.Json);}
        });
    }
}
