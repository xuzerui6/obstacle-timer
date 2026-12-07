using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using ObstacleTimer.Core;
using ObstacleTimer.Desktop;

internal static class HighFrameRateTests
{
    public static byte[] Packet(int sequence,bool key=false,string stream="stream")
    {
        var json=JsonSerializer.SerializeToUtf8Bytes(new{v=1,streamId=stream,sequence,ptsUs=sequence*8333L,clientUs=sequence*8333L+1000,key,width=1080,height=1920,fps=120,
            codec=key?"avc1.64002A":null,description=key?Convert.ToBase64String([1,100,0,42,255,225,0]):null},Wire.Json);
        byte[] data=new byte[json.Length+10];BinaryPrimitives.WriteUInt32BigEndian(data,(uint)json.Length);json.CopyTo(data,4);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(json.Length+4),2);data[^2]=(byte)(key?0x65:0x41);data[^1]=(byte)sequence;return data;
    }
    public static async Task Run(Action<bool,string> check)
    {
        string folder=Path.Combine(Path.GetTempPath(),"Obstacle-hfr-"+Wire.Id());int port=TestPorts.Pair();
        await using var hub=new TimingHub(folder,port,true);await hub.StartAsync();
        using var http=new HttpClient{BaseAddress=new Uri($"http://127.0.0.1:{port}")};
        using(var denied=await http.GetAsync("/api/native/hfr/ws"))check(denied.StatusCode==HttpStatusCode.Unauthorized,"HFR producer requires paired authentication");
        using var pair=await http.PostAsync("/api/pair",new StringContent(JsonSerializer.Serialize(new{secret=hub.PairSecret,deviceId="hfr-phone"}),Encoding.UTF8,"application/json"));pair.EnsureSuccessStatusCode();
        string token=JsonDocument.Parse(await pair.Content.ReadAsStringAsync()).RootElement.GetProperty("token").GetString()!;hub.Engine.OnlinePhone="hfr-phone";
        using var viewer=new ClientWebSocket();viewer.Options.SetRequestHeader("Origin",$"http://127.0.0.1:{port}");
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await viewer.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/api/native-view/hfr/ws"),timeout.Token);
        using var producer=new ClientWebSocket();producer.Options.SetRequestHeader("Authorization","Bearer "+token);
        await producer.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/api/native/hfr/ws?sessionId={hub.Engine.SessionId}"),timeout.Token);
        // Send deltas before the first key; viewer must wait rather than display
        // undecodable data. Then compare all 1200 actual packets byte for byte.
        await producer.SendAsync(Packet(1),WebSocketMessageType.Binary,true,timeout.Token);
        var receive=Task.Run(async()=>{
            var buffer=new byte[4096];
            for(int i=2;i<=1201;i++){
                using var body=new MemoryStream();WebSocketReceiveResult part;
                do{part=await viewer.ReceiveAsync(buffer,timeout.Token);if(part.MessageType!=WebSocketMessageType.Binary)throw new Exception("HFR closed or changed message type");body.Write(buffer,0,part.Count);}while(!part.EndOfMessage);
                if(!body.ToArray().SequenceEqual(Packet(i,i==2||i%120==0)))throw new Exception("HFR changed, lost or duplicated a frame");
            }
        });
        for(int i=2;i<=1201;i++){
            await producer.SendAsync(Packet(i,i==2||i%120==0),WebSocketMessageType.Binary,true,timeout.Token);
            if(i%8==0)await Task.Delay(2,timeout.Token);
        }
        await receive;check(true,"1200 HFR access units relay unchanged in order; initial deltas wait for a key frame");
        var packet=Packet(2,true);packet[^4]=255;
        try{TimingHub.ValidateHfrPacket(packet);check(false,"truncated H264 must fail");}catch(DomainException){check(true,"malformed H264 NAL lengths fail closed");}
        check(!hub.Engine.Runs.Any(),"high frame rate streaming cannot create timing results");
        producer.Abort();viewer.Abort();
    }
}
