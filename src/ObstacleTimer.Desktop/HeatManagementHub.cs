using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public sealed partial class TimingHub
{
    public Heat[] ManagedHeats()
    {
        lock (gate) return JsonSerializer.Deserialize<Heat[]>(JsonSerializer.Serialize(Engine.Heats, Wire.Json), Wire.Json)!;
    }

    public void RenameHeat(string id, int version, string name) => Mutate("heatRenamed", () => { Engine.RenameHeat(id, version, name); return true; });
    public sealed record HeatSelection(string Id,int ExpectedVersion);
    public void DeleteHeat(string id,int version)=>DeleteHeats([new(id,version)]);
    public void DeleteHeats(IReadOnlyList<HeatSelection> selected)=>Mutate("heatsDeleted",()=>
    {
        if(selected.Count==0||selected.Select(s=>s.Id).Distinct().Count()!=selected.Count)
            throw new DomainException("请勾选要删除的组次");
        var captures=NativeCaptureStates();
        foreach(var item in selected)
        {
            var heat=Engine.GetHeat(item.Id);
            if(heat.Deleted)continue;
            if(captures.Any(s=>s.HeatId==item.Id&&s.SessionId==Engine.SessionId&&s.State is "starting" or "recording" or "stopping"))
                throw new DomainException($"“{heat.Name}”手机尚未确认停录；本次所选组次都未删除");
            try{Engine.DeleteHeat(item.Id,item.ExpectedVersion);}
            catch(DomainException error){throw new DomainException($"“{heat.Name}”：{error.Message}；本次所选组次都未删除");}
        }
        return true;
    });
    public void RestoreHeat(string id, int version, string name) => Mutate("heatRestored", () => { Engine.RestoreHeat(id, version, name); return true; });

    private sealed record HeatEditRequest(int ExpectedVersion, string Name = "");
    private void MapHeatManagement(WebApplication app)
    {
        app.MapGet("/api/native-view/heat-management", (HttpContext c) =>
        {
            if (!NativeViewer(c)) return Results.StatusCode(403);
            c.Response.Headers.CacheControl = "no-store";
            return Results.Json(ManagedHeats(), Wire.Json);
        });
        foreach (string verb in new[] { "rename", "delete", "restore" })
        {
            string action = verb;
            app.MapPost("/api/native-view/heats/{id}/" + action, async (string id, HttpContext c) =>
            {
                if (!NativeViewer(c)) return Results.StatusCode(403);
                if (c.Request.ContentLength is not (> 0 and <= 4096)) return Results.StatusCode(413);
                var request = await JsonSerializer.DeserializeAsync<HeatEditRequest>(c.Request.Body, Wire.Json, c.RequestAborted)
                    ?? throw new DomainException("缺少组次修改内容");
                if (request.Name == null) throw new DomainException("请填写组号或组名");
                if (action == "rename") RenameHeat(id, request.ExpectedVersion, request.Name);
                else if (action == "delete") DeleteHeat(id, request.ExpectedVersion);
                else RestoreHeat(id, request.ExpectedVersion, request.Name);
                return Results.Json(ManagedHeats().Single(h => h.Id == id), Wire.Json);
            });
        }
    }
}
