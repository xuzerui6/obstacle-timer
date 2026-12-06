using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using ObstacleTimer.Core;
using ObstacleTimer.Desktop;

internal static class LivePreviewTests
{
 public static async Task Run(Action<bool,string> check)
 {
  int port=TestPorts.Pair();string folder=Path.Combine(Path.GetTempPath(),"Obstacle-live-"+Wire.Id());
  await using var hub=new TimingHub(folder,port,true);await hub.StartAsync();
  using var http=new HttpClient{BaseAddress=new Uri($"http://127.0.0.1:{port}")};
  using var local=await http.GetAsync("/live");check(local.IsSuccessStatusCode,"computer preview entry opens the bundled local viewer without opening a camera");
  using var spoof=new HttpRequestMessage(HttpMethod.Get,"/live");spoof.Headers.Host="192.0.2.1:"+port;
  using var denied=await http.SendAsync(spoof);check((int)denied.StatusCode==403,"preview rejects non-loopback hostnames, including DNS rebinding");
  using var untrusted=new ClientWebSocket();untrusted.Options.SetRequestHeader("Origin","https://unrelated.invalid");
  bool blocked=false;try{await untrusted.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/api/live-view/ws"),default);}catch(WebSocketException){blocked=true;}
  check(blocked,"untrusted web origins cannot watch or signal a local phone preview");
  using var pair=await http.PostAsync("/api/pair",new StringContent(JsonSerializer.Serialize(new{secret=hub.PairSecret,deviceId="phone"}),Encoding.UTF8,"application/json"));pair.EnsureSuccessStatusCode();
  string token=JsonDocument.Parse(await pair.Content.ReadAsStringAsync()).RootElement.GetProperty("token").GetString()!;
  using var phone=new ClientWebSocket();phone.Options.RemoteCertificateValidationCallback=(_,_,_,_)=>true;
  await phone.ConnectAsync(new Uri($"wss://127.0.0.1:{port+1}/api/ws?access_token={token}"),default);
  using var viewer=new ClientWebSocket();viewer.Options.SetRequestHeader("Origin",$"http://127.0.0.1:{port}");
  await viewer.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/api/live-view/ws"),default);
  static async Task<JsonElement> Read(ClientWebSocket socket,string type)
  {using var timeout=new CancellationTokenSource(5000);while(true){using var body=new MemoryStream();WebSocketReceiveResult p;do{var buffer=new byte[65536];p=await socket.ReceiveAsync(buffer,timeout.Token);body.Write(buffer,0,p.Count);}while(!p.EndOfMessage);using var doc=JsonDocument.Parse(body.ToArray());if(doc.RootElement.GetProperty("type").GetString()==type)return doc.RootElement.GetProperty("data").Clone();}}
  static Task Send(ClientWebSocket socket,object data)=>socket.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(data,Wire.Json)),WebSocketMessageType.Text,true,default);
  var hello=await Read(viewer,"previewSignal");string id=hello.GetProperty("viewerId").GetString()!;
  await Send(viewer,new{kind="watch"});var watch=await Read(phone,"previewSignal");
  check(watch.GetProperty("viewerId").GetString()==id&&watch.GetProperty("kind").GetString()=="watch","local viewer can request preview only through the currently paired phone");
  await Send(phone,new{type="previewSignal",data=new{viewerId=id,kind="offer",generation="first",description=new{type="offer",sdp="test-only"}}});
  var offer=await Read(viewer,"previewSignal");check(offer.GetProperty("generation").GetString()=="first","authenticated phone offer reaches its assigned local viewer");
  await Send(viewer,new{kind="answer",generation="first",description=new{type="answer",sdp="test-only"}});
  var answer=await Read(phone,"previewSignal");check(answer.GetProperty("kind").GetString()=="answer"&&answer.GetProperty("viewerId").GetString()==id,"viewer answer carries its server-assigned identity back to the phone");
  using var forbidden=await http.GetAsync("/api/state");check((int)forbidden.StatusCode==401&&!hub.Engine.Runs.Any(),"preview never grants access to result APIs or creates heats and results");
  viewer.Abort();phone.Abort();
 }
}
