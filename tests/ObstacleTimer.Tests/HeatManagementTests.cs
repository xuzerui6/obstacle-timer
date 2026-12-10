using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ObstacleTimer.Core;
using ObstacleTimer.Desktop;

internal static class HeatManagementTests
{
    public static async Task Run(Action<bool, string> check, Action<Action, string> reject)
    {
        var profile = new TimingProfile(10000, RoundingMode.Cut, true);
        var engine = new RaceEngine("managed-groups") { OnlinePhone = "phone", TimyOnline = true };
        engine.Athletes.Add(new("a", "1", "模拟选手", ""));
        var first = engine.PrepareHeat(["a"], "", profile);
        check(first.Name == "第 1 组", "new group uses the first available number");
        string runId = first.RunIds.Single();
        engine.RenameHeat(first.Id, first.Version, "003");
        check(first.Name == "第 3 组" && first.RunIds.Single() == runId, "editing a numeric group preserves runner ownership");
        int renamed = first.Version, audits = engine.BindingHistory.Count;
        engine.RenameHeat(first.Id, first.Version, "第3组");
        check(first.Version == renamed && engine.BindingHistory.Count == audits, "repeating the same group name does not append a version");
        reject(() => engine.RenameHeat(first.Id, renamed - 1, "4"), "stale group rename cannot overwrite another edit");
        reject(() => engine.RenameHeat(first.Id, first.Version, "0"), "zero is not a valid group number");
        reject(() => engine.RenameHeat(first.Id, first.Version, "坏\n组名"), "control characters cannot enter a group label");
        engine.DeleteHeat(first.Id, first.Version);
        int deletedVersion = first.Version;
        engine.DeleteHeat(first.Id, renamed);
        check(first.Deleted && first.Version == deletedVersion && engine.Get(runId).HeatDeleted && engine.ActiveHeat == null,
            "delete is repeatable and frees the active slot without removing runs");
        reject(() => engine.SetStatus(runId, RunState.Dnf, ""), "deleted group results cannot be changed by a late status edit");
        reject(() => engine.ArmHeat(first.Id), "deleted groups cannot be armed");
        var second = engine.PrepareHeat(["a"], "3", profile);
        check(second.Name == "第 3 组", "a deleted group number can be used again");
        reject(() => engine.RestoreHeat(first.Id, first.Version, "3"), "restore refuses a number now owned by a different group");
        engine.RestoreHeat(first.Id, first.Version, "女子预赛");
        check(!first.Deleted && first.Name == "女子预赛" && engine.ActiveHeat?.Id == second.Id && first.State == HeatState.Closed,
            "restore can choose another name without stealing the current race");
        reject(() => engine.RenameHeat(second.Id, second.Version, "女子预赛"), "visible group names cannot become ambiguous");
        engine.ArmHeat(second.Id);
        reject(() => engine.DeleteHeat(second.Id, second.Version), "an armed group must be ended before deletion");
        engine.OnImpulse(TimyParser.Parse("0001 C0 12:00:00.00 00", "device", "connection", 1000000)!);
        reject(() => engine.DeleteHeat(second.Id, second.Version), "running timing cannot be silently deleted");
        engine.CloseHeatForReview(second.Id, second.Version, "测试结束");
        engine.DeleteHeat(second.Id, second.Version);
        var free = engine.PrepareHeat(["a"], "", profile);
        check(free.Name == "第 1 组", "default numbering fills available slots instead of using total history count");
        var scored = engine.Get(runId);
        scored.State = RunState.Confirmed; scored.TimingMethod = "timy-device"; scored.Profile = profile;
        scored.Start = TimyParser.Parse("0001 C0 12:00:00.00 00", "device", "connection", 1)!;
        scored.Revisions.Add(new(1, "score", "confirmed", 1234567, null, null, null, "fixture", DateTimeOffset.UtcNow));
        check(RaceEngine.RankOf(scored, engine.Runs) == 1, "restored original score can be ranked without recalculation");
        var slower = engine.Get(free.RunIds.Single()); slower.State = RunState.Confirmed; slower.TimingMethod = "timy-device";
        slower.Start = scored.Start; slower.Revisions.Add(new(1, "slower", "confirmed", 1600000, null, null, null, "fixture", DateTimeOffset.UtcNow));
        check(RaceEngine.RankOf(slower, engine.Runs) == 2, "ranking compares all visible confirmed results");
        engine.RenameHeat(first.Id, first.Version, "女子预赛（复核）");
        check(first.Name == "女子预赛（复核）" && RaceEngine.RankOf(scored, engine.Runs) == 1,
            "closed scored heat can be renamed during post-heat review without touching results");
        engine.RenameHeat(first.Id, first.Version, "女子预赛");
        reject(() => engine.SetStatus(runId, RunState.Dns, ""), "closed DNS needs expected heat and runner versions");
        reject(() => engine.SetStatus(runId, RunState.Dnf, "", first.Version, scored.Revision - 1), "stale DNF cannot replace a closed score");
        check(!first.Deleted && first.Name == "女子预赛" && scored.ElapsedUs == 1234567 &&
            RaceEngine.RankOf(slower, engine.Runs) == 2 && engine.Ranking().Contains(scored),
            "blocked operations preserve the confirmed result and ranking");
        engine.DeleteHeat(first.Id, first.Version);
        check(first.Deleted && scored.ElapsedUs == 1234567 && !engine.Ranking().Contains(scored),
            "closed scored heat soft-deletes with results retained but hidden");
        engine.RestoreHeat(first.Id, first.Version, "女子预赛");
        check(!first.Deleted && first.State == HeatState.Closed && engine.Ranking().Contains(scored) &&
            RaceEngine.RankOf(slower, engine.Runs) == 2,
            "restoring a soft-deleted scored heat returns its results to ranking");

        engine.CloseHeatForReview(free.Id, free.Version, "fixture complete");
        engine.ReopenHeat(first.Id, first.Version, "review only");
        engine.DeleteHeat(free.Id, free.Version);
        var purgeNow = DateTimeOffset.UtcNow;
        check(engine.PurgeExpiredDeletedHeats(purgeNow.AddDays(29)).Count == 0 && engine.Heats.Contains(free),
            "deleted heats are retained for the full 30-day window");
        var purged = engine.PurgeExpiredDeletedHeats(purgeNow.AddDays(31));
        // The earlier deleted "second" heat crosses the same 30-day boundary.
        check(purged.Count == 2 && purged.Any(p => p.HeatId == free.Id) && purged.Any(p => p.HeatId == second.Id) &&
            !engine.Heats.Contains(free) && !engine.Heats.Contains(second) &&
            engine.Runs.All(r => r.HeatId != free.Id && r.HeatId != second.Id) &&
            engine.BindingHistory.All(b => b.HeatId != free.Id && b.HeatId != second.Id),
            "deleted heats purge permanently after 30 days with runs and history");
        engine.DeleteHeat(first.Id, first.Version); first.DeletedAt = null;
        check(engine.PurgeExpiredDeletedHeats(purgeNow).Count == 0 && first.DeletedAt != null,
            "legacy deletions without a timestamp start their retention window at first scan");
        engine.RestoreHeat(first.Id, first.Version, "女子预赛");
        reject(() => engine.SetStatus(runId, RunState.Dns, ""), "reopening for review does not bypass status version guards");

        var recovered=new RaceEngine("recovered-group"){OnlinePhone="phone",TimyOnline=true};
        recovered.Athletes.Add(new("a","1","恢复测试",""));var recoveredHeat=recovered.PrepareHeat(["a"],"1",profile);recovered.ArmHeat(recoveredHeat.Id);
        recovered.OnImpulse(TimyParser.Parse("0001 C0 12:00:00.00 00","device","connection",1000000)!);
        var originalStart=recoveredHeat.Start;recovered.RecoverAfterRestart();recovered.DeleteHeat(recoveredHeat.Id,recoveredHeat.Version);
        check(recoveredHeat.Deleted&&recoveredHeat.Start==originalStart,"historical interrupted groups can be archived without pretending a race is still live");
        await using(var batch=new TimingHub(Path.Combine(Path.GetTempPath(),"bulk-groups-"+Wire.Id()),TestPorts.Pair(),true))
        {
            batch.Engine.OnlinePhone="batch-phone";batch.Engine.TimyOnline=true;
            var a=batch.AddAthlete("1","批量测试","");var old=batch.PrepareHeat([a.Id],"1",profile);batch.CloseHeatForReview(old.Id,old.Version,"fixture");
            var live=batch.PrepareHeat([a.Id],"2",profile);batch.ArmHeat(live.Id);
            reject(()=>batch.DeleteHeats([new(old.Id,old.Version),new(live.Id,live.Version)]),"batch deletion refuses an armed group");
            check(batch.ManagedHeats().All(h=>!h.Deleted)&&batch.Engine.Runs.All(r=>!r.HeatDeleted),"an error after the first batch item rolls back all groups and ranking flags");
            live=batch.Engine.GetHeat(live.Id);batch.CloseHeatForReview(live.Id,live.Version,"fixture");old=batch.Engine.GetHeat(old.Id);
            batch.DeleteHeats([new(old.Id,old.Version),new(live.Id,live.Version)]);
            check(batch.ManagedHeats().All(h=>h.Deleted)&&batch.Engine.Runs.Count==2,"bulk deletion commits all selected groups while retaining raw runs");
        }
        string directory = Path.Combine(Path.GetTempPath(), "group-management-" + Wire.Id());
        string heatId, recording = "managed-original";
        int port = TestPorts.Pair();
        await using (var hub = new TimingHub(directory, port, true))
        {
            await hub.StartAsync();
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            static StringContent Body(object value) => new(JsonSerializer.Serialize(value, Wire.Json), Encoding.UTF8, "application/json");
            var paired = await http.PostAsync("/api/pair", Body(new { secret = hub.PairSecret, deviceId = "group-phone" }));
            var pairing = await paired.Content.ReadFromJsonAsync<JsonElement>(Wire.Json);
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", pairing.GetProperty("token").GetString());
            hub.Engine.OnlinePhone = "group-phone"; hub.Engine.TimyOnline = true;
            var athlete = hub.AddAthlete("8", "组次管理测试", "");
            var heat = hub.PrepareHeat([athlete.Id], "20", profile); heatId = heat.Id;
            var renamedResponse = await http.PostAsync($"/api/native-view/heats/{heatId}/rename", Body(new { expectedVersion = heat.Version, name = "2" }));
            check(renamedResponse.IsSuccessStatusCode && heat.Name == "第 2 组", "local management API renames the selected group");
            var manifest = new TimingHub.NativeRecording(recording, "group-phone", heat.SessionId, heatId, "2026-12-09T00:00:00Z");
            (await http.PostAsync("/api/native/recordings", Body(manifest))).EnsureSuccessStatusCode();
            byte[] video = [1, 2, 3, 4, 5, 6];
            async Task Upload(string kind, byte[] bytes)
            {
                string sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                (await http.PostAsync($"/api/native/recordings/{recording}/{kind}?offset=0&length={bytes.Length}&sha256={sha}", new ByteArrayContent(bytes))).EnsureSuccessStatusCode();
            }
            await Upload("video", video);
            var capture = new TimingHub.NativeCaptureState(recording, "group-phone", heat.SessionId, heatId, "recording", 1, "", "test");
            (await http.PostAsync("/api/native/capture-state", Body(capture))).EnsureSuccessStatusCode();
            var blocked = await http.PostAsync($"/api/native-view/heats/{heatId}/delete", Body(new { expectedVersion = heat.Version }));
            check(blocked.StatusCode == HttpStatusCode.Conflict && !heat.Deleted, "phone recording blocks group deletion at the server");
            (await http.PostAsync("/api/native/capture-state", Body(capture with { State = "saved", Revision = 2 }))).EnsureSuccessStatusCode();
            heat = hub.Engine.GetHeat(heatId);
            hub.ArmHeat(heatId); hub.Inject("0001 C0 12:00:00.00 00"); hub.Inject("0001 C1 12:00:01.00 00");
            hub.CloseHeatForReview(heatId, heat.Version, "测试结束");
            // Register a browser recording on the closed heat so the review
            // would otherwise pass ownership and version validation.
            (await http.PostAsync("/api/recording-ready", Body(new RecordingReady(heatId, recording, "group-phone", "video/mp4", 120, 640, 480, 1)))).EnsureSuccessStatusCode();
            var reviewedRunner = hub.Engine.Members(heat).Single();
            var firstReview = new ReviewSubmission("baseline-review", heatId, reviewedRunner.Id, recording, "group-phone",
                0, 0, .5, "baseline-image", "");
            (await http.PostAsync("/api/reviews", Body(firstReview))).EnsureSuccessStatusCode();
            var oldStart = heat.Start; var oldEvent = heat.Finishes.Single().Id;
            var deleted = await http.PostAsync($"/api/native-view/heats/{heatId}/delete", Body(new { expectedVersion = heat.Version }));
            deleted.EnsureSuccessStatusCode();
            check(heat.Deleted && heat.Start == oldStart && heat.Finishes.Single().Id == oldEvent,
                "deletion preserves the original START and finish identities");
            var visible = await http.GetFromJsonAsync<JsonElement>("/api/native-view/recordings", Wire.Json);
            check(visible.GetArrayLength() == 0 && hub.Snapshot().GetProperty("heats").GetArrayLength() == 0 && hub.Snapshot().GetProperty("runs").GetArrayLength() == 0,
                "deleted groups disappear from normal group, runner and recording lists");
            check((await http.GetAsync($"/api/native-view/recordings/{recording}/reviews")).StatusCode == HttpStatusCode.Gone,
                "an already open deleted recording cannot keep an editable judging roster");
            var deletedReview = firstReview with { RequestId = "deleted-review", EvidenceId = "deleted-image", ExpectedReviewRevision = 1 };
            using (var denied = await http.PostAsync("/api/reviews", Body(deletedReview)))
                check(denied.StatusCode == HttpStatusCode.Conflict && hub.Engine.Get(reviewedRunner.Id).Reviews.Count == 1,
                    "the phone review route refuses judging mutations for a deleted heat");
            heat = hub.Engine.GetHeat(heatId);
            string auditPath = Path.Combine(directory, "deleted-audit.json");
            hub.ExportAudit(auditPath);
            using (var audit = JsonDocument.Parse(File.ReadAllBytes(auditPath)))
                check(audit.RootElement.GetProperty("recordings").EnumerateArray().Any(row => row.GetProperty("recordingId").GetString() == recording),
                    "full audit export retains deleted recording manifest rows hidden from judging");
            var lateCapture = capture with { CaptureId = "late-open", State = "starting", Revision = 1 };
            (await http.PostAsync("/api/native/capture-state", Body(lateCapture))).EnsureSuccessStatusCode();
            var stop = await http.GetFromJsonAsync<JsonElement>("/api/native/session", Wire.Json);
            check(stop.GetProperty("stopRequests").EnumerateArray().Any(s => s.GetProperty("captureId").GetString() == "late-open"),
                "a camera-start callback arriving after deletion gets an explicit stop request");
            (await http.PostAsync("/api/native/capture-state", Body(lateCapture with { State = "saved", Revision = 2 }))).EnsureSuccessStatusCode();
            await Upload("cadence", Encoding.UTF8.GetBytes("{}"));
            check(File.ReadAllBytes(Path.Combine(directory, "native-recordings", recording, "video.mp4")).SequenceEqual(video),
                "deletion retains original bytes and permits late evidence upload");
            var next = hub.PrepareHeat([athlete.Id], "2", profile);
            var restored = await http.PostAsync($"/api/native-view/heats/{heatId}/restore", Body(new { expectedVersion = heat.Version, name = "4" }));
            check(restored.IsSuccessStatusCode && heat.Name == "第 4 组" && hub.Engine.ActiveHeat?.Id == next.Id,
                "restoring history leaves a different current group untouched");
            check((await http.GetFromJsonAsync<JsonElement>("/api/native-view/recordings", Wire.Json)).GetArrayLength() == 1,
                "restoring a group also restores its original recording entry");
            using (var db = new SqliteConnection("Data Source=" + Path.Combine(directory, "timing.sqlite")))
            {
                db.Open(); using var command = db.CreateCommand();
                command.CommandText = $"CREATE TRIGGER reject_heat_delete BEFORE UPDATE ON heats WHEN NEW.id='{heatId}' AND json_extract(NEW.json,'$.deleted')=1 BEGIN SELECT RAISE(ABORT,'fixture'); END;";
                command.ExecuteNonQuery();
                bool failed = false; try { hub.DeleteHeat(heatId, heat.Version); } catch (SqliteException) { failed = true; }
                check(failed && !hub.Engine.GetHeat(heatId).Deleted && hub.Engine.Members(hub.Engine.GetHeat(heatId)).All(r => !r.HeatDeleted),
                    "failed SQLite commit rolls back both group visibility and runner ranking flags");
                command.CommandText = "DROP TRIGGER reject_heat_delete"; command.ExecuteNonQuery();
            }
            heat = hub.Engine.GetHeat(heatId); hub.DeleteHeat(heatId, heat.Version);
        }
        using (var db = new SqliteConnection("Data Source=" + Path.Combine(directory, "timing.sqlite")))
        { db.Open(); using var cmd = db.CreateCommand(); cmd.CommandText = "PRAGMA user_version=5"; cmd.ExecuteNonQuery(); }
        await using (var restarted = new TimingHub(directory, TestPorts.Pair(), true))
        {
            var history = restarted.ManagedHeats().Single(h => h.Id == heatId);
            check(history.Deleted && restarted.Engine.Members(history).All(r => r.HeatDeleted) && restarted.ManagedHeats().Length == 2,
                "restart retains deleted history without resurrecting it in active lists");
            string backup = Directory.GetFiles(directory, "timing.pre-v6-*.sqlite").Single();
            using var old = new SqliteConnection("Data Source=" + backup); old.Open(); using var cmd = old.CreateCommand();
            cmd.CommandText = "PRAGMA user_version";
            check((long)cmd.ExecuteScalar()! == 5 && File.Exists(Path.ChangeExtension(backup, "sync-proof.key")),
                "v6 creates a readable pre-upgrade v5 backup and matching clock proof key");
            restarted.RestoreHeat(heatId, history.Version, "恢复组");
            check(restarted.Engine.GetHeat(heatId).Start != null && restarted.Engine.GetHeat(heatId).Finishes.Count == 1,
                "restore after restart keeps raw timing history available");
        }
    }
}
