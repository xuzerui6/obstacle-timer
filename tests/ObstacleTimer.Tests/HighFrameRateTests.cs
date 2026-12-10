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
        using(var clock=await http.GetAsync("/api/native-view/hfr/clock")){
            var reading=JsonDocument.Parse(await clock.Content.ReadAsStringAsync()).RootElement;
            check(clock.IsSuccessStatusCode&&reading.GetProperty("sessionId").GetString()==hub.Engine.SessionId&&reading.GetProperty("hostUs").GetInt64()>0,"local latency diagnostic clock is monotonic and session scoped");
        }
        using(var denied=await http.GetAsync("/api/native/hfr/ws"))check(denied.StatusCode==HttpStatusCode.Unauthorized,"HFR producer requires paired authentication");
        using var pair=await http.PostAsync("/api/pair",new StringContent(JsonSerializer.Serialize(new{secret=hub.PairSecret,deviceId="hfr-phone"}),Encoding.UTF8,"application/json"));pair.EnsureSuccessStatusCode();
        string token=JsonDocument.Parse(await pair.Content.ReadAsStringAsync()).RootElement.GetProperty("token").GetString()!;hub.Engine.OnlinePhone="hfr-phone";
        using var viewer=new ClientWebSocket();viewer.Options.SetRequestHeader("Origin",$"http://127.0.0.1:{port}");
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(90));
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
            if(i%4==0)await Task.Delay(34,timeout.Token);
        }
        await receive;check(true,"1200 HFR access units relay unchanged in order; initial deltas wait for a key frame");
        var original=Packet(1202,true);var baseHeader=TimingHub.ValidateHfrPacket(original);
        var telemetry=baseHeader with{EncodedClientUs=1202*8333L+8000,SentClientUs=1202*8333L+9000,ClockSessionId=hub.Engine.SessionId,ClockOffsetUs=123,HostReceivedUs=1,HostSessionId="spoofed"};
        var stamped=TimingHub.StampHfrReceipt(original,telemetry,456,hub.Engine.SessionId);var verified=TimingHub.ValidateHfrPacket(stamped);
        check(verified.HostReceivedUs==456&&verified.HostSessionId==hub.Engine.SessionId&&stamped[^6..].SequenceEqual(original[^6..]),"host receipt diagnostics overwrite supplied times without changing compressed video bytes");
        var rotated=TimingHub.StampHfrReceipt(original,telemetry with{RotationDegrees=270},456,hub.Engine.SessionId);
        check(TimingHub.ValidateHfrPacket(rotated).RotationDegrees==270&&rotated[^6..].SequenceEqual(original[^6..]),"relay preserves phone orientation without rewriting encoded pixels or PTS");
        check(TimingHub.ValidateHfrPacket(TimingHub.StampHfrReceipt(original,telemetry with{FinishLine=.3},456,hub.Engine.SessionId)).FinishLine==.3,"relay preserves the capture-bound normalized finish line");
        try{TimingHub.ValidateHfrPacket(TimingHub.StampHfrReceipt(original,telemetry with{RotationDegrees=45},456,hub.Engine.SessionId));check(false,"invalid rotation must fail");}catch(DomainException){check(true,"unsupported orientation cannot silently rotate live evidence");}
        var stale=TimingHub.ValidateHfrPacket(TimingHub.StampHfrReceipt(original,telemetry with{ClockSessionId="old"},456,hub.Engine.SessionId));
        check(stale.ClockOffsetUs==null,"old-session phone mapping is excluded from live latency estimates");
        long before=Wire.NowUs();await producer.SendAsync(stamped,WebSocketMessageType.Binary,true,timeout.Token);
        using(var body=new MemoryStream()){
            var bytes=new byte[4096];WebSocketReceiveResult part;do{part=await viewer.ReceiveAsync(bytes,timeout.Token);body.Write(bytes,0,part.Count);}while(!part.EndOfMessage);
            var actual=TimingHub.ValidateHfrPacket(body.ToArray());check(actual.HostReceivedUs>=before&&actual.HostSessionId==hub.Engine.SessionId,"actual relay stamps its own receive instant for stage diagnostics");
        }
        var packet=Packet(2,true);packet[^4]=255;
        try{TimingHub.ValidateHfrPacket(packet);check(false,"truncated H264 must fail");}catch(DomainException){check(true,"malformed H264 NAL lengths fail closed");}
        check(!hub.Engine.Runs.Any(),"high frame rate streaming cannot create timing results");
        producer.Abort();viewer.Abort();
    }
}
