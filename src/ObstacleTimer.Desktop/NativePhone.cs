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
    public sealed record NativeRecording(string RecordingId,string DeviceId,string SessionId,string? HeatId,string CreatedUtc);
    private sealed record NativeFileSpec(long Length,string Sha256);
    private sealed record NativePreview(byte[] Bytes,string DeviceId,string SessionId,long HostUs,long ClientUs);
    private NativePreview? nativePreview;
    private string NativeRoot => Path.Combine(DataDirectory,"native-recordings");
    private static async Task NativeJsonFile(string path,object data,CancellationToken cancel)
    {
        string temporary=path+".writing-"+Wire.Id();
        await File.WriteAllTextAsync(temporary,JsonSerializer.Serialize(data,Wire.Json),cancel);
        File.Move(temporary,path);
    }
    private static bool NativeKind(string kind) => kind is "video" or "frames" or "alignment" or "cadence" or "session" ||
        (kind.StartsWith("review-")||kind.StartsWith("image-")) && kind.Length<70 && SafeId(kind);
    private string NativeFolder(string id)
    {
        if(!SafeId(id))throw new DomainException("录像标识无效");
        return Path.Combine(NativeRoot,id);
    }
    private static string NativeFile(string folder,string kind) => Path.Combine(folder,kind+(kind=="video"?".mp4":kind.StartsWith("image-")?".jpg":".json"));
    private NativeRecording ReadNative(string id,string? owner=null,bool effective=true)
    {
        string file=Path.Combine(NativeFolder(id),"manifest.json");
        if(!File.Exists(file))throw new DomainException("原片尚未登记");
        var item=JsonSerializer.Deserialize<NativeRecording>(File.ReadAllText(file),Wire.Json)??throw new DomainException("原片登记损坏");
        if(owner!=null&&owner!=item.DeviceId)throw new DomainException("录像不属于当前手机");
        if(effective&&item.HeatId==null){lock(gate)if(store.NativeLink<NativeRecordingLink>(id) is {} link)item=item with{HeatId=link.HeatId};}
        return item;
    }
    private static bool NativeViewer(HttpContext c) => LocalViewer(c,false)&&
        c.Request.Headers["Sec-Fetch-Site"].ToString()!="cross-site"&&
        (string.IsNullOrEmpty(c.Request.Headers.Origin)||c.Request.Headers.Origin==$"{c.Request.Scheme}://{c.Request.Host}");
    private object NativeTransport(HttpContext c)
    {
        var address=c.Connection.LocalIpAddress;
        if(address?.IsIPv4MappedToIPv6==true)address=address.MapToIPv4();
        var nic=NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n=>n.GetIPProperties().UnicastAddresses.Any(a=>a.Address.Equals(address)));
        string description=nic?.Description??"未知接口";
        bool usb=description.Contains("Apple Mobile Device Ethernet",StringComparison.OrdinalIgnoreCase);
        return new{kind=usb?"usb-ethernet":nic?.NetworkInterfaceType==NetworkInterfaceType.Wireless80211?"wifi":"other",
            label=usb?"USB有线（Apple设备以太网）":nic?.NetworkInterfaceType==NetworkInterfaceType.Wireless80211?"Wi-Fi":"本机网络接口未确认",
            localAddress=address?.ToString(),interfaceDescription=description};
    }
    private void MapNativePhone(WebApplication app)
    {
        MapNativeLifecycle(app);
        app.MapGet("/api/native/session",(HttpContext c)=>Results.Json(new{protocol=1,nativeApiVersion=2,appVersion=Wire.AppVersion,features=new[]{"capture-state-v1","fixed-zero-pts-v1","manual-video-adoption-v1"},sessionId=Engine.SessionId,
            stopRequests=NativeStopRequests(Device(c)),transport=NativeTransport(c),previewWanted=liveViewer?.PhoneId==Device(c)||hfrViewer!=null},Wire.Json));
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
            if(item.DeviceId!=Device(c)||!SafeId(item.RecordingId)||!SafeId(item.SessionId)||!DateTimeOffset.TryParse(item.CreatedUtc,out _))throw new DomainException("录像身份或时间无效");
            lock(gate){if(!string.IsNullOrEmpty(item.HeatId)){
                var heat=Engine.GetHeat(item.HeatId);if(heat.DeviceId!=item.DeviceId||heat.SessionId!=item.SessionId)throw new DomainException("录像不属于该组次/原会话");}}
            string folder=NativeFolder(item.RecordingId);var semaphore=uploadLocks.GetOrAdd("native-manifest-"+item.RecordingId,_=>new(1));
            await semaphore.WaitAsync(c.RequestAborted);
            try{
                Directory.CreateDirectory(folder);string file=Path.Combine(folder,"manifest.json");
                if(File.Exists(file)){if(ReadNative(item.RecordingId,effective:false)!=item)throw new DomainException("录像标识已登记为其他内容，原记录保留");}
                else{await NativeJsonFile(file,item,c.RequestAborted);lock(gate)store.Log("nativeRecordingRegistered",item);}
                lock(gate)store.IndexRecording(item);
            }finally{semaphore.Release();}
            await c.Response.WriteAsJsonAsync(new{accepted=true},Wire.Json);
        });
        app.MapMethods("/api/native/recordings/{id}/{kind}",["GET","POST"],UploadNativeFile);
        app.MapGet("/api/native-view/recordings",(HttpContext c)=>{
            if(!NativeViewer(c))return Results.StatusCode(403);
            var rows=new List<object>();
            int limit=int.TryParse(c.Request.Query["limit"],out var wanted)?Math.Clamp(wanted,1,10000):1000;string? heat=string.IsNullOrEmpty(c.Request.Query["heatId"])?null:c.Request.Query["heatId"].ToString();
            NativeRecording[] known;lock(gate)known=store.NativeRecordings<NativeRecording>(heat,limit).ToArray();
            foreach(var knownItem in known){
                try{var item=ReadNative(knownItem.RecordingId);string name;
                    bool video,frames,alignment;
                    lock(gate){name=Engine.Heats.FirstOrDefault(h=>h.Id==item.HeatId)?.Name??"未关联组次";
                        video=store.HasEvidence("native-"+item.RecordingId,"video",item.RecordingId);
                        frames=store.HasEvidence("native-"+item.RecordingId,"frames",item.RecordingId);
                        alignment=store.HasEvidence("native-"+item.RecordingId,"alignment",item.RecordingId);}
                    rows.Add(new{item.RecordingId,item.CreatedUtc,item.HeatId,name,videoComplete=video,timeEvidenceComplete=frames&&alignment,
                        url=video?$"/api/native-view/recordings/{item.RecordingId}/video":null});
                }catch(IOException){}catch(JsonException){}catch(DomainException){}
            }
            return Results.Json(rows.OrderByDescending(r=>JsonSerializer.SerializeToElement(r,Wire.Json).GetProperty("createdUtc").GetString()).Take(limit),Wire.Json);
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
            JsonElement? alignment=null;lock(gate)if(hasAlignment)alignment=AlignmentWithStart(clock.Index.Alignment,item.HeatId is {} heat?Engine.GetHeat(heat).Start:null);
            return Results.Json(new{frames=clock.Index.Frames,alignment},Wire.Json);
        });
    }
    private async Task UploadNativeFile(HttpContext c)
    {
        string id=c.Request.RouteValues["id"]?.ToString()??"",kind=c.Request.RouteValues["kind"]?.ToString()??"";
        if(!NativeKind(kind))throw new DomainException("不支持的原片文件类型");
        _=ReadNative(id,Device(c));string folder=NativeFolder(id),file=NativeFile(folder,kind),partial=file+".part",specFile=file+".upload.json";
        var semaphore=uploadLocks.GetOrAdd("native-file-"+id+"-"+kind,_=>new(1));await semaphore.WaitAsync(c.RequestAborted);
        try{
            NativeFileSpec? spec=File.Exists(specFile)?JsonSerializer.Deserialize<NativeFileSpec>(await File.ReadAllTextAsync(specFile,c.RequestAborted),Wire.Json):null;
            bool complete;lock(gate)complete=store.HasEvidence("native-"+id,kind,id);
            // Recover the rename-before-receipt crash window by rehashing the
            // immutable final file, rather than trusting its name or reuploading.
            if(!complete&&spec!=null&&File.Exists(file)){
                if(new FileInfo(file).Length!=spec.Length)throw new DomainException("电脑已有不同长度原片，拒绝覆盖");
                string existingHash;await using(var existing=File.OpenRead(file))existingHash=Convert.ToHexString(await SHA256.HashDataAsync(existing,c.RequestAborted)).ToLowerInvariant();
                if(existingHash!=spec.Sha256)throw new DomainException("电脑已有不同原片，拒绝覆盖");
                lock(gate)store.AddEvidence("native-"+id,kind,id,spec.Sha256,spec.Length,file);complete=true;
            }
            if(HttpMethods.IsGet(c.Request.Method)){
                await c.Response.WriteAsJsonAsync(new{complete,offset=complete?new FileInfo(file).Length:File.Exists(partial)?new FileInfo(partial).Length:0,
                    length=spec?.Length,sha256=spec?.Sha256},Wire.Json);return;
            }
            if(!long.TryParse(c.Request.Query["length"],out long length)||length<=0||length>40L*1024*1024*1024||
                !long.TryParse(c.Request.Query["offset"],out long offset)||offset<0||offset>length||c.Request.ContentLength is not (>0 and <=1048576))throw new DomainException("原片分片大小或偏移无效");
            string hash=c.Request.Query["sha256"].ToString();if(hash.Length!=64||!hash.All(char.IsAsciiHexDigit))throw new DomainException("缺少原片校验值");
            var requested=new NativeFileSpec(length,hash.ToLowerInvariant());
            if(spec!=null&&spec!=requested)throw new DomainException("原片版本/校验冲突，本机和电脑文件均保留");
            if(spec==null)await NativeJsonFile(specFile,requested,c.RequestAborted);
            if(complete){await c.Response.WriteAsJsonAsync(new{complete=true,offset=length},Wire.Json);return;}
            long current=File.Exists(partial)?new FileInfo(partial).Length:0;
            if(current!=offset)throw new DomainException("分片偏移已改变，请重新读取断点");
            if(current+c.Request.ContentLength>length)throw new DomainException("分片超出原片长度");
            await using(var output=new FileStream(partial,FileMode.Append,FileAccess.Write,FileShare.None,65536,true)){
                var bytes=new byte[65536];int count;long read=0;
                try{while((count=await c.Request.Body.ReadAsync(bytes,c.RequestAborted))>0){read+=count;if(read>c.Request.ContentLength)throw new DomainException("分片超长");await output.WriteAsync(bytes.AsMemory(0,count),c.RequestAborted);}await output.FlushAsync(c.RequestAborted);}
                catch{output.SetLength(current);throw;}
                if(read!=c.Request.ContentLength){output.SetLength(current);throw new DomainException("分片传输中断");}
            }
            current=new FileInfo(partial).Length;
            if(current==length){
                string incomingHash;await using(var input=File.OpenRead(partial))incomingHash=Convert.ToHexString(await SHA256.HashDataAsync(input,c.RequestAborted)).ToLowerInvariant();
                if(incomingHash!=requested.Sha256){File.Move(partial,partial+".corrupt-"+Wire.Id());c.Response.StatusCode=422;await c.Response.WriteAsJsonAsync(new{error="原片校验失败，损坏分片另存，需重传",offset=0},Wire.Json);return;}
                if(File.Exists(file)){
                    await using var existing=File.OpenRead(file);string actual=Convert.ToHexString(await SHA256.HashDataAsync(existing,c.RequestAborted)).ToLowerInvariant();
                    if(actual!=requested.Sha256)throw new DomainException("电脑已有不同原片，拒绝覆盖");
                }else File.Move(partial,file);
                lock(gate){store.AddEvidence("native-"+id,kind,id,requested.Sha256,length,file);store.Log("nativeFileReceived",new{id,kind,length,sha256=requested.Sha256});}
            }
            await c.Response.WriteAsJsonAsync(new{complete=current==length,offset=current},Wire.Json);
        }finally{semaphore.Release();}
    }
}
