using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using ObstacleTimer.Core;
using ObstacleTimer.Desktop;

internal static class PairingTests
{
    public static async Task Run(Action<bool,string> check)
    {
        int port=TestPorts.Pair();string path=Path.Combine(Path.GetTempPath(),"Obstacle-pairing-"+Wire.Id());
        await using var hub=new TimingHub(path,port,true);await hub.StartAsync();
        using var http=new HttpClient{BaseAddress=new Uri($"http://127.0.0.1:{port}")};
        Task<HttpResponseMessage> Pair(string device)=>http.PostAsync("/api/pair",new StringContent(JsonSerializer.Serialize(new{secret=hub.PairSecret,deviceId=device},Wire.Json),Encoding.UTF8,"application/json"));
        var e=hub.Engine;e.OnlinePhone="old-phone";var athlete=hub.AddAthlete("1","配对回归","");
        var heat=hub.PrepareHeat([athlete.Id],"保留待复核旧组",new(10000,RoundingMode.Cut,true));hub.ArmHeat(heat.Id);hub.Inject("0001 C0 12:00:00.00 00");
        hub.CloseHeatForReview(heat.Id,heat.Version,"结束并保留");e.PhoneDisconnected("old-phone");
        var archived=e.Members(heat).Single();int revision=archived.Revision;
        using var response=await Pair("new-phone");
        check(response.IsSuccessStatusCode,"closed group with pending runners cannot block a newly paired phone");
        check(archived.State==RunState.Pending&&archived.DeviceId=="old-phone"&&archived.Revision==revision&&heat.DeviceId=="old-phone","pairing never rewrites archived device ownership, pending status or results");
        e.Runs.Add(new RaceRun{Athlete=athlete,SessionId="previous-session",DeviceId="legacy-phone",State=RunState.Pending});
        using var historical=await Pair("new-phone");check(historical.IsSuccessStatusCode,"unfinished legacy run from an earlier host session does not reserve the current phone");
        using var stray=await Pair("stray-phone");stray.EnsureSuccessStatusCode();var strayToken=JsonDocument.Parse(await stray.Content.ReadAsStringAsync()).RootElement.GetProperty("token").GetString();
        e.OnlinePhone="new-phone";var next=hub.PrepareHeat([athlete.Id],"新组",new(10000,RoundingMode.Cut,true));
        using var other=await Pair("other-phone");check(other.StatusCode==HttpStatusCode.Conflict,"an actual active group still rejects a different phone");
        using var same=await Pair("new-phone");check(same.IsSuccessStatusCode,"the active group's own phone may re-pair");
        e.PhoneDisconnected("new-phone");using var socket=new ClientWebSocket();socket.Options.SetRequestHeader("Authorization","Bearer "+strayToken);bool refused=false;
        try{await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/api/ws"),CancellationToken.None);}catch(WebSocketException){refused=true;}
        check(refused&&e.OnlinePhone==null,"previously issued token cannot bypass an active group's device binding at WebSocket connection");
        hub.CloseHeatForReview(next.Id,next.Version,"回归结束");e.PhoneDisconnected("new-phone");
        var live=new RaceRun{Athlete=athlete,SessionId=e.SessionId,DeviceId="legacy-live-phone",State=RunState.Running};e.Runs.Add(live);
        using var legacyOther=await Pair("new-phone");check(legacyOther.StatusCode==HttpStatusCode.Conflict,"a genuine current-session legacy race retains its phone lock");
        using var legacySame=await Pair("legacy-live-phone");check(legacySame.IsSuccessStatusCode,"current legacy race allows its original phone to reconnect");
    }
}
