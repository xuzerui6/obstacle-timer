using Microsoft.AspNetCore.Http;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public sealed partial class TimingHub
{
    // Read-only compatibility for reviews saved by the previous desktop version.
    public sealed record CheckRequest(string RequestId,string HeatId,string RunId,int HeatVersion,int Revision,
        string StartId,string EvidenceHash,long FramePtsUs,string? PreviousId);
    public sealed record QualificationCheck(string RecordingId,CheckRequest Request,long ElapsedUs,long? OriginalUs,DateTimeOffset Saved);

    private object? ReplayNavigation(string? replay, string session, string recording)
    {
        if (replay == null) return null;
        var heat = Engine.GetHeat(replay);
        if (heat.SessionId != session || heat.Deleted || heat.Phase != HeatPhase.Qualification ||
            heat.RunIds.Count != 1 || heat.Start is not { } start) return null;
        var runner = Engine.Members(heat).Single();
        return new {
            check = store.LatestCheck(recording,runner.Id),
            sessionId = session,
            runId = runner.Id, runner.Athlete.Bib, runner.Athlete.Name, runner.Revision, runner.ElapsedUs,
            display = runner.ElapsedUs is long us ? runner.Profile?.Display(us) : null,
            start = new { start.EventId, start.DeviceId, start.ConnectionId, start.Source, start.DeviceTimeUs }
        };
    }

    private IResult ReplayLibrary(string? filter, int limit)
    {
        List<NativeRecording> clips;
        Dictionary<string,string> manual;
        Dictionary<string,string> names;
        lock (gate)
        {
            clips = store.NativeRecordings(limit: filter == null ? limit : int.MaxValue);
            manual = store.ReplayLinks();
            names = Engine.Heats.Where(h => !h.Deleted).ToDictionary(h => h.Id,h => h.Name);
        }
        var rows = new List<object>();
        var pending = new List<object>();
        foreach (var item in clips)
        {
            if (rows.Count >= limit) break;
            string id = item.RecordingId;
            string? replay = null;
            if (item.HeatId == null) manual.TryGetValue(id, out replay);
            if (replay != null && !names.ContainsKey(replay)) continue;
            var group = item.HeatId ?? replay;
            bool unmatched = filter != null && group == null;
            if (filter != null && group != filter && (!unmatched || pending.Count >= limit)) continue;
            lock (gate)
            {
                var upload = NativeUploadView(id, item.DeviceId, item.SessionId);
                bool video = upload.ConfirmedFiles.Contains("video");
                (unmatched ? pending : rows).Add(new {
                    item.RecordingId, item.CreatedUtc, item.SessionId, item.HeatId, replayHeatId = replay, automatic = false,
                    replayNavigation = ReplayNavigation(replay, item.SessionId,id),
                    name = group == null ? "未关联组次" : names[group], videoComplete = video,
                    timeEvidenceComplete = upload.ConfirmedFiles.Contains("frames") && upload.ConfirmedFiles.Contains("alignment"),
                    url = video ? $"/api/native-view/recordings/{id}/video" : null, upload
                });
            }
        }
        return Results.Json(rows.Concat(pending).ToArray(), Wire.Json);
    }
}
