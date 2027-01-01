using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public sealed partial class TimingHub
{
    private sealed record ReviewClosingCheck(string RecordingId, string HeatId, string Name,
        IReadOnlyList<ReviewTodo> ReviewList, string[] UnmatchedFinishes, string[] EvidenceGaps);

    private void MapReviewClosingCheck(WebApplication app)
    {
        app.MapGet("/api/native-view/recordings/{id}/closing-check", (string id, HttpContext c) =>
        {
            if (!NativeViewer(c)) return Results.StatusCode(403);
            c.Response.Headers.CacheControl = "no-store";
            return Results.Json(ReadClosingCheck(id), Wire.Json);
        });
    }

    private ReviewClosingCheck ReadClosingCheck(string id)
    {
        string heatId, heatName, sessionId;
        TimingImpulse? start;
        NativeVideoZero? currentZero;
        var gaps = new List<string>();
        string[] unmatched;
        IReadOnlyList<ReviewTodo> todo;
        bool orderOnly;
        var reviews = new List<(string Label, NativeManualReview Review, NativeVideoZero? Zero)>();
        var receipts = new Dictionary<string, Dictionary<string, long>?>();
        lock (gate)
        {
            var recording = ReadNative(id);
            var heat = Engine.GetHeat(recording.HeatId ?? throw new DomainException("录像尚未关联组次"));
            (heatId, heatName, sessionId, start) = (heat.Id, heat.Name, heat.SessionId, heat.Start);
            orderOnly = heat.OrderOnly;
            todo = ReviewListFor(heat);
            unmatched = heat.Finishes.Where(f => f.RunId == null && !f.Ignored)
                .Select(f => $"{f.Impulse.Raw} · {f.Id}").ToArray();
            if (!orderOnly && start == null) gaps.Add("缺少本组起跑时刻");
            if (heat.EvidenceIncomplete) gaps.Add($"本组已标记为录像证据不完整 · {heat.RecordingNote}");
            currentZero = store.NativeRows<NativeVideoZero>("nativeVideoZero", id).LastOrDefault();
            RememberReceipts(id);

            foreach (var run in Engine.Members(heat))
            {
                if (run.State is RunState.Dns or RunState.Dnf or RunState.Dsq or RunState.Cancelled) continue;
                var (latest, adopted) = ManualReviewProgress(run);
                foreach (var reviewId in new[] { latest, adopted?.ReviewId }.OfType<string>().Distinct())
                {
                    var review = store.NativeRows<NativeManualReview>("nativeManualReview", id: reviewId).SingleOrDefault();
                    var label = $"{run.Athlete.Bib} · {run.Athlete.Name} · 判读 {review?.Version.ToString() ?? reviewId}";
                    if (review == null || review.RunId != run.Id)
                    {
                        gaps.Add($"{label}：缺少本人的判读记录");
                        continue;
                    }
                    var zero = review.ZeroId == null ? null :
                        store.NativeRows<NativeVideoZero>("nativeVideoZero", review.RecordingId, review.ZeroId).SingleOrDefault();
                    reviews.Add((label, review, zero));
                    RememberReceipts(review.RecordingId);
                }
            }
        }

        // A closing check can read large indexes or many screenshots. Keep that I/O outside the hub gate.
        var clocks = new Dictionary<string, CachedNativeClock?>();
        var archive = ReadArchive(id);
        if (!orderOnly && !ValidClosingZero(archive, currentZero, sessionId, start))
            gaps.Add($"录像 {id} 缺少有效的开始画面时间依据");
        foreach (var (label, review, zero) in reviews)
        {
            var clock = ReadArchive(review.RecordingId);
            string image = Path.Combine(NativeFolder(review.RecordingId), "desktop-reviews", review.RequestId + ".jpg");
            if (!HasMatchingReviewImage(image, review.ImageSha256))
                gaps.Add($"{label}：截图缺失或校验失败");
            if (orderOnly)
            {
                if (clock == null || !clock.Index.Pts.Contains(review.FramePtsUs))
                    gaps.Add($"{label}：原片中缺少对应过线帧");
                continue;
            }
            if (!ValidClosingZero(clock, zero, sessionId, start) || zero!.Version != review.ZeroVersion ||
                review.TimingMethod != "fixed-zero-pts-v1" || review.ElapsedUs == null || review.DeviceUs == null ||
                review.PrecisionEligible == false || clock!.Index.PrecisionClientAt(review.FramePtsUs) is not long finishClient ||
                zero.SyncBounds?.SupportsDuration(review.FramePtsUs - zero.FramePtsUs) != true ||
                zero.SyncBounds?.SupportsDuration(finishClient - zero.Proof!.FrameClientUs) != true)
                gaps.Add($"{label}：固定基准或撞线帧时间证据不完整");
        }

        return new(id, heatId, heatName, todo, unmatched, gaps.ToArray());

        void RememberReceipts(string recordingId)
        {
            if (receipts.ContainsKey(recordingId)) return;
            var item = store.NativeRecording(recordingId);
            receipts[recordingId] = item?.HeatId == heatId && item.SessionId == sessionId
                ? RequiredNativeFiles.Where(kind => !orderOnly || kind != "alignment").ToDictionary(kind => kind,
                    kind => store.EvidenceLength("native-" + recordingId, kind, recordingId))
                : null;
        }

        CachedNativeClock? ReadArchive(string recordingId)
        {
            if (clocks.TryGetValue(recordingId, out var cached)) return cached;
            clocks[recordingId] = null;
            if (receipts[recordingId] is not { } lengths)
            {
                gaps.Add($"录像 {recordingId} 与本组或会话不符");
                return null;
            }
            var missing = lengths.Where(file => file.Value <= 0 ||
                NativeLength(NativeFile(NativeFolder(recordingId), file.Key)) != file.Value).Select(file => file.Key).ToArray();
            if (missing.Length > 0)
                gaps.Add($"录像 {recordingId} 缺少完整接收回执或文件 · {string.Join("、", missing)}");
            if (!missing.Contains("session"))
            {
                lock (gate)
                    if (ReadNativeFingerprint(recordingId)?.Complete != true)
                        gaps.Add($"录像 {recordingId} 的采集配置或曝光记录不完整");
            }
            if (missing.Contains("frames") || missing.Contains("alignment")) return null;
            try { return clocks[recordingId] = ReadNativeClock(recordingId); }
            catch (Exception error) when (error is DomainException or IOException or JsonException or InvalidOperationException)
            {
                gaps.Add($"录像 {recordingId} 无法读取逐帧时间依据");
                return null;
            }
        }
    }

    private static bool ValidClosingZero(CachedNativeClock? clock, NativeVideoZero? zero, string sessionId, TimingImpulse? start) =>
        clock != null && zero?.DeviceUs != null && start != null &&
        (zero.GateVersion is NativeClockPrecision.Version or NativeClockPrecision.LocalVersion or NativeClockPrecision.FixedVersion or NativeClockPrecision.LegacyVersion) && zero.SyncBounds?.Version == zero.GateVersion &&
        zero.SyncBounds?.ClockEpoch == zero.ClockEpoch && zero.StartDeviceUs == start.DeviceTimeUs && zero.Proof?.SessionId == sessionId &&
        zero.Proof.Start is { ValueKind: JsonValueKind.Object } proof && proof.TryGetProperty("eventId", out var eventId) &&
        eventId.ValueKind == JsonValueKind.String && eventId.GetString() == start.EventId &&
        zero.TimingEvidenceHash == clock.EvidenceHash && clock.Index.PrecisionClientAt(zero.FramePtsUs) != null;

    private static bool HasMatchingReviewImage(string path, string expectedHash)
    {
        try
        {
            if (NativeLength(path) is < 4 or > 2 * 1024 * 1024) return false;
            using var image = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(image)).Equals(expectedHash, StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException) { return false; }
    }
}
