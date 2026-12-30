using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public sealed partial class TimingHub
{
    private sealed class PreviewViewer(string id, PhoneSocket peer)
    { public string Id { get; } = id; public PhoneSocket Peer { get; } = peer; public string? PhoneId { get; set; } }
    private PreviewViewer? liveViewer;
    private static bool LocalViewer(HttpContext c, bool websocket)
    {
        var ip=c.Connection.RemoteIpAddress;
        if(ip==null||!IPAddress.IsLoopback(ip.IsIPv4MappedToIPv6?ip.MapToIPv4():ip)||
            c.Request.Host.Host is not ("127.0.0.1" or "localhost" or "[::1]"))return false;
        return !websocket||c.Request.Headers.Origin.ToString()==$"{c.Request.Scheme}://{c.Request.Host}";
    }
    private void MapLivePreview(WebApplication app)
    {
        app.MapGet("/live", (HttpContext c) => LocalViewer(c,false)?Results.Redirect("/phone/desktop.html"):Results.StatusCode(403));
        app.MapGet("/api/live-view/ws", ServeLiveViewer);
    }
    private async Task ServeLiveViewer(HttpContext c)
    {
        if(!LocalViewer(c,true)){c.Response.StatusCode=403;return;}
        if(!c.WebSockets.IsWebSocketRequest){c.Response.StatusCode=400;return;}
        using var socket=await c.WebSockets.AcceptWebSocketAsync();
        var viewer=new PreviewViewer(Wire.Id(),new PhoneSocket(socket));
        Interlocked.Exchange(ref liveViewer,viewer)?.Peer.Abort();
        try
        {
            await viewer.Peer.Send(Wire.Pack("previewSignal",new{kind="hello",viewerId=viewer.Id}),lifetime.Token);
            var buffer=new byte[16384];
            while(socket.State==WebSocketState.Open)
            {
                using var body=new MemoryStream();WebSocketReceiveResult part;
                do{part=await socket.ReceiveAsync(buffer,lifetime.Token);if(part.MessageType==WebSocketMessageType.Close)return;
                    if(part.MessageType!=WebSocketMessageType.Text||body.Length+part.Count>65536)throw new DomainException("预览信令过大");
                    body.Write(buffer,0,part.Count);}while(!part.EndOfMessage);
                using var doc=JsonDocument.Parse(body.ToArray(),new JsonDocumentOptions{MaxDepth=16});var data=doc.RootElement;
                string kind=data.GetProperty("kind").GetString()!;
                if(!ReferenceEquals(liveViewer,viewer))return;
                string? phone;lock(gate)phone=Engine.OnlinePhone;
                if(phone==null||!sockets.TryGetValue(phone,out var peer))
                {await viewer.Peer.Send(Wire.Pack("previewSignal",new{kind="status",status="手机未连接；等待配对",closed=true}),lifetime.Token);continue;}
                if(LocalRecordingOnly)
                {
                    await viewer.Peer.Send(Wire.Pack("previewSignal",new{kind="status",status="监看已暂停",closed=true}),lifetime.Token);
                    continue;
                }
                if(kind=="watch")
                {viewer.PhoneId=phone;await peer.Send(Wire.Pack("previewSignal",new{kind="watch",viewerId=viewer.Id}),lifetime.Token);}
                else if(kind is "answer" or "candidate" && viewer.PhoneId==phone)
                    await peer.Send(Wire.Pack("previewSignal",new{kind,viewerId=viewer.Id,generation=data.GetProperty("generation").GetString(),
                        description=data.TryGetProperty("description",out var description)?description:(JsonElement?)null,
                        candidate=data.TryGetProperty("candidate",out var candidate)?candidate:(JsonElement?)null}),lifetime.Token);
            }
        }
        catch(Exception ex)when(ex is WebSocketException or OperationCanceledException or IOException or JsonException or DomainException or InvalidOperationException or KeyNotFoundException){}
        finally
        {
            Interlocked.CompareExchange(ref liveViewer,null,viewer);
            if(viewer.PhoneId is {} phone&&sockets.TryGetValue(phone,out var peer))
                await peer.Send(Wire.Pack("previewSignal",new{kind="stop",viewerId=viewer.Id}),lifetime.Token);
        }
    }
    private async Task ForwardPreview(JsonElement data,string phone)
    {
        var viewer=liveViewer;if(viewer==null||viewer.PhoneId!=phone||data.GetProperty("viewerId").GetString()!=viewer.Id)return;
        string kind=data.GetProperty("kind").GetString()!;
        if(kind is not ("offer" or "candidate" or "status" or "capture"))throw new DomainException("无效预览信令");
        await viewer.Peer.Send(Wire.Pack("previewSignal",data),lifetime.Token);
    }
}
