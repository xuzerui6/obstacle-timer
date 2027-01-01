using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public sealed partial class TimingHub
{
    public sealed record NativeRecording(string RecordingId,string DeviceId,string SessionId,string? HeatId,string CreatedUtc,string? ComputerId=null);
    private sealed record NativeFileSpec(long Length,string Sha256);
    private sealed record NativePreview(byte[] Bytes,string DeviceId,string SessionId,long HostUs,long ClientUs);
    private NativePreview? nativePreview;
    private string NativeRoot => store.RecordingDirectory;
    private static async Task NativeJsonFile(string path,object data,CancellationToken cancel)
    {
        string temporary=path+".writing-"+Wire.Id();
        try
        {
            await File.WriteAllTextAsync(temporary,JsonSerializer.Serialize(data,Wire.Json),cancel);
            cancel.ThrowIfCancellationRequested();
            File.Move(temporary,path);
        }
        finally { File.Delete(temporary); }
    }
    private static bool NativeKind(string kind) => kind is "video" or "frames" or "alignment" or "cadence" or "session" ||
        (kind.StartsWith("review-")||kind.StartsWith("image-")) && kind.Length<70 && SafeId(kind);
    private string NativeFolder(string id)
    {
        if(!SafeId(id))throw new DomainException("录像标识无效");
        return Path.Combine(NativeRoot,id);
    }
    private static string NativeFile(string folder,string kind) => Path.Combine(folder,kind+(kind=="video"?".mp4":kind.StartsWith("image-")?".jpg":".json"));
    private NativeRecording ReadNative(string id, string? owner = null)
    {
        if (!SafeId(id)) throw new DomainException("录像标识无效");
        lock (gate)
        {
            var item = store.NativeRecording(id) ?? throw new DomainException("原片尚未登记或清单待处理");
            if (owner != null && owner != item.DeviceId) throw new DomainException("录像不属于当前手机");
            return item;
        }
    }
    private static bool NativeViewer(HttpContext c) => LocalViewer(c,false)&&
        c.Request.Headers["Sec-Fetch-Site"].ToString()!="cross-site"&&
        (string.IsNullOrEmpty(c.Request.Headers.Origin)||c.Request.Headers.Origin==$"{c.Request.Scheme}://{c.Request.Host}");
    private object NativeTransport(HttpContext c)
    {
        if(CableLease(c) is {} cableLease)
        {
            long last=Interlocked.Read(ref cableLease.LastCableProbe);
            return new{kind="usb-direct",label=last>0&&Wire.NowUs()-last<2_000_000 ? "USB直连 · 独立对时" : "USB直连",
                localAddress="127.0.0.1",interfaceDescription="Apple USB"};
        }
        var address=c.Connection.LocalIpAddress;
        if(address?.IsIPv4MappedToIPv6==true)address=address.MapToIPv4();
        var nic=NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n=>n.GetIPProperties().UnicastAddresses.Any(a=>a.Address.Equals(address)));
        string description=nic?.Description??"未知接口";
        bool usb=description.Contains("Apple Mobile Device Ethernet",StringComparison.OrdinalIgnoreCase);
        return new{kind=usb?"usb-ethernet":nic?.NetworkInterfaceType==NetworkInterfaceType.Wireless80211?"wifi":"other",
            label=usb?"USB有线（Apple设备以太网）":nic?.NetworkInterfaceType==NetworkInterfaceType.Wireless80211?"Wi-Fi":"本机网络接口未确认",
            localAddress=address?.ToString(),interfaceDescription=description};
    }
    internal volatile bool LocalRecordingOnly;
    private void MapNativePhone(WebApplication app)
    {
        MapNativeLifecycle(app);
        app.MapGet("/api/native/session",(HttpContext c)=>Results.Json(new{protocol=1,nativeApiVersion=2,appVersion=Wire.AppVersion,features=new[]{"capture-state-v1","fixed-zero-pts-v1","manual-video-adoption-v1","native-status-v1","native-auto-sync-v1",NativeClockPrecision.LegacyVersion,NativeClockPrecision.FixedVersion,NativeClockPrecision.LocalVersion,NativeClockPrecision.Version,"usb-clock-v1"},sessionId=Engine.SessionId,computerId=ComputerId,
            stopRequests=NativeStopRequests(Device(c)),transport=NativeTransport(c),previewWanted=!LocalRecordingOnly && (liveViewer?.PhoneId==Device(c)||hfrViewer!=null)},Wire.Json));
        app.MapPost("/api/native/preview",async(HttpContext c)=>{
            string device=Device(c),session=c.Request.Query["sessionId"].ToString();
            if(session!=Engine.SessionId||device!=Engine.OnlinePhone)throw new DomainException("预览会话已失效");
            if(!long.TryParse(c.Request.Query["clientUs"],out long clientUs)||clientUs<=0)throw new DomainException("预览帧时刻无效");
            if(c.Request.ContentLength is not (>0 and <=524288)){c.Response.StatusCode=413;return;}
            using var bytes=new MemoryStream();await c.Request.Body.CopyToAsync(bytes,c.RequestAborted);
            var data=bytes.ToArray();
            if(data.Length<4||data.Length>524288||data[0]!=255||data[1]!=216||data[^2]!=255||data[^1]!=217)throw new DomainException("预览不是完整JPEG");
            var old=Volatile.Read(ref nativePreview);
            if(old==null||old.DeviceId!=device||old.SessionId!=session||clientUs>old.ClientUs)
                Volatile.Write(ref nativePreview,new(data,device,session,Wire.NowUs(),clientUs));
            await c.Response.WriteAsJsonAsync(new{accepted=true},Wire.Json);
        });
        app.MapGet("/api/native-view/preview",(HttpContext c)=>{
            if(!NativeViewer(c))return Results.StatusCode(403);
            c.Response.Headers.CacheControl="no-store";
            var frame=Volatile.Read(ref nativePreview);
            if(frame==null||frame.DeviceId!=Engine.OnlinePhone||frame.SessionId!=Engine.SessionId||Wire.NowUs()-frame.HostUs>2_000_000)return Results.NoContent();
            return Results.Bytes(frame.Bytes,"image/jpeg");
        });
        app.MapPost("/api/native/recordings",async(HttpContext c)=>{
            var item=await JsonSerializer.DeserializeAsync<NativeRecording>(c.Request.Body,Wire.Json,c.RequestAborted)??throw new DomainException("缺少原片登记");
            if(item.DeviceId!=Device(c)||!Store.ValidNativeManifest(item,item.RecordingId))throw new DomainException("录像身份或时间无效");
            lock (gate)
            {
                if (item.ComputerId != null && item.ComputerId != ComputerId)
                    throw new DomainException("原片属于另一台电脑");
                if (item.HeatId is { } heatId)
                {
                    var heat = Engine.GetHeat(heatId);
                    if (heat.DeviceId != item.DeviceId || heat.SessionId != item.SessionId)
                        throw new DomainException("录像不属于该组次/原会话");
                }
                else if (!store.HostedSession(item.SessionId))
                    throw new DomainException("未关联原片不属于本电脑的历史会话");
            }
            string folder=NativeFolder(item.RecordingId);var semaphore=uploadLocks.GetOrAdd("native-manifest-"+item.RecordingId,_=>new(1));
            await semaphore.WaitAsync(c.RequestAborted);
            try
            {
                CheckRequestLease(c);
                Directory.CreateDirectory(folder);
                string file = Path.Combine(folder, "manifest.json");
                string temporary = file + ".writing-" + Wire.Id();
                try
                {
                    if (!File.Exists(file))
                        await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(item, Wire.Json), c.RequestAborted);
                    lock (gate)
                    {
                        CheckRequestLease(c);
                        if (File.Exists(file))
                        {
                            var existing = Store.ReadNativeManifest(file);
                            if (existing != item && existing != (item with { ComputerId = null }))
                                throw new DomainException("录像标识已登记为其他内容，原记录保留");
                            store.IndexRecording(existing);
                        }
                        else
                        {
                            File.Move(temporary, file);
                            store.Log("nativeRecordingRegistered", item);
                            store.IndexRecording(item);
                        }
                    }
                }
                finally { File.Delete(temporary); }
            }
            finally { semaphore.Release(); }
            await c.Response.WriteAsJsonAsync(new{accepted=true},Wire.Json);
        });
        app.MapMethods("/api/native/recordings/{id}/{kind}",["GET","POST"],UploadNativeFile);
        app.MapGet("/api/native-view/manifest-issues", (HttpContext c) =>
        {
            if (!NativeViewer(c)) return Results.StatusCode(403);
            lock (gate) return Results.Json(store.NativeManifestIssues(), Wire.Json);
        });
        app.MapGet("/api/native-view/recordings",(HttpContext c)=>{
            if(!NativeViewer(c))return Results.StatusCode(403);
            int limit = int.TryParse(c.Request.Query["limit"], out var wanted) ? Math.Clamp(wanted, 1, 10000) : 1000;
            string? heat = string.IsNullOrEmpty(c.Request.Query["heatId"]) ? null : c.Request.Query["heatId"].ToString();
            if (c.Request.Query["reviewLibrary"] == "1") return ReplayLibrary(heat, limit);
            lock (gate)
            {
                var rows = store.NativeRecordings(heat, limit).Select(item =>
                {
                    string name = Engine.Heats.FirstOrDefault(h => h.Id == item.HeatId)?.Name ?? "未关联组次";
                    var upload = NativeUploadView(item.RecordingId, item.DeviceId, item.SessionId);
                    bool video = upload.ConfirmedFiles.Contains("video");
                    return new { item.RecordingId, item.CreatedUtc, item.HeatId, name, videoComplete = video,
                        timeEvidenceComplete = upload.ConfirmedFiles.Contains("frames") && upload.ConfirmedFiles.Contains("alignment"),
                        url = video ? $"/api/native-view/recordings/{item.RecordingId}/video" : null, upload };
                }).ToArray();
                return Results.Json(rows, Wire.Json);
            }
        });
        app.MapGet("/api/native-view/recordings/{id}/video",(string id,HttpContext c)=>{
            if(!NativeViewer(c))return Results.StatusCode(403);
            _=ReadNative(id);bool complete;lock(gate)complete=store.HasEvidence("native-"+id,"video",id);
            return complete?Results.File(NativeFile(NativeFolder(id),"video"),"video/mp4",enableRangeProcessing:true):Results.StatusCode(409);
        });
        app.MapGet("/api/native-view/recordings/{id}/timing",(string id,HttpContext c)=>{
            if(!NativeViewer(c))return Results.StatusCode(403);
            var item=ReadNative(id);
            lock(gate)if(!store.HasEvidence("native-"+id,"frames",id))return Results.StatusCode(409);
            var clock=ReadNativeClock(id);bool hasAlignment;lock(gate)hasAlignment=store.HasEvidence("native-"+id,"alignment",id);
            c.Response.Headers.CacheControl="no-store";
            JsonElement? alignment=null;
            lock(gate)if(hasAlignment)
            {
                // Match zero verification. Only fill a missing start for the linked heat.
                var heat=Engine.Heats.FirstOrDefault(h=>h.Id==item.HeatId && !h.Deleted);
                alignment=AlignmentWithStart(clock.Index.Alignment,heat?.Start);
            }
            return Results.Json(new{frames=clock.Index.Frames,alignment,evidenceHash=clock.EvidenceHash},Wire.Json);
        });
    }
    private async Task UploadNativeFile(HttpContext c)
    {
        string id=c.Request.RouteValues["id"]?.ToString()??"",kind=c.Request.RouteValues["kind"]?.ToString()??"";
        if(!NativeKind(kind))throw new DomainException("不支持的原片文件类型");
        _=ReadNative(id,Device(c));string folder=NativeFolder(id),file=NativeFile(folder,kind),partial=file+".part",specFile=file+".upload.json";
        var semaphore=uploadLocks.GetOrAdd("native-file-"+id+"-"+kind,_=>new(1));await semaphore.WaitAsync(c.RequestAborted);
        bool completedNow = false;
        try
        {
            NativeFileSpec? spec = File.Exists(specFile)
                ? JsonSerializer.Deserialize<NativeFileSpec>(await File.ReadAllTextAsync(specFile, c.RequestAborted), Wire.Json)
                : null;
            long receiptLength;
            string receiptHash;
            lock (gate)
            {
                receiptLength = store.EvidenceLength("native-" + id, kind, id);
                receiptHash = receiptLength > 0 ? store.EvidenceHash("native-" + id, kind, id) : "";
            }
            bool complete = receiptLength > 0;
            if (complete)
            {
                if (NativeLength(file) != receiptLength) throw new DomainException("电脑已确认的文件缺失或长度改变，请核对原片");
                spec ??= new NativeFileSpec(receiptLength, receiptHash);
            }

            bool checkpoint = HttpMethods.IsGet(c.Request.Method);
            long offset = 0;
            NativeFileSpec? requested = null;
            if (!checkpoint)
            {
                if (!long.TryParse(c.Request.Query["length"], out long requestedLength) || requestedLength <= 0 || requestedLength > 40L * 1024 * 1024 * 1024 ||
                    !long.TryParse(c.Request.Query["offset"], out offset) || offset < 0 || offset > requestedLength ||
                    c.Request.ContentLength is not (>0 and <=1048576))
                    throw new DomainException("原片分片大小或偏移无效");
                string hash = c.Request.Query["sha256"].ToString();
                if (hash.Length != 64 || !hash.All(char.IsAsciiHexDigit)) throw new DomainException("缺少原片校验值");
                requested = new NativeFileSpec(requestedLength, hash.ToLowerInvariant());
                if (spec != null && spec != requested) throw new DomainException("原片版本/校验冲突，本机和电脑文件均保留");
            }

            if (!complete && spec != null && (File.Exists(file) || NativeLength(partial) == spec.Length))
            {
                if (!await ConfirmNativeFile(id, kind, file, partial, spec, c)) return;
                complete = completedNow = true;
            }
            if (checkpoint)
            {
                await c.Response.WriteAsJsonAsync(new
                {
                    complete, offset = complete ? spec!.Length : NativeLength(partial), length = spec?.Length, sha256 = spec?.Sha256
                }, Wire.Json);
                return;
            }
            if (complete)
            {
                await c.Response.WriteAsJsonAsync(new { complete = true, offset = spec!.Length }, Wire.Json);
                return;
            }

            // A non-checkpoint request was validated before entering the write path.
            long length = requested!.Length;
            if(spec==null)await NativeJsonFile(specFile,requested!,c.RequestAborted);
            NoteNativeTransfer(id, kind, false);
            long current=NativeLength(partial);
            if(current!=offset)throw new DomainException("分片偏移已改变，请重新读取断点");
            if(current+c.Request.ContentLength>length)throw new DomainException("分片超出原片长度");
            await using(var output=new FileStream(partial,FileMode.Append,FileAccess.Write,FileShare.None,65536,true)){
                var bytes=new byte[65536];int count;long read=0;
                try{while((count=await c.Request.Body.ReadAsync(bytes,c.RequestAborted))>0){read+=count;if(read>c.Request.ContentLength)throw new DomainException("分片超长");await output.WriteAsync(bytes.AsMemory(0,count),c.RequestAborted);}await output.FlushAsync(c.RequestAborted);CheckRequestLease(c);}
                catch{output.SetLength(current);throw;}
                if(read!=c.Request.ContentLength){output.SetLength(current);throw new DomainException("分片传输中断");}
            }
            current=new FileInfo(partial).Length;
            if (current == length)
            {
                NoteNativeTransfer(id, kind, true);
                if (!await ConfirmNativeFile(id, kind, file, partial, requested!, c)) return;
                completedNow = true;
            }
            await c.Response.WriteAsJsonAsync(new { complete = completedNow, offset = current }, Wire.Json);
        }
        finally
        {
            semaphore.Release();
            if (completedNow) NotifyChanged();
        }
    }
    private static long NativeLength(string path) => new FileInfo(path) is { Exists: true } file ? file.Length : 0;

    // Both a checkpoint query and the last POST can finish a previous attempt.
    // The per-file semaphore covers verification, rename and receipt recording.
    private async Task<bool> ConfirmNativeFile(string id, string kind, string file, string partial,
        NativeFileSpec spec, HttpContext context)
    {
        bool renamed = File.Exists(file);
        string candidate = renamed ? file : partial;
        if (NativeLength(candidate) != spec.Length)
            throw new DomainException("电脑已有不同长度原片，拒绝覆盖");

        NoteNativeTransfer(id, kind, true);
        string actual;
        await using (var input = File.OpenRead(candidate))
            actual = Convert.ToHexString(await SHA256.HashDataAsync(input, context.RequestAborted)).ToLowerInvariant();

        CheckRequestLease(context);
        if (actual != spec.Sha256)
        {
            if (renamed) throw new DomainException("电脑已有不同原片，拒绝覆盖");
            File.Move(partial, partial + ".corrupt-" + Wire.Id());
            NoteNativeTransfer(id, kind, false);
            context.Response.StatusCode = 422;
            await context.Response.WriteAsJsonAsync(new { error = "原片校验失败，损坏分片另存，需重传", offset = 0 }, Wire.Json);
            return false;
        }

        lock (gate)
        {
            CheckRequestLease(context);
            if (!renamed) File.Move(partial, file);
            store.ConfirmNativeFile(id, kind, spec.Sha256, spec.Length, file);
        }
        return true;
    }

    private NativeCaptureEvidence? ReadNativeFingerprint(string id)
    {
        long length = store.EvidenceLength("native-" + id, "session", id);
        if (length is <= 0 or > 8 * 1024 * 1024) return null;
        string hash = store.EvidenceHash("native-" + id, "session", id);
        try
        {
            using var input = File.OpenRead(NativeFile(NativeFolder(id), "session"));
            if (input.Length != length) return null;
            var bytes = new byte[(int)length];
            input.ReadExactly(bytes);
            if (input.ReadByte() != -1 || !Convert.ToHexString(SHA256.HashData(bytes)).Equals(hash, StringComparison.OrdinalIgnoreCase))
                return null;
            using var session = JsonDocument.Parse(bytes);
            return new(hash, session.RootElement.ValueKind == JsonValueKind.Object &&
                session.RootElement.TryGetProperty("captureFingerprint", out var config) ?
                    config.Deserialize<NativeCaptureFingerprint>(Wire.Json) : null);
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    private static readonly string[] RequiredNativeFiles = ["video", "frames", "alignment", "cadence", "session"];
    private readonly Dictionary<(string RecordingId, string Kind), bool> nativeTransfers = [];

    private void NoteNativeTransfer(string id, string kind, bool received)
    {
        if (!RequiredNativeFiles.Contains(kind)) return;
        lock (gate) nativeTransfers[(id, kind)] = received;
    }

    private void LoadNativeTransferCheckpoints()
    {
        foreach (var recording in store.NativeRecordings(limit: int.MaxValue, includeDeleted: true))
        foreach (var kind in RequiredNativeFiles)
        {
            string path = NativeFile(NativeFolder(recording.RecordingId), kind);
            try
            {
                string specPath = path + ".upload.json";
                if (!File.Exists(specPath)) continue;
                var spec = JsonSerializer.Deserialize<NativeFileSpec>(File.ReadAllText(specPath), Wire.Json);
                if (spec is { Length: > 0 })
                    NoteNativeTransfer(recording.RecordingId, kind,
                        NativeLength(path) == spec.Length || NativeLength(path + ".part") == spec.Length);
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.TraceWarning("Native upload checkpoint {0}: {1}", path, ex.Message);
            }
        }
    }

}
