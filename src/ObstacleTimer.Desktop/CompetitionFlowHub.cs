using ObstacleTimer.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using System.Text.Json;

namespace ObstacleTimer.Desktop;

public sealed partial class TimingHub
{
    public void ImportRoster(Athlete[] athletes) => Mutate("rosterImported", () =>
    {
        if (Engine.Divisions.Count>0 || Engine.ActiveHeat!=null) throw new DomainException("请在确认抽签前导入名单");
        if (Engine.Athletes.Concat(athletes).GroupBy(a=>a.Bib,StringComparer.OrdinalIgnoreCase).Any(g=>g.Count()>1))
            throw new DomainException("号码重复，请核对名单");
        if (Engine.Athletes.Count>0 || Engine.Heats.Count>0) BackupWorkspace();
        Engine.Athletes.AddRange(athletes);
        return athletes.Length;
    });

    public void SaveDraw(string[] starts,bool scoped=false) => Mutate("drawConfirmed", () =>
    {
        if (Engine.ActiveHeat!=null || Engine.Divisions.Any(d=>d.Qualifiers.Count>0 && (!scoped || d.Starts.Intersect(starts).Any())))
            throw new DomainException("比赛已开始，不能重新抽签");
        if(scoped && Engine.Divisions.Count==0 && Engine.Athletes.All(a=>a.Division=="") &&
            Engine.Heats.Any(h=>!h.Deleted && h.Phase==HeatPhase.Qualification))
            throw new DomainException("已有手动记录，请从现场计时开启自动轮转");
        var all=Engine.Athletes.ToDictionary(a=>a.Id);
        if(scoped)
        {
            var divisions=all.Values.Where(a=>starts.Contains(a.Id)).Select(a=>a.Division).ToHashSet();
            all=all.Values.Where(a=>divisions.Contains(a.Division)).ToDictionary(a=>a.Id);
        }
        if (starts.Length==0 || starts.Length!=all.Count || !starts.ToHashSet().SetEquals(all.Keys))
            throw new DomainException("请重新进行全员抽签");
        var info=store.ReadCompetitionInformation();
        if (Engine.Divisions.Count>0) BackupWorkspace();
        var updated=starts.GroupBy(id=>all[id].Division).Select(g=>BuildFlight(g.Key,g.ToArray(),info)).ToList();
        Engine.Divisions=Engine.Divisions.Where(d=>scoped && !updated.Any(x=>x.Name==d.Name)).Concat(updated).ToList();
        return true;
    });

    public string StartFlight(string name, TimingProfile profile) => Mutate("flightStarted", () =>
    {
        var d=Engine.DivisionFor(name);
        if (Engine.ActiveHeat is {} active)
        {
            if (d.Next?.HeatId==active.Id)
            {
                if (active.SessionId!=Engine.SessionId && !active.RecordingStopped)
                {
                    if (Engine.OnlinePhone!=active.DeviceId || NativeCaptureStates().Any(s=>s.HeatId==active.Id))
                        throw new DomainException("请重连原手机并核对上一会话录像状态");
                    active.SessionId=Engine.SessionId;
                    active.State=HeatState.Preparing;
                    active.Interrupted=false;
                    active.Warning="";
                    foreach (var r in Engine.Members(active).Where(r=>!r.IsTerminal))
                    {
                        r.SessionId=Engine.SessionId;
                        r.State=RunState.Preparing;
                    }
                    active.Version++;
                }
                return active.Id;
            }
            if (!d.Qualifiers.Contains(active.Id)) throw new DomainException("请先完成当前比赛组次");
            if (Engine.Members(active).All(r=>r.IsTerminal))
            {
                Engine.CompleteStart(d,active);
                return Engine.ActiveHeat?.Id??active.Id;
            }
            if (active.State==HeatState.Pending && active.Start==null && active.Finishes.Count==0)
            {
                active.State=HeatState.Preparing;
                active.Interrupted=false;
                active.Warning="";
                active.SessionId=Engine.SessionId;
                foreach (var r in Engine.Members(active)) { r.SessionId=Engine.SessionId; r.State=RunState.Preparing; }
            }
            if (active.State is HeatState.Ready or HeatState.Preparing) Engine.ArmHeat(active.Id);
            d.Paused=false;
            return active.Id;
        }
        d.Paused=false;
        return Engine.BeginDivision(d,profile).Id;
    });

    public string RepeatStart(string name,string heatId,int revision) => Mutate("repeatQualification",()=>
    {
        var d=Engine.DivisionFor(name);
        int i=d.Qualifiers.IndexOf(heatId);
        var old=Engine.GetHeat(heatId);
        var run=Engine.Members(old).Single();
        if (i<0 || d.Seeds.Length!=0 || old.State!=HeatState.Closed || run.Revision!=revision ||
            Engine.ActiveHeat!=null || !Engine.TimyOnline) throw new DomainException("请核对出发位和设备状态后重试");
        // Keep raw impulses and the previous heat. Only the replacement counts in this division.
        var repeat=Engine.PrepareHeat([run.Athlete.Id],$"{name} 资格赛 {d.StartLabel(i)} 重跑 {Engine.Heats.Count+1}",old.Profile,phase:HeatPhase.Qualification);
        d.Qualifiers[i]=repeat.Id;
        d.Paused=false;
        Engine.ArmHeat(repeat.Id);
        return repeat.Id;
    });

    public void ToggleRotation(string name) => Mutate("rotationChanged",()=>
    {
        var d=Engine.DivisionFor(name);
        d.Paused=!d.Paused;
        if (!d.Paused) Engine.AutoFinish();
        return d.Paused;
    });

    public void SeedDivision(string name,string[] ids,string[] fingerprint,int? choice=null) => Mutate("seedsConfirmed",()=>
    {
        var d=Engine.DivisionFor(name);
        var heats=d.Qualifiers.Select(Engine.GetHeat).ToArray();
        if (heats.Length!=d.Starts.Length || heats.Any(h=>h.Deleted || h.State!=HeatState.Closed ||
            Engine.Members(h).Any(r=>!r.IsTerminal))) throw new DomainException("请先处理完本小项所有出发位并结束组次");
        var table=QualificationPlace.Calculate(heats,Engine.Runs,d.Quota,d);
        if (!fingerprint.SequenceEqual(table.Select(p=>p.Fingerprint)))
            throw new DomainException("成绩有变化，请重新核对排名");
        d.Seed(ids,table,choice);
        if (Engine.ActiveHeat==null && Engine.OnlinePhone!=null) Engine.BeginDivision(d,new());
        return true;
    });

    private record OrderRequest(string HeatId,int Version,string[] Runs);
    private void MapScheduledOrder(WebApplication app)
    {
        app.MapPost("/api/native-view/recordings/{id}/order",async (string id,HttpContext c)=>
        {
            if (!NativeViewer(c)) return Results.StatusCode(403);
            if (c.Request.ContentLength is not (>0 and <=8192)) return Results.StatusCode(413);
            var input=await JsonSerializer.DeserializeAsync<OrderRequest>(c.Request.Body,Wire.Json,c.RequestAborted)
                ?? throw new DomainException("缺少判读名单");
            var next=Mutate("orderConfirmed",()=>
            {
                if (ReadNative(id).HeatId!=input.HeatId || !store.HasEvidence("native-"+id,"video",id))
                    throw new DomainException("本组原片尚未就绪");
                Engine.ConfirmOrder(input.HeatId,input.Version,id,input.Runs);
                return Engine.ActiveHeat?.Name??"";
            });
            return Results.Json(new { next },Wire.Json);
        });
    }
}
