using Disclosure = ObstacleTimer.Live.LiveHost.Disclosure;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using ObstacleTimer.Core;
using ObstacleTimer.DeviceProtocol;

namespace ObstacleTimer.Desktop;

public sealed partial class TimingHub : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly Store store;
    private readonly LocalCertificates? certificates;
    private readonly ConcurrentDictionary<string, string> tokens = new();
    private readonly ConcurrentDictionary<string, PhoneSocket> sockets = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> uploadLocks = new();
    private WebApplication? server;
    private Process? bridge;
    private Task? bridgeTask;
    private CancellationTokenSource lifetime = new();
    private bool stopping;
    private long stateSequence;
    private readonly Dictionary<string, DeviceClockReading> deviceClocks = [];
    private readonly byte[] syncProofKey;
    public RaceEngine Engine { get; }
    public string PairSecret { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
    public int Port { get; }
    public int HttpsPort => Port + 1;
    public bool Simulation { get; }
    public bool DesktopPreview { get; }
    public string ComputerId { get; }
    public string DataDirectory => store.DirectoryPath;
    public string LastError { get; private set; } = "";
    public string LastDeviceLine { get; private set; } = "等待 Timy3 计时事件";
    public event Action? Changed;
    public DeviceClockReading? GetDeviceClock(TimingImpulse? start = null)
    {
        lock (gate) return deviceClocks.Values.Where(c => start == null ||
            c.DeviceId == start.DeviceId && c.ConnectionId == start.ConnectionId && c.Source == start.Source)
            .OrderByDescending(c => c.HostUs).FirstOrDefault();
    }
    public TimingHub(string directory, int port = 8765, bool simulation = false, bool desktopPreview = false)
    {
        Port = port; DesktopPreview = desktopPreview; Simulation = simulation || desktopPreview; Engine = new RaceEngine(Wire.Id());
        Engine.RigFingerprint = RigId();
        store = new Store(directory); store.Load(Engine);
        LoadNativeTransferCheckpoints();
        string identityPath = Path.Combine(directory, "usb-computer-id");
        if (!File.Exists(identityPath))
        {
            string temporary = identityPath + "." + Wire.Id();
            try
            {
                File.WriteAllText(temporary, Wire.Id());
                File.Move(temporary, identityPath);
            }
            catch (IOException) when (File.Exists(identityPath)) { }
            finally { File.Delete(temporary); }
        }
        ComputerId = File.ReadAllText(identityPath).Trim();
        if (!SafeId(ComputerId)) throw new DomainException("电脑USB连接标识损坏，请从备份恢复");
        string proofFile = Path.Combine(directory, "sync-proof.key");
        if (!File.Exists(proofFile)) File.WriteAllBytes(proofFile, RandomNumberGenerator.GetBytes(32));
        syncProofKey = File.ReadAllBytes(proofFile);
        if (syncProofKey.Length != 32) throw new DomainException("时钟验证密钥损坏，请从备份恢复 sync-proof.key；录像未删除");
        foreach(var heat in Engine.Heats)foreach(var candidate in heat.VisionEvents)candidate.OriginalReceived=store.HasEvidence(heat.RecordingId,"video",heat.Id);
        PurgeExpiredDeletedHeats();
        store.Save(Engine, "hostStarted", new { Engine.SessionId });
        purgeTimer = new System.Threading.Timer(_ => { lock (gate) PurgeExpiredDeletedHeats(); }, null, TimeSpan.FromHours(1), TimeSpan.FromHours(1));
        if (!DesktopPreview) certificates = new LocalCertificates(directory);
    }
    public static string[] Addresses() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .OrderBy(n => n.Description.Contains("Apple Mobile Device",StringComparison.OrdinalIgnoreCase) ? 0 :
            n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? 1 :
            n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)) ? 2 : 3)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses).Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
        .Select(a => a.Address.ToString()).Distinct().ToArray();
    public JsonElement Snapshot(string? deviceId = null)
    {
        lock (gate) return JsonSerializer.SerializeToElement(new
        {
            sessionId = Engine.SessionId, computerId = ComputerId, timyOnline = Engine.TimyOnline, phoneOnline = Engine.OnlinePhone,
            simulation = Simulation, lastError = LastError,
            visionDiagnostics=visionDiagnostics.Values.Where(d=>deviceId==null||Engine.GetHeat(d.HeatId).DeviceId==deviceId).ToArray(),
            activeRun = Engine.Runs.LastOrDefault(r => !r.HeatDeleted && (deviceId == null || r.DeviceId == deviceId)),
            protocol = Wire.Protocol, appVersion=Wire.AppVersion, visionModel = RaceEngine.VisionModelVersion, rigFingerprint = Engine.RigFingerprint,
            deviceClock = GetDeviceClock(),
            validationProfiles = Engine.ValidationProfiles.Select(p=>new{p.Id,p.CaptureFingerprint,p.ClockSource,p.Passes,count=p.Measurements.Count,p.BiasUs,p.P95AbsoluteUs,p.MaxAbsoluteUs}).ToArray(),
            recordingStopRequests=Engine.Heats.Where(h=>h.StopRecordingRequested&&!h.RecordingSaveConfirmed&&(deviceId==null||h.DeviceId==deviceId)).Select(h=>new{heatId=h.Id,recordingId=h.RecordingId}).ToArray(),
            currentHeat = HeatView(Engine.ActiveHeat is { } activeHeat && (deviceId == null || activeHeat.DeviceId == deviceId) ? activeHeat : Engine.Heats.LastOrDefault(h => !h.Deleted && (deviceId == null || h.DeviceId == deviceId))),
            heats = deviceId == null ? Engine.Heats.Where(h => !h.Deleted).ToArray() : [],
            runs = deviceId == null ? Engine.Runs.Where(r => !r.HeatDeleted).ToArray() : [],
            teams = deviceId == null ? Engine.Teams.ToArray() : [],
            divisions = deviceId == null ? Engine.Divisions.ToArray() : [],
            athletes = deviceId == null ? Engine.Athletes.ToArray() : [],
            hostUs = Wire.NowUs()
        }, Wire.Json);
    }
    private System.Threading.Timer? purgeTimer;
    // Soft-deleted heats are permanently purged after 30 days (rows + files).
    public void PurgeExpiredDeletedHeats()
    {
        var purged = Engine.PurgeExpiredDeletedHeats(DateTimeOffset.UtcNow);
        if (purged.Count == 0) return;
        store.PurgeHeats(purged);
        store.Save(Engine, "deletedHeatsPurged", new { heatIds = purged.Select(p => p.HeatId).ToArray() });
    }
    private T Mutate<T>(string kind, Func<T> action,Action<Microsoft.Data.Sqlite.SqliteTransaction>? extra=null)
    {
        T value;
        lock (gate) value = CommitMutation(kind, action, extra);
        Notify();
        return value;
    }

    // The caller holds gate through the SQLite commit and any rollback.
    private T CommitMutation<T>(string kind, Func<T> action, Action<Microsoft.Data.Sqlite.SqliteTransaction>? extra = null)
    {
        T value;
        var oldTeams = Engine.Teams.ToList();
        var oldDivisions = Detached(Engine.Divisions);
        var oldAthletes = Engine.Athletes.ToArray();
        var oldRuns = JsonSerializer.Serialize(Engine.Runs, Wire.Json);
        var oldHeats = JsonSerializer.Serialize(Engine.Heats, Wire.Json);
        var oldImpulses = Engine.DeviceImpulses.ToArray(); var oldBindings = Engine.BindingHistory.ToArray();
        var oldProfiles = Engine.ValidationProfiles.ToArray();
        try { value = action(); store.Save(Engine, kind, new { hostUs = Wire.NowUs() },extra); }
        catch
        {
            Engine.Teams = oldTeams;
            Engine.Divisions = oldDivisions;
            Engine.Athletes.Clear(); Engine.Athletes.AddRange(oldAthletes);
            Engine.Runs.Clear(); Engine.Runs.AddRange(JsonSerializer.Deserialize<List<RaceRun>>(oldRuns, Wire.Json)!);
            Engine.Heats.Clear(); Engine.Heats.AddRange(JsonSerializer.Deserialize<List<Heat>>(oldHeats, Wire.Json)!);
            Engine.DeviceImpulses.Clear(); Engine.DeviceImpulses.AddRange(oldImpulses);
            Engine.BindingHistory.Clear(); Engine.BindingHistory.AddRange(oldBindings);
            Engine.ValidationProfiles.Clear(); Engine.ValidationProfiles.AddRange(oldProfiles);
            throw;
        }
        Cloud?.Changed();
        return value;
    }
    private static T Detached<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.SerializeToUtf8Bytes(value, Wire.Json), Wire.Json)!;

    public Athlete AddAthlete(string bib, string name, string team, string division="") => Mutate("athleteAdded", () =>
    {
        if (Engine.Divisions.Count>0) throw new DomainException("出发名单已确认，不能单独添加选手");
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(bib)) throw new DomainException("请输入号码和姓名");
        var a = new Athlete(Wire.Id(), bib.Trim(), name.Trim(), team.Trim(),division.Trim());
        if(a.Division!="" && (RosterImport.BibPool(a.Division)=="未分组" || !a.Division[..^2].EndsWith("组")))
            throw new DomainException("请填写组别及性别，例如甲组男子");
        if (Engine.Athletes.Any(other => RosterImport.BibKey(other)==RosterImport.BibKey(a)))
            throw new DomainException(RosterImport.BibPool(a.Division)+"号码已存在");
        Engine.Athletes.Add(a); return a;
    });
    public RaceRun Prepare(string athlete) => Mutate("runPrepared", () => Engine.Prepare(athlete));
    public void Arm(string run) => Mutate("runArmed", () => { Engine.Arm(run); return true; });
    public void SetStatus(string run, RunState state, string note, int? expectedHeatVersion = null, int? expectedRunRevision = null) => Mutate("statusChanged", () => { Engine.SetStatus(run, state, note, expectedHeatVersion, expectedRunRevision);
        if (Engine.ActiveHeat is {Phase: HeatPhase.Qualification} heat && heat.RunIds.Contains(run) &&
            Engine.Divisions.FirstOrDefault(d=>d.Qualifiers.Contains(heat.Id)) is {} flight &&
            heat.Finishes.All(f=>f.Ignored)) Engine.CompleteStart(flight,heat);
        return true; });
    private void NotifyChanged()
    {
        if (Changed is not { } changed) return;
        foreach (Action observer in changed.GetInvocationList())
        {
            try { observer(); }
            catch (Exception ex) { Trace.TraceError("Timing state observer failed: {0}", ex); }
        }
    }

    private void Notify()
    {
        NotifyChanged();
        foreach (var pair in sockets) _ = SendStateAsync(pair.Key, pair.Value);
    }

    private async Task SendStateAsync(string device, PhoneSocket peer)
    {
        try
        {
            JsonElement state;
            long sequence;
            lock (gate)
            {
                state = Snapshot(device);
                sequence = ++stateSequence;
            }
            await peer.Send(Wire.Pack("state", state), lifetime.Token, sequence);
        }
        catch (Exception ex) { Trace.TraceError("Timing state delivery failed: {0}", ex); }
    }

    public void Inject(string raw)
    {
        if (!Simulation) throw new DomainException("模拟输入未启用");
        lock (gate) Engine.TimyOnline = true;
        HandleLine(raw, "simulated", "simulation-" + Engine.SessionId, Wire.NowUs(), "simulation");
    }
    private void HandleLine(string raw, string device, string connection, long hostUs, string source = "timy")
    {
        if (TimyUsbClockDecoder.TryParse(raw, out _)) { HandleDeviceClock(raw, device, connection, hostUs, source); return; }
        LastDeviceLine = raw;
        var impulse = TimyParser.Parse(raw, device, connection, hostUs, source);
        if (impulse == null) { lock (gate) store.Log("raw", new { raw, device, connection, hostUs }); NotifyChanged(); return; }
        lock (gate)
        {
            // Keep the raw signal even when a following rotation cannot be committed.
            CommitMutation("impulse", () => { Engine.OnImpulse(impulse); return true; },
                tx => store.Log("deviceImpulse", impulse, tx));
            if (Engine.Divisions.Count > 0 && impulse.Channel is "C1" or "C1M" &&
                Engine.ActiveHeat is { Phase: HeatPhase.Qualification, Finishes.Count: 1 } current &&
                current.Finishes[0].Impulse.EventId == impulse.EventId)
            {
                try { CommitMutation("qualificationRotation", () => { Engine.AutoFinish(); return true; }); }
                catch (DomainException error) { current = Engine.GetHeat(current.Id); current.Warning = error.Message; }
            }
        }
        Notify();
    }
    private void HandleDeviceClock(string raw, string device, string connection, long hostUs, string source = "timy")
    {
        if (hostUs <= 0 || !TimyUsbClockDecoder.TryParse(raw, out long deviceTimeUs)) return;
        DeviceClockReading reading;
        lock (gate)
        {
            string key = device + ":" + connection;
            if (deviceClocks.TryGetValue(key, out var old) && hostUs <= old.HostUs) return;
            reading = new DeviceClockReading(device, connection, deviceTimeUs, hostUs, raw, source, Wire.Id(), Engine.SessionId);
            deviceClocks[key] = reading;
            store.Log("deviceClock", reading, eventId: reading.Id);
        }
        // The display timer reads this immutable snapshot. No result mutation,
        // full list refresh or interpolation for clock ticks.
        foreach (var peer in sockets.Values)
            _ = peer.Send(Wire.Pack("deviceClock", new { sessionId = Engine.SessionId, reading }), lifetime.Token);
    }
    public async Task StartAsync()
    {
        if (DesktopPreview)
        {
            Engine.TimyOnline = true;
            return;
        }
        var tls = certificates ?? throw new InvalidOperationException("本机 HTTPS 证书尚未初始化");
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole().SetMinimumLevel(LogLevel.Error);
        if(!Simulation)builder.Services.AddSingleton<Microsoft.AspNetCore.Connections.IConnectionListenerFactory>(cable);
        builder.WebHost.ConfigureKestrel(options =>
        {
            if (Simulation)
            {
                // Regression hosts never need LAN access or a Windows public-network prompt.
                options.Listen(IPAddress.Loopback, Port);
                options.Listen(IPAddress.Loopback, HttpsPort, endpoint => endpoint.UseHttps(tls.Server));
            }
            else
            {
                options.Listen(cable.EndPoint, endpoint => endpoint.UseHttps(tls.Server));
                options.ListenAnyIP(Port);
                options.ListenAnyIP(HttpsPort, endpoint => endpoint.UseHttps(tls.Server));
            }
        });
        builder.Services.Configure<Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerOptions>(o => o.Limits.MaxRequestBodySize = 8 * 1024 * 1024);
        server = builder.Build(); server.UseWebSockets();
        server.Use(async (ctx,next) =>
        {
            if (IsCable(ctx))
            {
                var path = ctx.Request.Path;
                if (!ctx.Request.IsHttps || (path != "/api/ws" && !path.StartsWithSegments("/api/native")))
                { ctx.Response.StatusCode=403; return; }
            }
            await next(ctx);
        });
        string webRoot = Path.Combine(AppContext.BaseDirectory, "phone");
        if (Directory.Exists(webRoot))
        {
            var files = new PhysicalFileProvider(webRoot);
            server.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files, RequestPath = "/phone" });
            server.UseStaticFiles(new StaticFileOptions { FileProvider = files, RequestPath = "/phone",OnPrepareResponse=ctx=>{
                if(ctx.File.Name.EndsWith(".html",StringComparison.OrdinalIgnoreCase))ctx.Context.Response.Headers.CacheControl="no-store";
            } });
        }
        server.Use(async (ctx, next) =>
        {
            CancellationTokenSource? leaseRequest = null;
            try
            {
                if(ctx.Request.Path=="/live"||ctx.Request.Path=="/api/live-view/ws"||ctx.Request.Path.StartsWithSegments("/api/native-view")) { await next(ctx); return; }
                if (ctx.Request.Path != "/api/health" && ctx.Request.Path != "/api/pair" && ctx.Request.Path != "/setup" &&
                    ctx.Request.Path != "/camera-ca.cer" && ctx.Request.Path != "/camera-ca.mobileconfig" && ctx.Request.Path != "/" && ctx.Request.Path != "/favicon.ico")
                {
                    string token = ctx.Request.Headers.Authorization.ToString();
                    if (ctx.Request.Path == "/api/ws" && ctx.Request.IsHttps && string.IsNullOrEmpty(token)) token = ctx.Request.Query["access_token"].ToString();
                    if (token.StartsWith("Bearer ")) token = token[7..];
                    string device;
                    lock(gate){
                        if(!tokens.TryGetValue(token,out device!)){ctx.Response.StatusCode=401;return;}
                        if(usbTokens.TryGetValue(token,out var lease)&&
                            (!lease.Allows(Wire.NowUs(),UsbEndpoint(ctx,lease)) ||
                             !lease.AllowsPeer(Ipv4(ctx.Connection.RemoteIpAddress)!,ctx.Request.Path=="/api/ws" && ctx.WebSockets.IsWebSocketRequest)))
                        {ctx.Response.StatusCode=401;return;}
                        if(IsCable(ctx) && lease?.InterfaceId != "usbmux"){ctx.Response.StatusCode=403;return;}
                        if(lease != null)
                        {
                            ctx.Items[typeof(UsbConnectionLease)] = lease;
                            leaseRequest = lease.Link(ctx.RequestAborted);
                            ctx.RequestAborted = leaseRequest.Token;
                        }
                    }
                    ctx.Items["device"] = device;
                }
                await next(ctx);
            }
            catch (OperationCanceledException) when (leaseRequest?.IsCancellationRequested == true) { ctx.Abort(); }
            catch (DomainException ex) { ctx.Response.StatusCode = 409; await ctx.Response.WriteAsJsonAsync(new { error = ex.Message }, Wire.Json); }
            catch (JsonException) { ctx.Response.StatusCode = 400; await ctx.Response.WriteAsJsonAsync(new { error = "消息格式错误" }, Wire.Json); }
            catch (Exception ex) when (!ctx.Response.HasStarted)
            {
                LastError = ex.Message; NotifyChanged(); ctx.Response.StatusCode = 500;
                await ctx.Response.WriteAsJsonAsync(new { error = "操作未保存：" + ex.Message }, Wire.Json);
            }
            finally { leaseRequest?.Dispose(); }
        });
        server.MapGet("/api/health", () => new { name = "ObstacleTimer", protocol = Wire.Protocol, appVersion=Wire.AppVersion, databaseSchema=6, nativeApiVersion=2, sessionId = Engine.SessionId });
        server.MapGet("/", () => Results.Redirect("/setup"));
        server.MapGet("/favicon.ico", () => Results.NoContent());
        server.MapGet("/setup", (HttpContext c) => Results.Content(LocalCertificates.SetupHtml(c.Request.Host.Host, HttpsPort), "text/html; charset=utf-8"));
        server.MapGet("/camera-ca.cer", () => Results.File(tls.Root.RawData, "application/x-x509-ca-cert", "camera-ca.cer"));
        server.MapGet("/camera-ca.mobileconfig", () => Results.File(tls.AppleProfile(), "application/x-apple-aspen-config", "camera-ca.mobileconfig"));
        if (!Directory.Exists(webRoot))
            server.MapGet("/phone/{**path}", () => Results.Content("手机网页尚未构建，请使用完整安装包或先构建 web/phone。", "text/plain; charset=utf-8", statusCode: 503));
        server.MapPost("/api/pair", async (HttpContext ctx) =>
        {
            var p = await JsonSerializer.DeserializeAsync<PairRequest>(ctx.Request.Body, Wire.Json) ?? throw new DomainException("缺少配对信息");
            if (p.Secret != PairSecret || !SafeId(p.DeviceId)) { ctx.Response.StatusCode = 403; return; }
            lock (gate)
            {
                ValidatePhoneBinding(p.DeviceId);
            }
            string access = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            tokens[access] = p.DeviceId;
            NotifyChanged();
            await ctx.Response.WriteAsJsonAsync(new { token = access, sessionId = Engine.SessionId, computerId = ComputerId, protocol = Wire.Protocol, appVersion=Wire.AppVersion }, Wire.Json);
        });
        server.MapGet("/api/state", (HttpContext c) => Results.Json(Snapshot(Device(c)), Wire.Json));
        server.MapMethods("/api/ws", ["GET", "CONNECT"], ServeSocket);
        server.MapPost("/api/results", async (HttpContext ctx) =>
        {
            var finish = await JsonSerializer.DeserializeAsync<FinishSubmission>(ctx.Request.Body, Wire.Json) ?? throw new DomainException("缺少判读结果");
            if (finish.DeviceId != Device(ctx)) throw new DomainException("设备身份不匹配");
            if (!SafeId(finish.EvidenceId) || !SafeId(finish.RequestId)) throw new DomainException("无效的证据或请求标识");
            var response = Mutate("finishConfirmed", () =>
            {
                var result = Engine.Submit(finish);
                return JsonSerializer.SerializeToElement(new { accepted = true, result, run = Engine.Get(finish.RunId) }, Wire.Json);
            });
            await ctx.Response.WriteAsJsonAsync(response, Wire.Json);
        });
        server.MapMethods("/api/evidence/{id}/{kind}", ["GET", "POST"], UploadEvidence);
        MapHeatEndpoints(server);
        MapVisionEndpoints(server);
        MapLivePreview(server);
        MapNativePhone(server);
        MapHighFrameRate(server);
        MapNativeManualReview(server);
        await server.StartAsync(lifetime.Token);
        if(!Simulation)usbHelperTask=Task.Run(()=>WatchUsbPairing(lifetime.Token));
        if (Simulation) Engine.TimyOnline = true;
        else bridgeTask = Task.Run(() => WatchBridge(lifetime.Token));
    }
    private static string Device(HttpContext c) => (string)c.Items["device"]!;
    internal static bool SafeId(string? value) => value is { Length: > 0 and <= 100 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private void ValidatePhoneBinding(string device)
    {
        if (Engine.ActiveHeat is { Phase: not HeatPhase.Qualification } heat && heat.DeviceId != device)
            throw new DomainException("已有手机绑定当前组次");
        // Closed heat members and prior-session pending records retain their owner,
        // but must not reserve the finish phone for a new competition.
        if (Engine.Runs.Any(r => r.HeatId == null && r.SessionId == Engine.SessionId && !r.IsTerminal && r.DeviceId != null && r.DeviceId != device))
            throw new DomainException("已有手机绑定当前比赛");
    }

    private async Task ServeSocket(HttpContext ctx)
    {
        if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
        string device = Device(ctx);
        lock (gate)
        {
            ValidatePhoneBinding(device);
            if (Engine.OnlinePhone != null && Engine.OnlinePhone != device) throw new DomainException("只允许一台终点手机在线");
        }
        bool wired = ctx.Items.ContainsKey(typeof(UsbConnectionLease));
        using var socket = wired && !Simulation
            ? await ctx.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext { KeepAliveInterval = TimeSpan.FromMilliseconds(4) })
            : await ctx.WebSockets.AcceptWebSocketAsync();
        using var timing = wired && !Simulation ? new UsbTimingScope() : null;
        var peer = new PhoneSocket(socket,wired);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, lifetime.Token);
        using var abortOnCancel = cancel.Token.Register(peer.Abort);
        PhoneSocket? old;
        lock (gate)
        {
            ValidatePhoneBinding(device);
            if (Engine.OnlinePhone != null && Engine.OnlinePhone != device) throw new DomainException("只允许一台终点手机在线");
            Engine.OnlinePhone = device;
            nativeSync = null;
            nativeQueue = null;
            sockets.TryGetValue(device, out old);
            sockets[device] = peer;
        }
        old?.Abort();
        Notify();
        try
        {
            var buffer = new byte[16384];
            while (socket.State == WebSocketState.Open)
            {
                using var body = new MemoryStream(); WebSocketReceiveResult received; long receivedUs;
                do
                {
                    received = await socket.ReceiveAsync(buffer, cancel.Token);
                    receivedUs = Wire.NowUs();
                    if (received.MessageType == WebSocketMessageType.Close) return;
                    if (received.MessageType != WebSocketMessageType.Text || body.Length + received.Count > 65536) throw new DomainException("消息过大或类型无效");
                    body.Write(buffer, 0, received.Count);
                } while (!received.EndOfMessage);
                CheckRequestLease(ctx);
                try
                {
                    using var doc = JsonDocument.Parse(body.GetBuffer().AsMemory(0,checked((int)body.Length)));
                    string type = doc.RootElement.GetProperty("type").GetString()!;
                    var data = doc.RootElement.GetProperty("data");
                    if (type == "sync")
                    {
                        string id=data.GetProperty("id").GetString()!;long t1=data.GetProperty("t1").GetInt64();
                        string? epoch = data.TryGetProperty("clockEpoch", out var epochValue) ? epochValue.GetString() : null;
                        if (epoch != null && !SafeId(epoch)) throw new DomainException("时钟分段标识无效");
                        // Exclude time queued behind state/clock messages from the measured round trip.
                        await peer.SendSync(t3 => {
                            string proof = epoch == null ? SyncProof(device,id,t1,receivedUs,t3) :
                                NativeSyncProof(Engine.SessionId,device,epoch,id,t1,receivedUs,t3);
                            return Wire.Pack("sync",new{id,t1,t2=receivedUs,t3,sessionId=Engine.SessionId,clockEpoch=epoch,proof});
                        },cancel.Token);
                    }
                    else if (type == "recordingReady")
                    {
                        var ready = data.Deserialize<RecordingReady>(Wire.Json)!;
                        if (ready.DeviceId != device || !SafeId(ready.RecordingId)) throw new DomainException("手机或录像标识无效");
                        Mutate("recordingReady", () => { Engine.RegisterRecording(ready); return true; });
                        await peer.Send(Wire.Pack("recordingAccepted", new { ready.HeatId, ready.RecordingId }), lifetime.Token);
                    }
                    else if (type == "recordingStatus")
                        Mutate("recordingStatus", () => { Engine.RecordingUpdate(data.Deserialize<RecordingStatus>(Wire.Json)!, device); return true; });
                    else if (type == "cameraReply") ReceiveCameraReply(data, device, peer);
                    else if (type == "nativeStatus") ReceiveNativeStatus(data, device, peer, receivedUs);
                    else if(type=="visionStatus")ReceiveVisionDiagnostic(data,device);
                    else if(type=="previewSignal")await ForwardPreview(data,device);
                    else if (type == "ready")
                    {
                        var ready = data.Deserialize<PhoneReady>(Wire.Json)!;
                        if (ready.DeviceId != device) throw new DomainException("手机身份不符");
                        Mutate("phoneReady", () => { Engine.SetReady(ready); return true; });
                        await peer.Send(Wire.Pack("readyAccepted", new { ready.RunId }), lifetime.Token);
                    }
                    else if (type == "review")
                        Mutate("phoneReview", () => { Engine.MarkReview(data.GetProperty("runId").GetString()!, device); return true; });
                    else if (type == "ping") await peer.Send(Wire.Pack("pong", new { hostUs = Wire.NowUs() }), lifetime.Token);
                }
                catch (Exception ex) when (ex is DomainException or JsonException or InvalidOperationException or KeyNotFoundException)
                { await peer.Send(Wire.Pack("error", new { message = ex.Message }), lifetime.Token); }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException) { }
        finally
        {
            bool disconnected;
            lock (gate)
            {
                disconnected = sockets.TryGetValue(device, out var current) && ReferenceEquals(current, peer);
                if (disconnected)
                {
                    sockets.TryRemove(device, out _);
                    CommitMutation("phoneDisconnected", () => { Engine.PhoneDisconnected(device); return true; });
                    disconnectedPhone = device;
                    foreach (var take in NativeCaptureStates().Where(t=>t.DeviceId==device && t.SessionId==Engine.SessionId &&
                        t.State is "starting" or "recording" or "stopping" or "saved"))
                        if (take.State!="saved" || store.NativeFileReceipts(take.CaptureId).Count<RequiredNativeFiles.Length)
                            interruptedTakes[take.CaptureId]=take;
                }
            }
            if (disconnected) Notify();
        }
    }
    private async Task UploadEvidence(HttpContext ctx)
    {
        string id = ctx.Request.RouteValues["id"]?.ToString() ?? "", kind = ctx.Request.RouteValues["kind"]?.ToString() ?? "";
        string runId = ctx.Request.Query["runId"].ToString();
        if (!SafeId(id) || kind is not ("image" or "video" or "metadata" or "before" or "after" or "mask")) throw new DomainException("证据标识无效");
        string videoExtension;
        bool shared = ctx.Request.Query["heatId"].Count > 0;
        if (shared)
        {
            runId = ctx.Request.Query["heatId"].ToString();
            lock (gate)
            {
                var h = Engine.GetHeat(runId);
                if (h.DeviceId != Device(ctx)) throw new DomainException("组次未绑定该手机");
                if (kind == "video")
                {
                    if (id != h.RecordingId) throw new DomainException("原片标识与组次不符");
                    if (!Engine.Members(h).SelectMany(r => r.Reviews).Any(v => store.HasEvidence(v.Submission.EvidenceId, "image", h.Id)) &&
                        !h.VisionEvents.Any(v=>store.HasEvidence(v.Id,"image",h.Id)))
                        throw new DomainException("请先提交判读及截图，再上传整组原片");
                }
                else if (!Engine.Members(h).SelectMany(r => r.Reviews).Any(v => v.Submission.EvidenceId == id) && !h.VisionEvents.Any(v=>v.Id==id))
                    throw new DomainException("证据尚未关联本组判读");
                videoExtension = h.VideoMime == "video/webm" ? "webm" : "mp4";
            }
        }
        else lock (gate)
        {
            var run = Engine.Get(runId);
            if (run.DeviceId != Device(ctx) || !run.Revisions.Any(r => r.EvidenceId == id)) throw new DomainException("证据未关联到该手机的判读结果");
            if (kind == "video" && !store.HasEvidence(id, "image", runId)) throw new DomainException("请先上传截图");
            videoExtension = run.Revisions.Last(r => r.EvidenceId == id).VideoMime == "video/webm" ? "webm" : "mp4";
        }
        var semaphore = uploadLocks.GetOrAdd(id + kind, _ => new SemaphoreSlim(1));
        await semaphore.WaitAsync(ctx.RequestAborted);
        try
        {
            string directory = Path.Combine(DataDirectory, "evidence", runId); Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, id + (kind is "before" or "after" ? "."+kind : kind=="mask"?".mask":"") + "." + (kind == "video" ? videoExtension : kind is "image" or "before" or "after" ? "jpg" : kind=="mask" ? "png" : "json"));
            string partial = path + ".partial";
            if (ctx.Request.Method == "GET")
            {
                bool acknowledged;
                lock (gate) acknowledged = File.Exists(path) && store.HasEvidence(id, kind, runId);
                // Crash between atomic rename and SQLite registration: request a fresh POST so its
                // declared hash is checked against the existing file before acknowledging it.
                await ctx.Response.WriteAsJsonAsync(new { offset = acknowledged ? new FileInfo(path).Length : File.Exists(partial) ? new FileInfo(partial).Length : 0,
                    complete = acknowledged }, Wire.Json); return;
            }
            if (!long.TryParse(ctx.Request.Query["offset"], out long offset) ||
                !long.TryParse(ctx.Request.Query["length"], out long total) || total is < 1 or > 4_294_967_296L)
                throw new DomainException("上传长度无效");
            string hash = ctx.Request.Query["sha256"].ToString().ToLowerInvariant();
            if (hash.Length != 64 || !hash.All(Uri.IsHexDigit)) throw new DomainException("需要 SHA256 校验值");
            if (kind != "video" && total > 16 * 1024 * 1024) throw new DomainException("截图/元数据超过限制");
            if (File.Exists(path))
            {
                await using var existing = File.OpenRead(path);
                string actual = Convert.ToHexString(await SHA256.HashDataAsync(existing, ctx.RequestAborted)).ToLowerInvariant();
                if (actual != hash || existing.Length != total) throw new DomainException("证据已经存在，内容不同");
                lock (gate) { CheckRequestLease(ctx); store.AddEvidence(id, kind, runId, hash, total, path); }
                if(shared)Mutate("visionEvidenceRecovered",()=>{UpdateVisionEvidence(runId);return true;});
                await ctx.Response.WriteAsJsonAsync(new { complete = true, offset = total }, Wire.Json); return;
            }
            long current = File.Exists(partial) ? new FileInfo(partial).Length : 0;
            if (offset != current || current > total) throw new DomainException("上传位置冲突，请查询断点");
            await using (var output = new FileStream(partial, FileMode.Append, FileAccess.Write, FileShare.None, 65536, true))
            {
                try
                {
                    byte[] bytes = new byte[65536]; long written = 0; int count;
                    while ((count = await ctx.Request.Body.ReadAsync(bytes, ctx.RequestAborted)) > 0)
                    {
                        written += count;
                        if (written > 8 * 1024 * 1024 || output.Length + count > total) throw new DomainException("上传块超过限制");
                        await output.WriteAsync(bytes.AsMemory(0, count), ctx.RequestAborted);
                    }
                    await output.FlushAsync(ctx.RequestAborted);
                    CheckRequestLease(ctx);
                }
                catch { output.SetLength(current); throw; }
            }
            current = new FileInfo(partial).Length;
            if (current == total)
            {
                await using (var input = File.OpenRead(partial))
                {
                    string actual = Convert.ToHexString(await SHA256.HashDataAsync(input, ctx.RequestAborted)).ToLowerInvariant();
                    if (actual != hash) { input.Close(); File.Delete(partial); throw new DomainException("完整文件校验失败，请重新上传"); }
                }
                lock (gate)
                {
                    CheckRequestLease(ctx);
                    File.Move(partial, path);
                    store.AddEvidence(id, kind, runId, hash, total, path);
                }
                if(shared)Mutate("visionEvidenceReceived",()=>{UpdateVisionEvidence(runId);return true;});
                Notify();
            }
            await ctx.Response.WriteAsJsonAsync(new { offset = current, complete = current == total }, Wire.Json);
        }
        finally { semaphore.Release(); }
    }
    private async Task WatchBridge(CancellationToken cancel)
    {
        string executable = Path.Combine(AppContext.BaseDirectory, "bridge", "ObstacleTimer.TimyBridge.exe");
        while (!cancel.IsCancellationRequested)
        {
            try
            {
                if (!File.Exists(executable)) { LastError = "未找到 USB 接收进程，请使用完整安装包或运行构建脚本"; Notify(); return; }
                bridge = new Process { StartInfo = new ProcessStartInfo(executable)
                    { Arguments = "--parent-pid " + Environment.ProcessId, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8 } };
                bridge.Start(); _ = bridge.StandardError.ReadToEndAsync(cancel);
                while (!bridge.HasExited && !cancel.IsCancellationRequested)
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                    deadline.CancelAfter(TimeSpan.FromSeconds(5));
                    string? line;
                    try { line = await bridge.StandardOutput.ReadLineAsync(deadline.Token); }
                    catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
                    {
                        LastError = "USB 接收进程超过 5 秒无响应，正在重启接收";
                        bridge.Kill(true); break;
                    }
                    if (line == null) break;
                    try
                    {
                        using var doc = JsonDocument.Parse(line); var root = doc.RootElement;
                        var type = root.GetProperty("type").GetString(); var data = root.GetProperty("data");
                        if (type == "line") HandleLine(data.GetProperty("raw").GetString()!, data.GetProperty("deviceId").GetString()!,
                            data.GetProperty("connectionId").GetString()!, data.GetProperty("hostUs").GetInt64());
                        else if (type == "deviceClock") HandleDeviceClock(data.GetProperty("raw").GetString()!, data.GetProperty("deviceId").GetString()!,
                            data.GetProperty("connectionId").GetString()!, data.GetProperty("hostUs").GetInt64());
                        else if (type is "connected" or "disconnected" or "status" or "bridgeReady" or "heartbeat")
                        {
                            bool online = data.GetProperty("count").GetInt32() > 0;
                            lock (gate)
                            {
                                if (!online) deviceClocks.Clear();
                                if (online) Engine.TimyOnline = true;
                                else if (Engine.TimyOnline)
                                {
                                    Engine.DeviceUnavailable(); store.Save(Engine, "deviceDisconnected", new { hostUs = Wire.NowUs() });
                                }
                                if (!online && Engine.Active?.State == RunState.Armed) Engine.Active.State = RunState.Ready;
                            }
                            NotifyChanged();
                        }
                        else if (type == "error") { LastError = data.GetProperty("message").GetString()!; Notify(); }
                    }
                    catch (Exception ex) { LastError = ex.Message; NotifyChanged(); }
                }
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { return; }
            catch (Exception ex) { LastError = "USB 接收：" + ex.Message; }
            finally
            {
                lock (gate) { deviceClocks.Clear(); Engine.DeviceUnavailable(); }
                Notify();
                try { if (bridge is { HasExited: false }) bridge.Kill(true); } catch (InvalidOperationException) { }
                bridge?.Dispose(); bridge = null;
            }
            try { await Task.Delay(3000, cancel); } catch (OperationCanceledException) { return; }
        }
    }
    public void ExportCsv(string path)
    {
        static string Cell(string? s) => "\"" + (s ?? "").Replace("\"", "\"\"") + "\"";
        List<string> rows;
        lock (gate)
        {
            rows = new List<string> { "组次,组内名次,场次,号码,姓名,队伍,状态,原始微秒,显示秒,精度微秒,舍入,版本,计时质量,终点事件,判读版本,备注,视频事件,视频候选微秒,备份微秒,视频减备份微秒,采用来源,视频核验状态,验证配置,候选来源,原片帧微秒,文件核验状态,人工估算原始微秒,人工估算显示秒,撞线设备时刻估算,人工复核状态,校正前撞线设备微秒,试验固定校正微秒,人工判读标识,原片标识,固定基准标识,固定基准版本,基准原片PTS微秒,基准电计微秒,采用判读标识,待确认新判读" };
            foreach (var r in Engine.Runs.Where(r => !r.HeatDeleted)) {
                var sourceHeat=r.HeatId==null ? null : Engine.GetHeat(r.HeatId);
                bool mixed=sourceHeat?.Mixed!=null;
                var native=LatestNativeReview(r.Id);var adopted=r.Revisions.LastOrDefault()?.ManualVideo;
                rows.Add(string.Join(',', new[] { Cell(sourceHeat == null ? "旧版记录" : sourceHeat.Name + (sourceHeat.ReplacedByHeatId!=null ? "（重跑前）" : "")), sourceHeat?.ReplacedByHeatId!=null ? "" : RaceEngine.RankOf(r, Engine.Runs.Where(member => member.HeatId == r.HeatId))?.ToString() ?? "", Cell(r.Id), Cell(r.Athlete.Bib), Cell(r.Athlete.Name), Cell(r.Athlete.Team), Cell(r.State.ToString()),
                    r.ElapsedUs?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "", mixed && r.ElapsedUs is long raw ? MixedRace.Seconds(raw) : r.ElapsedUs.HasValue ? r.Profile?.Format(r.ElapsedUs.Value) ?? (r.ElapsedUs.Value / 1_000_000d).ToString("F2", System.Globalization.CultureInfo.InvariantCulture) : "",
                    r.Profile?.UnitUs.ToString() ?? "", r.Profile?.Rounding.ToString() ?? "", r.Revision.ToString(), Cell(r.Quality), Cell(r.FinishEventId), (r.Reviews.Count+NativeReviewCount(r.Id)).ToString(), Cell(r.Revisions.LastOrDefault()?.Note), Cell(r.VisionEventId), Engine.VisionEvents.FirstOrDefault(v=>v.Id==r.VisionEventId)?.EstimatedElapsedUs?.ToString()??"", r.BackupElapsedUs?.ToString()??"", (Engine.VisionEvents.FirstOrDefault(v=>v.Id==r.VisionEventId)?.EstimatedElapsedUs-r.BackupElapsedUs)?.ToString()??"",Cell(r.OfficialSource),Cell(r.VisionStatus),Cell(Engine.VisionEvents.FirstOrDefault(v=>v.Id==r.VisionEventId)?.ValidationId),Cell(Engine.VisionEvents.FirstOrDefault(v=>v.Id==r.VisionEventId)?.Submission.Origin),Engine.VisionEvents.FirstOrDefault(v=>v.Id==r.VisionEventId)?.Submission.OriginalFramePtsUs?.ToString()??"",Cell(Engine.VisionEvents.FirstOrDefault(v=>v.Id==r.VisionEventId)?.FileVerificationState), native?.ElapsedUs?.ToString()??r.Reviews.LastOrDefault()?.Timing?.ElapsedUs?.ToString()??"", (native?.ElapsedUs??r.Reviews.LastOrDefault()?.Timing?.ElapsedUs) is {} manual ? mixed ? MixedRace.Seconds(manual) : r.Profile?.Format(manual)??(manual/1_000_000m).ToString("F2",System.Globalization.CultureInfo.InvariantCulture):"", (native?.DeviceUs??r.Reviews.LastOrDefault()?.Timing?.FinishDeviceTimeUs) is {} finish ? LiveRaceClock.FormatDeviceTime(finish):"", Cell(native?.Reason??r.Reviews.LastOrDefault()?.Timing?.Quality), r.Reviews.LastOrDefault()?.Timing?.UncorrectedFinishDeviceTimeUs?.ToString()??"", r.Reviews.LastOrDefault()?.Timing?.DelayCorrectionUs.ToString()??"",Cell(native?.RequestId),Cell(native?.RecordingId),Cell(native?.ZeroId),native?.ZeroVersion?.ToString()??"",native?.ZeroPtsUs?.ToString()??"",native?.ZeroDeviceUs?.ToString()??"",Cell(adopted?.ReviewId),Cell(adopted!=null&&native?.RequestId!=adopted.ReviewId?"有新判读待确认":"") }));
            }
        }
        File.WriteAllLines(path, rows, new UTF8Encoding(true));
    }
    private Task<ObstacleTimer.Live.LiveHost>? board;
    public ObstacleTimer.Live.CloudPublisher? Cloud {get;private set;}
    private ObstacleTimer.Live.Publication? publication;
    public ObstacleTimer.Live.Publication Publication => publication ??= new(DataDirectory);
    public async Task StartCloud(string key,bool? names=null)
    {
        if(Simulation)throw new InvalidOperationException("模拟模式仅供本机预览");
        var local=await ResultsUrl();
        lock(gate)
        {
            if(stopping)throw new InvalidOperationException("赛事正在关闭");
            if(Cloud!=null)return;
            var host=board!.Result;
            var previous=host.PublicFields;
            host.PublicFields=(names??Publication.ShowTeams) ? Disclosure.NamesAndTeams :
                names==null && Publication.ShowNames ? Disclosure.Names : Disclosure.Numbers;
            try { Cloud=new(local,key,publication:Publication,showNames:names); }
            catch { host.PublicFields=previous; throw; }
        }
    }
    public void ShowCloudNames(bool value)
    {
        lock(gate)
        {
            if(stopping || Cloud==null)throw new InvalidOperationException("同步未开启");
            Publication.SetShowNames(value);
            board!.Result.PublicFields=value ? Disclosure.NamesAndTeams : Disclosure.Numbers;
            Cloud.Retry();
        }
    }
    public Task StopCloud()
    {
        Publication.SetEnabled(false);
        if(board?.IsCompletedSuccessfully==true)board.Result.PublicFields=Disclosure.Numbers;
        return DisconnectCloud();
    }
    private async Task DisconnectCloud()
    {
        ObstacleTimer.Live.CloudPublisher? old;
        lock(gate){old=Cloud;Cloud=null;}
        if(old!=null)await old.DisposeAsync();
    }
    public async Task<string> ResultsUrl()
    {
        Task<ObstacleTimer.Live.LiveHost> opening;
        lock(gate)
        {
            if (stopping) throw new InvalidOperationException("赛事正在关闭");
            if (board == null || board.IsFaulted || board.IsCanceled)
                board = Task.Run(() => ObstacleTimer.Live.LiveHost.Start(DataDirectory));
            opening = board;
        }
        return (await opening).Url;
    }
    public async ValueTask DisposeAsync()
    {
        if (stopping) return; stopping = true; lifetime.Cancel();
        foreach (var p in sockets.Values) p.Abort();
        Interlocked.Exchange(ref liveViewer,null)?.Peer.Abort();
        try { if (bridge is { HasExited: false }) bridge.Kill(true); } catch (InvalidOperationException) { }
        if (server != null) { await server.StopAsync(); await server.DisposeAsync(); }
        if (bridgeTask != null) await bridgeTask;
        try{usbHelper?.StandardInput.Close();if(usbHelper is {HasExited:false})usbHelper.Kill(true);}catch(InvalidOperationException){}
        if(usbHelperTask!=null){try{await usbHelperTask;}catch(OperationCanceledException){}}
        await DisconnectCloud();
        if (board != null)
        {
            try { await (await board).DisposeAsync(); }
            catch (Exception ex) { Debug.WriteLine(ex); }
        }
        purgeTimer?.Dispose();
        store.Dispose(); certificates?.Dispose(); lifetime.Dispose();
    }
    private sealed record PairRequest(string Secret, string DeviceId);
    private sealed class PhoneSocket(WebSocket socket,bool usb=false)
    {
        public bool IsUsb { get; }=usb;
        private readonly SemaphoreSlim sendGate = new(1);
        public void Abort() => socket.Abort();
        private long lastStateSequence;
        public Task Send(string message, CancellationToken cancel, long? sequence = null) =>
            SendCore(message, null, cancel, sequence);
        public Task SendSync(Func<long,string> reply, CancellationToken cancel) =>
            SendCore(null, reply, cancel, null);
        private async Task SendCore(string? message, Func<long,string>? reply, CancellationToken cancel, long? sequence)
        {
            try
            {
                await sendGate.WaitAsync(cancel);
                try
                {
                    if (sequence is long next)
                    {
                        if (next <= lastStateSequence) return;
                        lastStateSequence = next;
                    }
                    if (socket.State == WebSocketState.Open)
                        await socket.SendAsync(Encoding.UTF8.GetBytes(reply == null ? message! : reply(Wire.NowUs())), WebSocketMessageType.Text, true, cancel);
                }
                finally { sendGate.Release(); }
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException) { }
        }
    }
}
