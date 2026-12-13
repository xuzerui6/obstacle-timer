using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ObstacleTimer.Core;

public sealed record ManualVideoProof(string RecordingId,string ReviewId,string ZeroId,int ZeroVersion,
    long ZeroPtsUs,long ZeroDeviceUs,long FramePtsUs,long FinishDeviceUs,long ElapsedUs,string StartEventId,
    string TimingEvidenceHash,string ImageSha256,string Quality="人工视频／精度未验收",
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NativeSyncBounds? SyncBounds=null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NativeCaptureEvidence? Capture=null);
public sealed record NativeCaptureFingerprint(string? PhoneModelId, string? IosVersion, string? AppBuild,
    string? FormatId, string? EncoderMode, string? PcAppVersion, string? AlgorithmVersion,
    string? CameraMode, int? Orientation, double? CropScale, string? Stabilization, string? FocusMode,
    double? LensPosition, string? ExposureMode, long? MinimumExposureUs, long? MaximumExposureUs)
{
    public bool Complete =>
        new[] { PhoneModelId, IosVersion, AppBuild, FormatId, EncoderMode, PcAppVersion, AlgorithmVersion,
            CameraMode, Stabilization, FocusMode, ExposureMode }.All(value => !string.IsNullOrWhiteSpace(value)) &&
        Orientation is > 0 and <= 4 && CropScale is >= 1 && double.IsFinite(CropScale.Value) &&
        LensPosition is >= 0 and <= 1 && MinimumExposureUs is > 0 && MaximumExposureUs >= MinimumExposureUs;
}

public sealed record NativeCaptureEvidence(string Sha256, NativeCaptureFingerprint? Fingerprint)
{
    public bool Complete => Fingerprint?.Complete == true;
}

public sealed record ManualResultCommand(string RequestId,string HeatId,string RunId,int ExpectedHeatVersion,
    int ExpectedRevision,string ReviewId,string Note);

