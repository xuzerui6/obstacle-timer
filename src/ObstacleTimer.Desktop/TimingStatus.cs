using System.Text.Json;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public sealed partial class TimingHub
{
    // Provisional status freshness windows. Revisit with bench data and Run B's report cadence.
    private const long SyncStatusMaxAgeUs = 8_000_000;
    private const long QueueStatusMaxAgeUs = 15_000_000;

    private sealed record NativeSyncStatus(string Quality, double? RttUs, double? JitterUs, double? PredictionUs=null);
    private sealed record NativeQueueEntry(string CaptureId, string SessionId, string State);
    private sealed record NativeStatusReport(string SessionId, NativeSyncStatus? Sync, NativeQueueEntry[]? Queue);
    private sealed record ReceivedStatus<T>(string DeviceId, string SessionId, long ReceivedUs, T Value);
    private ReceivedStatus<NativeSyncStatus>? nativeSync;
    private ReceivedStatus<NativeQueueEntry[]>? nativeQueue;

    public sealed record UploadStatus(string State, IReadOnlyList<string> ConfirmedFiles, int RequiredFiles, string? Queue);
    public sealed record CaptureStatus(string? CaptureId, string State, UploadStatus? Upload);
    public sealed record ReviewTodo(string RunId, string Bib, string Name, string State);
    public sealed record FieldStatus(bool TimyOnline, bool Paired, bool PhoneOnline, string SessionId, string Sync,
        int? QueuedCaptures, string? ActiveHeatId, string? ActiveHeatName, HeatState? ActiveHeatState, CaptureStatus? ActiveCapture,
        string? ViewedHeatId, string? ViewedHeatName, CaptureStatus? ViewedCapture, string? ArmBlock,
        string? SelectedArmBlock, IReadOnlyList<ReviewTodo> ReviewList)
    {
        public bool LostPhone { get; init; }
        public CaptureStatus? InterruptedCapture { get; init; }
        public int PendingReview => ReviewList.Count(row => row.State == "待判");
        public int PendingAdoption => ReviewList.Count(row => row.State == "待采用");
    }

    private void ReceiveNativeStatus(JsonElement data, string device, PhoneSocket peer, long receivedUs)
    {
        var report = data.Deserialize<NativeStatusReport>(Wire.Json) ?? throw new DomainException("缺少手机状态");
        if (report.Sync is { } sync && (sync.Quality is not ("ready" or "degraded" or "waiting") ||
            sync.PredictionUs is < 0 or > 2500 || sync.RttUs is < 0 || sync.JitterUs is < 0 ||
            !double.IsFinite(sync.RttUs ?? 0) || !double.IsFinite(sync.JitterUs ?? 0)))
            throw new DomainException("手机同步状态无效");
        if (report.Queue is { } queue && (queue.Length > 100 || queue.Any(entry =>
            entry == null || !SafeId(entry.CaptureId) || !SafeId(entry.SessionId) ||
            entry.State is not ("queued" or "uploading" or "paused")) ||
            queue.Select(entry => (entry.CaptureId, entry.SessionId)).Distinct().Count() != queue.Length))
            throw new DomainException("手机上传队列无效");

        lock (gate)
        {
            if (report.SessionId != Engine.SessionId || Engine.OnlinePhone != device ||
                !sockets.TryGetValue(device, out var current) || !ReferenceEquals(current, peer))
                throw new DomainException("手机状态会话已失效");
            if (data.TryGetProperty("cameraStamp",out var stamp) && stamp.ValueKind==JsonValueKind.Number &&
                stamp.TryGetInt64(out long value) && value>0 && (cameraPeer!=peer || value>cameraStamp))
            {
                if(cameraPeer!=peer)consumedStamp=0;
                cameraPeer=peer; cameraStamp=value; cameraSeen=receivedUs;
            }
            if (report.Sync is { } syncValue) nativeSync = new(device, report.SessionId, receivedUs, syncValue);
            if (report.Queue is { } queueValue) nativeQueue = new(device, report.SessionId, receivedUs, queueValue);
        }
    }

    private T? FreshStatus<T>(ReceivedStatus<T>? report, long now, long maxAge) where T : class =>
        report != null && report.DeviceId == Engine.OnlinePhone && report.SessionId == Engine.SessionId &&
        now - report.ReceivedUs >= 0 && now - report.ReceivedUs <= maxAge ? report.Value : null;

    private UploadStatus NativeUploadView(string id, string device, string session, bool phoneSaved = true, long? now = null, bool registered = true)
    {
        var receipts = registered ? store.NativeFileReceipts(id) : new HashSet<string>();
        var confirmed = RequiredNativeFiles.Where(receipts.Contains).ToArray();
        var progress = RequiredNativeFiles.Select(kind => registered && nativeTransfers.TryGetValue((id, kind), out bool received)
            ? (bool?)received : null).ToArray();
        var queue = device == Engine.OnlinePhone
            ? FreshStatus(nativeQueue, now ?? Wire.NowUs(), QueueStatusMaxAgeUs)
                ?.FirstOrDefault(entry => entry.CaptureId == id && entry.SessionId == session)?.State
            : null;
        string state = confirmed.Length == RequiredNativeFiles.Length ? "confirmed"
            : RequiredNativeFiles.Select((kind, index) => receipts.Contains(kind) || progress[index] == true).All(received => received)
                ? "verifying"
                : queue != null || progress.Any(value => value.HasValue) || confirmed.Length > 0 ? "queued"
                : phoneSaved ? "phone-saved" : "unknown";
        return new(state, Array.AsReadOnly(confirmed), RequiredNativeFiles.Length, queue);
    }

    // The replay selection can refer to an unrelated recording. Follow the interrupted
    // capture by ID, even if it was recorded without a competition heat.
    private string? disconnectedPhone;
    private readonly Dictionary<string,NativeCaptureState> interruptedTakes = new();

    private CaptureStatus? InterruptedStatus(long now)
    {
        if (disconnectedPhone == null) return null;
        foreach (var take in interruptedTakes.Values.ToArray())
        {
            var upload=NativeUploadView(take.CaptureId,take.DeviceId,take.SessionId,take.State=="saved",now);
            if (upload.State!="confirmed") return new(take.CaptureId,take.State,upload);
            interruptedTakes.Remove(take.CaptureId);
        }
        return null;
    }

    public (JsonElement Snapshot, FieldStatus Status) DesktopRefresh(string? viewedHeatId, string? viewedRecordingId = null)
    {
        lock (gate) return (Snapshot(), ReadFieldStatus(viewedHeatId, viewedRecordingId));
    }

    public FieldStatus ReadFieldStatus(string? viewedHeatId, string? viewedRecordingId = null, long? hostUs = null)
    {
        lock (gate)
        {
            long now = hostUs ?? Wire.NowUs();
            var active = Engine.ActiveHeat;
            var recording = viewedRecordingId == null ? null : store.NativeRecording(viewedRecordingId);
            var selected = viewedHeatId == null ? Engine.Heats.LastOrDefault(h=>!h.Deleted) : Engine.Heats.FirstOrDefault(h => h.Id == viewedHeatId);
            var viewed = recording == null ? selected : Engine.Heats.FirstOrDefault(h => h.Id == recording.HeatId);
            var captures = store.NativeCapturesFor(active?.Id, viewed?.Id, recording?.RecordingId);
            var sync = FreshStatus(nativeSync, now, SyncStatusMaxAgeUs);
            var queue = FreshStatus(nativeQueue, now, QueueStatusMaxAgeUs);
            string syncLabel = sync?.Quality switch { "ready" => "可用", "degraded" => "质量下降", "waiting" => "等待同步", _ => "未知" };
            if(sync is {Quality:"ready", PredictionUs:double bound})
                syncLabel += bound <= ObstacleTimer.Core.NativeClockPrecision.GradeAUs ? " A级 ≤1.50ms" : " B级 ≤2.50ms";
            if (sync?.RttUs is double rtt) syncLabel += $" · RTT {rtt / 1000d:0.#} ms";
            if (sync?.JitterUs is double jitter) syncLabel += $" · 抖动 {jitter / 1000d:0.#} ms";

            var capturing = active == null ? null : CaptureFor(active, null, captures, now);
            var replay = viewed == active && recording == null ? capturing : CaptureFor(viewed, recording, captures, now);
            return new(Engine.TimyOnline, !tokens.IsEmpty, Engine.OnlinePhone != null, Engine.SessionId, syncLabel, queue?.Length,
                active?.Id, active?.Name, active?.State, capturing, viewed?.Id, viewed?.Name, replay,
                active == null ? "尚无当前组" : Engine.ArmHeatBlock(active),
                selected == null ? "请选择组次" : Engine.ArmHeatBlock(selected), ReviewListFor(viewed))
            {
                LostPhone = disconnectedPhone!=null && Engine.OnlinePhone==null,
                InterruptedCapture = InterruptedStatus(now)
            };
        }
    }

    // Read under the hub gate so the status bar and recording workspace share the same definition.
    private IReadOnlyList<ReviewTodo> ReviewListFor(Heat? heat)
    {
        var todo = new List<ReviewTodo>();
        if (heat == null || heat.Deleted || heat.ReplacedByHeatId!=null || heat.Phase == HeatPhase.Qualification) return todo.AsReadOnly();
        foreach (var runner in Engine.Members(heat))
        {
            if (runner.State is RunState.Dns or RunState.Dnf or RunState.Dsq or RunState.Cancelled) continue;
            if (heat.OrderOnly)
            {
                if (!runner.IsTerminal) todo.Add(new(runner.Id, runner.Athlete.Bib, runner.Athlete.Name, "待判"));
                continue;
            }
            var (latest, adopted) = ManualReviewProgress(runner);
            string? state = latest != null && latest != adopted?.ReviewId ? "待采用"
                : latest == null && !runner.IsTerminal ? "待判" : null;
            if (state != null) todo.Add(new(runner.Id, runner.Athlete.Bib, runner.Athlete.Name, state));
        }
        return todo.AsReadOnly();
    }

    private CaptureStatus? CaptureFor(Heat? heat, NativeRecording? recording, NativeCaptureState[] captures, long now)
    {
        if (heat?.Phase == HeatPhase.Qualification || heat == null && recording == null) return null;
        string device = recording?.DeviceId ?? heat!.DeviceId;
        string session = recording?.SessionId ?? heat!.SessionId;
        var matching = captures.Where(row => row.DeviceId == device && row.SessionId == session);
        var capture = recording != null
            ? matching.FirstOrDefault(row => row.CaptureId == recording.RecordingId)
            : matching.LastOrDefault(row => row.HeatId == heat!.Id && row.State is "starting" or "recording" or "stopping")
                ?? matching.LastOrDefault(row => row.HeatId == heat!.Id);
        string? id = recording?.RecordingId ?? capture?.CaptureId;
        string state = capture?.State ?? (recording == null ? "unknown" : "saved");
        if (state is "starting" or "recording" or "stopping" && (device != Engine.OnlinePhone || session != Engine.SessionId))
            state = "unknown";
        if (heat is { StopRecordingRequested: true, RecordingSaveConfirmed: false } && state is not ("saved" or "failed"))
            state = "stop-requested";
        if (id == null) return new(null, state, null);
        var registered = recording ?? store.NativeRecording(id);
        bool sameArchive = registered is not null && registered.DeviceId == device && registered.SessionId == session;
        return new(id, state, NativeUploadView(id, device, session, state == "saved", now, sameArchive));
    }
}
