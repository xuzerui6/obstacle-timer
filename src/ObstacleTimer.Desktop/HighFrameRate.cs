using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public sealed partial class TimingHub
{
    private sealed class HfrViewer(WebSocket socket)
    {
        public WebSocket Socket { get; } = socket;
        public Channel<byte[]> Queue { get; } = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(8){SingleReader=true,FullMode=BoundedChannelFullMode.Wait});
        public string Stream = "";
        public bool WaitingForKey = true;
    }
    private HfrViewer? hfrViewer;
    private WebSocket? hfrProducer;
    public sealed record HfrHeader(int V,string StreamId,long Sequence,long PtsUs,long ClientUs,bool Key,int Width,int Height,int Fps,string? Codec,string? Description,
        long? EncodedClientUs=null,long? QueuedClientUs=null,long? SentClientUs=null,string? ClockSessionId=null,double? ClockOffsetUs=null,double? ClockRttUs=null,double? ClockJitterUs=null,long? ClockSampledClientUs=null,
        long? HostReceivedUs=null,string? HostSessionId=null,string? EncoderMode=null,bool FrameClockVerified=false,int RotationDegrees=0,double? FinishLine=null);
    public static byte[] StampHfrReceipt(byte[] packet,HfrHeader h,long hostUs,string session)
    {
        // Legacy frames stay byte-identical. Only diagnostic headers change;
        // the compressed access unit and its camera PTS are never rewritten.
        if(h.EncodedClientUs==null)return packet;
        int oldLength=(int)BinaryPrimitives.ReadUInt32BigEndian(packet);
        var stamp=h with{HostReceivedUs=hostUs,HostSessionId=session};
        if(h.ClockSessionId!=session)stamp=stamp with{ClockOffsetUs=null};
        byte[] json=JsonSerializer.SerializeToUtf8Bytes(stamp,Wire.Json),output=new byte[packet.Length-oldLength+json.Length];
        BinaryPrimitives.WriteUInt32BigEndian(output,(uint)json.Length);json.CopyTo(output,4);packet.AsSpan(4+oldLength).CopyTo(output.AsSpan(4+json.Length));return output;
    }
    public static HfrHeader ValidateHfrPacket(byte[] packet)
    {
        if(packet.Length<8||packet.Length>2*1024*1024)throw new DomainException("高帧率帧长度无效");
        int length=checked((int)BinaryPrimitives.ReadUInt32BigEndian(packet));
        if(length is <2 or >16384||length+4>=packet.Length)throw new DomainException("高帧率帧头无效");
        var h=JsonSerializer.Deserialize<HfrHeader>(packet.AsSpan(4,length),Wire.Json)??throw new DomainException("缺少帧头");
        if(h.V!=1||!SafeId(h.StreamId)||h.Sequence<=0||h.PtsUs<0||h.ClientUs<=0||h.Width is <1 or >4096||h.Height is <1 or >4096||h.Fps is <1 or >240)
            throw new DomainException("高帧率帧身份或时钟无效");
        if(h.RotationDegrees is not (0 or 90 or 180 or 270))throw new DomainException("高帧率画面方向无效");
        if(h.FinishLine is double line&&(!double.IsFinite(line)||line<0||line>1))throw new DomainException("终点参考线位置无效");
        if(h.Key){
            if(h.Codec==null||!System.Text.RegularExpressions.Regex.IsMatch(h.Codec,"^avc1\\.[0-9A-Fa-f]{6}$"))throw new DomainException("缺少H264编码配置");
            byte[] avcc;try{avcc=Convert.FromBase64String(h.Description??"");}catch(FormatException){throw new DomainException("H264配置无效");}
            if(avcc.Length is <7 or >8192||avcc[0]!=1)throw new DomainException("H264配置无效");
        }
        // Every packet is exactly one access unit containing complete AVCC NALs.
        int cursor=length+4;
        while(cursor<packet.Length){if(cursor+4>packet.Length)throw new DomainException("H264帧不完整");uint size=BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(cursor));cursor+=4;
            if(size==0||size>packet.Length-cursor)throw new DomainException("H264帧不完整");cursor+=(int)size;}
        return h;
    }
    private void MapHighFrameRate(WebApplication app)
    {
        app.MapGet("/api/native/hfr/ws",ServeHfrProducer);
        app.MapGet("/api/native-view/hfr/ws",ServeHfrViewer);
        app.MapGet("/api/native-view/hfr/clock",(HttpContext c)=>{
            if(!NativeViewer(c))return Results.StatusCode(403);
            c.Response.Headers.CacheControl="no-store";
            return Results.Json(new{sessionId=Engine.SessionId,hostUs=Wire.NowUs()},Wire.Json);
        });
    }
    private async Task ServeHfrProducer(HttpContext c)
    {
        string phone=Device(c),session=c.Request.Query["sessionId"].ToString();
        if(phone!=Engine.OnlinePhone||session!=Engine.SessionId){c.Response.StatusCode=409;return;}
        if(!c.WebSockets.IsWebSocketRequest){c.Response.StatusCode=400;return;}
        using var ws=await c.WebSockets.AcceptWebSocketAsync();
        using var abortOnCancel = c.RequestAborted.Register(ws.Abort);
        CheckRequestLease(c);
        Interlocked.Exchange(ref hfrProducer,ws)?.Abort();
        string stream="";long sequence=0,pts=-1;
        try{
            var buffer=new byte[65536];
            while(ws.State==WebSocketState.Open){
                using var body=new MemoryStream();WebSocketReceiveResult part;
                do{part=await ws.ReceiveAsync(buffer,c.RequestAborted);if(part.MessageType==WebSocketMessageType.Close)return;
                    if(part.MessageType!=WebSocketMessageType.Binary||body.Length+part.Count>2*1024*1024)throw new DomainException("高帧率消息无效");body.Write(buffer,0,part.Count);
                }while(!part.EndOfMessage);
                CheckRequestLease(c);
                if(hfrProducer!=ws||phone!=Engine.OnlinePhone||session!=Engine.SessionId)return;
                long receivedUs=Wire.NowUs();byte[] packet=body.ToArray();var h=ValidateHfrPacket(packet);
                if(stream!=h.StreamId){if(!h.Key)continue;stream=h.StreamId;sequence=0;pts=-1;}
                if(h.Sequence<=sequence||h.PtsUs<=pts)throw new DomainException("重复或回拨的视频帧");
                sequence=h.Sequence;pts=h.PtsUs;
                packet=StampHfrReceipt(packet,h,receivedUs,Engine.SessionId);
                var viewer=Volatile.Read(ref hfrViewer);if(viewer==null)continue;
                lock(viewer){
                    if(viewer.Stream!=stream){viewer.Stream=stream;viewer.WaitingForKey=true;}
                    if(viewer.WaitingForKey&&!h.Key)continue;
                    viewer.WaitingForKey=false;
                    // A slow receiver is disconnected, never silently relabeled
                    // 120fps while dependent frames are being discarded.
                    if(!viewer.Queue.Writer.TryWrite(packet)){viewer.Queue.Writer.TryComplete();viewer.Socket.Abort();}
                }
            }
        }catch(Exception ex)when(ex is WebSocketException or OperationCanceledException or IOException or JsonException or DomainException or OverflowException){}
        finally{Interlocked.CompareExchange(ref hfrProducer,null,ws);}
    }
    private async Task ServeHfrViewer(HttpContext c)
    {
        if(!LocalViewer(c,true)){c.Response.StatusCode=403;return;}
        if(!c.WebSockets.IsWebSocketRequest){c.Response.StatusCode=400;return;}
        using var ws=await c.WebSockets.AcceptWebSocketAsync();var viewer=new HfrViewer(ws);
        var old=Interlocked.Exchange(ref hfrViewer,viewer);old?.Queue.Writer.TryComplete();old?.Socket.Abort();
        using var cancel=CancellationTokenSource.CreateLinkedTokenSource(c.RequestAborted,lifetime.Token);
        var closed=Task.Run(async()=>{try{var bytes=new byte[128];while(ws.State==WebSocketState.Open){var r=await ws.ReceiveAsync(bytes,cancel.Token);if(r.MessageType==WebSocketMessageType.Close)break;}}catch(Exception ex)when(ex is WebSocketException or OperationCanceledException){}finally{cancel.Cancel();}});
        try{await foreach(var packet in viewer.Queue.Reader.ReadAllAsync(cancel.Token))await ws.SendAsync(packet,WebSocketMessageType.Binary,true,cancel.Token);}
        catch(Exception ex)when(ex is WebSocketException or OperationCanceledException or IOException){}
        finally{cancel.Cancel();viewer.Queue.Writer.TryComplete();Interlocked.CompareExchange(ref hfrViewer,null,viewer);ws.Abort();await closed;}
    }
}