public sealed partial class RaceEngine
{
    public static string ManualOperationHash(ManualResultCommand command,string action) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new{action,command},Wire.Json))).ToLowerInvariant();

    public ResultRevision? ReplayManualResult(ManualResultCommand command,string action)
    {
        if(string.IsNullOrWhiteSpace(command.RequestId)||command.RequestId.Length>100||command.Note==null||command.Note.Length>2000)
            throw new DomainException("人工成绩操作无效");
        var old=Runs.SelectMany(r=>r.Revisions.Select(v=>(run:r,revision:v))).FirstOrDefault(x=>x.revision.RequestId==command.RequestId);
        if(old.revision==null)return null;
        if(old.run.Id!=command.RunId||old.run.HeatId!=command.HeatId||old.revision.OperationHash!=ManualOperationHash(command,action))
            throw new DomainException("成绩请求内容冲突，原成绩保留");
        return old.revision;
    }
    public ResultRevision AdoptManualResult(ManualResultCommand command,ManualVideoProof proof)
    {
        if(ReplayManualResult(command,"adopt") is {} replay)return replay;
        var h=EditableHeat(command.HeatId,command.ExpectedHeatVersion);var r=Get(command.RunId);
        if(r.HeatId!=h.Id||h.FinishAuthority!="camera-primary"||r.Revision!=command.ExpectedRevision)
            throw new DomainException("成绩或组次版本已改变，请核对后重试");
        if(r.State is RunState.Dns or RunState.Dnf or RunState.Dsq or RunState.Cancelled)
            throw new DomainException("请先明确恢复选手状态，再采用人工视频成绩");
        if(h.Start==null||r.Start?.EventId!=h.Start.EventId||proof.StartEventId!=h.Start.EventId||
            proof.ReviewId!=command.ReviewId||proof.ElapsedUs<0||proof.FinishDeviceUs-h.Start.DeviceTimeUs!=proof.ElapsedUs||
            proof.FramePtsUs<proof.ZeroPtsUs||proof.ZeroDeviceUs+proof.FramePtsUs-proof.ZeroPtsUs!=proof.FinishDeviceUs||
            proof.ImageSha256.Length!=64||proof.TimingEvidenceHash.Length!=64)
            throw new DomainException("人工视频成绩的起跑、基准或证据不完整");
        if (proof.SyncBounds?.SupportsDuration(proof.FramePtsUs - proof.ZeroPtsUs) != true)
            throw new DomainException("判读缺少有效的时钟误差预算，精度待核验");
        if(r.OfficialSource=="manual-video"&&r.State==RunState.Confirmed&&r.Revisions.LastOrDefault() is {} adopted&&adopted.ManualVideo==proof&&
            (string.IsNullOrWhiteSpace(command.Note)||command.Note==adopted.Note))return adopted;
        var revision=new ResultRevision(r.Revision+1,command.RequestId,"confirmed",proof.ElapsedUs,proof.FramePtsUs,null,proof.ReviewId,
            string.IsNullOrWhiteSpace(command.Note)?"裁判确认人工视频成绩／精度未验收":command.Note,DateTimeOffset.UtcNow,"video/mp4","manual-video",proof,ManualOperationHash(command,"adopt"));
        r.Revisions.Add(revision);r.State=RunState.Confirmed;r.OfficialSource="manual-video";r.SourceReviewRequired=true;
        h.Version++;Audit(h,"manualVideoAdopted",revision.Note);return revision;
    }
    public ResultRevision RevokeManualResult(ManualResultCommand command)
    {
        if(ReplayManualResult(command,"revoke") is {} replay)return replay;
        var h=EditableHeat(command.HeatId,command.ExpectedHeatVersion);var r=Get(command.RunId);string note=OperationNote(command.Note,"裁判撤销人工视频成绩");
        if(r.HeatId!=h.Id||r.Revision!=command.ExpectedRevision||r.OfficialSource!="manual-video"||
            r.Revisions.LastOrDefault()?.ManualVideo?.ReviewId!=command.ReviewId)throw new DomainException("当前人工视频成绩已改变，请重新核对");
        var revision=new ResultRevision(r.Revision+1,command.RequestId,"pending",null,null,null,command.ReviewId,note,
            DateTimeOffset.UtcNow,"video/mp4","manual-video-revoked",null,ManualOperationHash(command,"revoke"));
        r.Revisions.Add(revision);r.State=RunState.Pending;r.OfficialSource="pending";r.SourceReviewRequired=true;
        h.Version++;Audit(h,"manualVideoRevoked",note);return revision;
    }
    public ResultRevision RestoreManualRunner(ManualResultCommand command)
    {
        if(ReplayManualResult(command,"restore") is {} replay)return replay;
        var h=EditableHeat(command.HeatId,command.ExpectedHeatVersion);var r=Get(command.RunId);string note=OperationNote(command.Note,"裁判恢复选手状态");
        if(r.HeatId!=h.Id||r.Revision!=command.ExpectedRevision||r.State is not (RunState.Dns or RunState.Dnf or RunState.Dsq or RunState.Cancelled)||r.FinishEventId!=null||r.VisionEventId!=null)
            throw new DomainException("选手状态或绑定已改变，请先核对");
        var revision=new ResultRevision(r.Revision+1,command.RequestId,"pending",null,null,null,null,note,DateTimeOffset.UtcNow,"","manual-runner-restored",null,ManualOperationHash(command,"restore"));
        r.Revisions.Add(revision);r.Start=h.Start;r.State=RunState.Pending;r.OfficialSource="pending";r.SourceReviewRequired=true;
        h.Version++;Audit(h,"manualRunnerRestored",note);return revision;
    }
    public sealed record PhotocellNavigation(long? DeviceUs,string? BlockReason);
    public long? ReviewPhotocellDeviceUs(Heat heat,RaceRun run)=>ReviewPhotocellNavigation(heat,run).DeviceUs;
    public PhotocellNavigation ReviewPhotocellNavigation(Heat heat, RaceRun run) =>
        ReviewFinishNavigation(heat, run, false);

    // A manual STOP can guide qualification playback, never serve as a photocell result.
    public PhotocellNavigation QualificationReplayNavigation(Heat heat, RaceRun run) =>
        heat.Phase == HeatPhase.Qualification && !heat.Deleted
            ? ReviewFinishNavigation(heat, run, true)
            : new(null, "仅限资格赛录像回放");

    private PhotocellNavigation ReviewFinishNavigation(Heat heat, RaceRun run, bool allowManualStop)
    {
        PhotocellNavigation Missing(string reason)=>new(null,reason);
        if(run.HeatId!=heat.Id||run.SessionId!=heat.SessionId)return Missing("选手与当前录像不属于同一组，请重新选择。");
        if(run.State is RunState.Dns or RunState.Dnf or RunState.Dsq or RunState.Cancelled)return Missing("该选手处于未出发、未完成或取消状态，请先核对并明确恢复。");
        if(run.FinishEventId is not { } finishId)return Missing("请先在现场计时页，把光电门备份记录匹配给当前选手。");
        if(heat.Start is not { } start||run.Start?.EventId!=start.EventId)return Missing("缺少本组共同起跑记录，请核对组次。");
        var finish = heat.Finishes.Find(item => item.Id == finishId);
        if(finish==null||finish.Ignored||finish.RunId!=run.Id)return Missing("备份记录已撤销或归属不符，请重新匹配。");
        var impulse = finish.Impulse;
        if(impulse is not { Channel:"C1",Manual:false } &&
            !(allowManualStop && impulse is { Channel:"C1M",Manual:true }))return Missing("该备份来自手动STOP，不能作为光电门定位；请手动选择撞线画面。");
        if(finish.Issue.Length!=0)return Missing("备份记录存在设备异常，无法自动定位，请手动核对画面。");
        if(impulse.DeviceId!=start.DeviceId||impulse.ConnectionId!=start.ConnectionId||impulse.Source!=start.Source)
            return Missing("光电门与起跑的设备连接不同，无法自动定位，请手动核对画面。");
        if(impulse.DeviceTimeUs<=start.DeviceTimeUs)return Missing("备份终点早于起跑或跨午夜，需人工核对画面。");
        var elapsed = impulse.DeviceTimeUs - start.DeviceTimeUs;
        if(elapsed>=86_400_000_000L||heat.FinishAuthority=="camera-primary"&&run.BackupElapsedUs!=elapsed)
            return Missing("备份用时与原始事件不符，请重新核对匹配。");
        return new(impulse.DeviceTimeUs,null);
    }

    public ResultRevision AdoptManualBackup(ManualResultCommand command)
    {
        if(ReplayManualResult(command,"backup") is {} replay)return replay;
        var h=EditableHeat(command.HeatId,command.ExpectedHeatVersion);var r=Get(command.RunId);string note=OperationNote(command.Note,"裁判启用光电门备份成绩");
        if(r.HeatId!=h.Id||h.FinishAuthority!="camera-primary"||r.Revision!=command.ExpectedRevision||r.BackupElapsedUs==null||r.FinishEventId==null||
            r.State is RunState.Dns or RunState.Dnf or RunState.Dsq or RunState.Cancelled)throw new DomainException("请先匹配并核验本人的光电门备份，终止状态须先恢复");
        var finish=FindFinish(h,r.FinishEventId);long elapsed=DeviceElapsed(h,finish);
        if(finish.RunId!=r.Id||finish.Ignored||elapsed!=r.BackupElapsedUs)throw new DomainException("备份绑定或设备时刻已改变");
        if(r.State==RunState.Confirmed&&r.OfficialSource=="photocell-backup"&&r.ElapsedUs==elapsed&&r.Revisions.LastOrDefault()?.EvidenceId==finish.Id)return r.Revisions.Last();
        var revision=new ResultRevision(r.Revision+1,command.RequestId,"confirmed",elapsed,null,null,finish.Id,note,DateTimeOffset.UtcNow,"","photocell-backup",null,ManualOperationHash(command,"backup"));
        r.Revisions.Add(revision);r.State=RunState.Confirmed;r.OfficialSource="photocell-backup";r.SourceReviewRequired=true;
        h.Version++;Audit(h,"manualBackupAdopted",note);return revision;
    }
}
