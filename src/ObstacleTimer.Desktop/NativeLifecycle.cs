using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public sealed partial class TimingHub
{
    public sealed record NativeCaptureState(string CaptureId,string DeviceId,string SessionId,string? HeatId,string State,int Revision,string Note,string AppVersion);
    public sealed record NativeRecordingLink(string RecordingId,string HeatId,string RequestId,string Note);
    private NativeCaptureState[] NativeCaptureStates()=>store.NativeStates<NativeCaptureState>().ToArray();
    private object[] NativeStopRequests(string phone){lock(gate)return NativeCaptureStates().Where(s=>s.DeviceId==phone&&s.HeatId!=null&&s.State is "starting" or "recording" or "stopping")
        .Where(s=>Engine.Heats.Any(h=>h.Id==s.HeatId&&h.DeviceId==s.DeviceId&&h.SessionId==s.SessionId&&h.StopRecordingRequested)).Select(s=>(object)new{heatId=s.HeatId,captureId=s.CaptureId}).ToArray();}
    private void MapNativeLifecycle(WebApplication app)
    {
        app.MapPost("/api/native-view/recordings/{id}/qualification-check", SaveQualificationCheck);
        app.MapPost("/api/native/capture-state",async(HttpContext c)=>{
            if(c.Request.ContentLength is not (>0 and <=16384))return Results.StatusCode(413);
            var state=await JsonSerializer.DeserializeAsync<NativeCaptureState>(c.Request.Body,Wire.Json,c.RequestAborted)??throw new DomainException("缺少录像状态");
            string device=Device(c);
            if(state.DeviceId!=device||!SafeId(state.CaptureId)||!SafeId(state.SessionId)||state.Revision<1||state.Note==null||state.Note.Length>2000||
                state.State is not ("starting" or "recording" or "stopping" or "saved" or "failed"))throw new DomainException("录像状态无效");
            lock(gate){
                CheckRequestLease(c);
                var old=NativeCaptureStates().FirstOrDefault(s=>s.CaptureId==state.CaptureId);
                if(old!=null){
                    if(old.DeviceId!=device||old.HeatId!=state.HeatId||old.SessionId!=state.SessionId)throw new DomainException("录像不能更换组次或归属");
                    if(old.Revision>state.Revision)return Results.Json(new{accepted=true,latestRevision=old.Revision},Wire.Json);
                    if(old.Revision==state.Revision){if(old!=state)throw new DomainException("同一录像状态版本内容冲突");return Results.Json(new{accepted=true,latestRevision=old.Revision},Wire.Json);}
                    if(old.State is "saved" or "failed" && state.State is "starting" or "recording" or "stopping")throw new DomainException("已结束的录像不能被晚到状态重新开启");
                }
                Heat? heat=state.HeatId==null?null:Engine.GetHeat(state.HeatId);
                if(heat!=null&&(heat.DeviceId!=device||heat.SessionId!=state.SessionId))throw new DomainException("录像状态不属于该组次");
                // Persist before publishing flags. No video, START or score is synthesized.
                CommitMutation("nativeCaptureFlags",()=>{
                if(heat!=null){var all=NativeCaptureStates().Where(s=>s.CaptureId!=state.CaptureId).Append(state).Where(s=>s.HeatId==heat.Id).ToArray();
                    heat.RecordingLive=all.Any(s=>s.State is "starting" or "recording" or "stopping");
                    heat.RecordingSaveConfirmed=!heat.RecordingLive&&all.Any(s=>s.State=="saved");
                    heat.RecordingStopped=!heat.RecordingLive;
                    if(state.State=="failed"){heat.EvidenceIncomplete=true;heat.RecordingNote=state.Note;}
                    heat.Version++;
                }
                return true;},tx=>store.SaveNativeState(state,state.CaptureId,state.Revision,tx));
            }
            Notify();return Results.Json(new{accepted=true,latestRevision=state.Revision},Wire.Json);
        });
        app.MapGet("/api/native-view/capture-states",(HttpContext c)=>{
            if(!NativeViewer(c))return Results.StatusCode(403);lock(gate)return Results.Json(NativeCaptureStates(),Wire.Json);
        });
        app.MapPost("/api/native-view/recordings/{id}/associate",async(string id,HttpContext c)=>{
            if(!NativeViewer(c))return Results.StatusCode(403);
            if(c.Request.ContentLength is not (>0 and <=16384))return Results.StatusCode(413);
            var link=await JsonSerializer.DeserializeAsync<NativeRecordingLink>(c.Request.Body,Wire.Json,c.RequestAborted)??throw new DomainException("缺少组次关联");
            if(link.RecordingId!=id||!SafeId(link.RequestId)||link.Note==null||link.Note.Length>2000)throw new DomainException("原片关联请求无效");
            var item = ReadNative(id);
            lock (gate)
            {
                var replay = store.NativeLink<NativeRecordingLink>(id);
                if (replay != null)
                {
                    if (replay != link) throw new DomainException("原片已经补关联，禁止覆盖历史");
                    return Results.Json(replay, Wire.Json);
                }
                if (item.HeatId != null || store.NativeRows<NativeManualReview>("nativeManualReview", id).Count > 0)
                    throw new DomainException("原片已有归属或判读，不能直接改组");
            }
            lock (gate)
            {
                var target = Engine.GetHeat(link.HeatId);
                if (target.Phase == HeatPhase.Qualification)
                {
                    if (target.Deleted || target.SessionId != item.SessionId || target.Start == null ||
                        store.NativeLink<NativeRecordingLink>(id) != null ||
                        !store.HasEvidence("native-" + id, "video", id))
                        throw new DomainException("资格赛回放需要同一会话、已起跑的组次和完整录像");
                    store.LinkReplay(id, target.Id);
                    return Results.Json(link, Wire.Json);
                }
            }
            var clock = ReadNativeClock(id);
            lock(gate){var existing=store.NativeLink<NativeRecordingLink>(id);
                if(existing!=null){if(existing!=link)throw new DomainException("原片已经补关联，禁止覆盖历史");return Results.Json(existing,Wire.Json);}
                if(item.HeatId!=null||store.ReplayLinks().ContainsKey(id)||store.NativeRows<NativeManualReview>("nativeManualReview",id).Count>0)throw new DomainException("原片已有归属或判读，不能直接改组");
                var h=Engine.GetHeat(link.HeatId);
                if(h.Start==null||h.SessionId!=item.SessionId||h.DeviceId!=item.DeviceId)throw new DomainException("组次缺少同会话起跑，不能关联");
                var time=CalculateNativeFrame(clock.Index.Frames,AlignmentWithStart(clock.Index.Alignment,h.Start),clock.Index.Pts[0]);
                if(time.DeviceUs==null)throw new DomainException("原片没有与该起跑同连接的历史时间依据");
                store.SaveNativeLink(link,id,link.HeatId);
            }
            Notify();return Results.Json(link,Wire.Json);
        });
    }
    private static JsonElement AlignmentWithStart(JsonElement alignment,TimingImpulse? start){
        if(start==null||alignment.ValueKind!=JsonValueKind.Object||alignment.TryGetProperty("start",out var existing)&&existing.ValueKind==JsonValueKind.Object)return alignment;
        var data=alignment.EnumerateObject().ToDictionary(p=>p.Name,p=>(object)p.Value.Clone());
        data["start"]=new{eventId=start.EventId,start.DeviceId,start.ConnectionId,start.Source,start.Raw,start.DeviceTimeUs,start.HostUs};return JsonSerializer.SerializeToElement(data,Wire.Json);
    }
}
