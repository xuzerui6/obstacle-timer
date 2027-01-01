using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using ObstacleTimer.Core;
using ObstacleTimer.Desktop;
using ObstacleTimer.Live;

static void Check(bool ok,string label)
{
    if(!ok) throw new Exception(label);
    Console.WriteLine("PASS "+label);
}
if(args is ["--reachability"]) { Check(await CloudPublisher.Reachable(),"non-writing service probe"); return; }
Check(CloudPublisher.ValidKey(new string('a',64)) && !CloudPublisher.ValidKey(new string('a',63))
    && !CloudPublisher.ValidKey(new string('g',64)), "publisher credential format");
if(args is ["--replay",var root]) Rehearsal.RunLists(root);
var dir=Path.Combine(Path.GetTempPath(),"ot-board-"+Wire.Id());
using var client=new HttpClient(new HttpClientHandler{UseProxy=false});
var roster=Enumerable.Range(1,5).Select(n=>new Athlete("id"+n,n.ToString(),"PRIVATE_NAME","PRIVATE_UNIT","甲组男子")).ToArray();
var ids=roster.Select(a=>a.Id).ToArray();
var engine=new RaceEngine("test"){TimyOnline=true};
engine.Athletes.AddRange(roster);
var d=new Division{Name="甲组男子",Quota=16,OriginalStarts=ids,Starts=ids.Concat(ids.Reverse()).ToArray(),TwoRuns=true};
engine.Divisions.Add(d);
var checkinRoster=CheckinBoard.FromDraw("test",roster.Reverse(),engine.Divisions);
Check(checkinRoster.Rows.Select(x=>x.Bib).SequenceEqual(roster.Select(x=>x.Bib))
    && checkinRoster.Rows.All(x=>x.Sex=="男" && x.Group=="甲组" && x.Id.Length==32),
    "check-in respects original draw once, with separate sex and age fields");
var legacy=CheckinBoard.FromDraw("test",roster,[new Division{Name="甲组男子",Starts=d.Starts}]);
Check(legacy.Rows.SequenceEqual(checkinRoster.Rows),"check-in handles older two-round draws without duplicates");
try {CheckinBoard.FromDraw("test",roster,[]);throw new Exception("empty draw exposed");}
catch(InvalidOperationException){Check(true,"check-in refuses unconfirmed start order");}
var config=Path.Combine(dir,"settings");
var key=new string('b',64);
Publication state;
static async Task Until(Func<bool> condition) {
    using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(12));
    while(!condition()) await Task.Delay(40,timeout.Token);
}
string fixedUrl;
using(var store=new Store(dir)){
    state=new Publication(dir,config);
    await using var host=await LiveHost.Start(dir);
    var url=host.Url+"snapshot";
    async Task<Flight> Read(){
        var json=await client.GetStringAsync(url);
        if(json.Contains("PRIVATE") || json.Contains("raw") || json.Contains("deviceId"))throw new Exception("internal fields");
        return JsonSerializer.Deserialize<Board>(json,Wire.Json)!.Flights.Single();
    }
    void Save()=>store.Save(engine,"test",new {});
    engine.BeginDivision(d,new TimingProfile(10000,RoundingMode.Cut,true));
    Save();
    var first=await Read();
    Check(first.Starts[1].Rows[0][1]=="5","actual reversed second leg");
    Check(first.Results[0].Rows.Count==0,"no draft");
    var heat=engine.ActiveHeat!;
    void Pulse(int i,int secs){
        engine.OnImpulse(TimyParser.Parse($"0001 C0 12:{i:00}:00.0000 00","device","wire",i*1000000+1)!);
        engine.OnImpulse(TimyParser.Parse($"0001 C1 12:{i:00}:{secs:00}.7890 00","device","wire",i*1000000+100)!);
    }
    Pulse(0,10);
    Save();
    Check((await Read()).Results[0].Rows.Count==0,"unassigned impulse hidden");
    var finish=heat.Finishes.Single();
    engine.AssignFinish(heat.Id,finish.Id,heat.RunIds.Single(),heat.Version,"PRIVATE_NOTE");
    Check((await Read()).Results[0].Rows.Count==0,"uncommitted changes hidden");
    Save();
    Check((await Read()).Results[0].Rows.Single()[4]=="10.78","confirmation + CUT");
    var network=new SwitchUpload();
    await using(var live=new CloudPublisher(host.Url,key,network,state)){
        fixedUrl=live.Url;
        await Until(()=>live.Status=="已同步");
        Check(live.UploadedThisSession && live.LastAck!=null && network.Body!.Contains("10.78"),"first publication acknowledged");
        network.Offline=true;
        engine.UnassignFinish(heat.Id,finish.Id,heat.Version,"PRIVATE_NOTE");
        Save();
        live.Changed();
        Check((await Read()).Results[0].Rows.Count==0,"withdrawal");
        await Until(()=>live.Status.Contains("待补传"));
        Check(live.LastAck!=null,"offline QR remains available");
        await Until(()=>network.Failures>=2);
        Check(live.Status.Contains("待补传"),"remains pending through repeated outage");
        network.Offline=false;
        var recovery=System.Diagnostics.Stopwatch.StartNew();
        live.Retry();
        await Until(()=>live.Status=="已同步");
        Check(recovery.ElapsedMilliseconds<2500,"network wake interrupts retry delay");
        Check(network.Body==await client.GetStringAsync(url),"network recovery reflects withdrawal");
        network.Offline=true;
        live.Retry();
        await Until(()=>live.Status.Contains("待补传"));
        network.Offline=false;
        await Until(()=>live.Status=="已同步");
        Check(network.Body==await client.GetStringAsync(url),"automatic retry without an address change");
        network.Offline=true;
        live.Retry();
        await Until(()=>live.Status.Contains("待补传"));
    }
    engine.AutoFinish();
    for(int i=1;i<10;i++){Pulse(i,i+10);engine.AutoFinish();}
    Save();
    var scores=QualificationPlace.Calculate(engine.Heats,engine.Runs,16,d);
    Check((await Read()).Matches.Count==0,"no unconfirmed bracket");
    d.Seed(ids,scores,5);
    engine.OnlinePhone="phone";
    engine.BeginDivision(d,new());
    Save();
    Check((await Read()).Matches.Single().Rows.Count==3,"QHR");
    while(d.Next!=null){
        var active=engine.ActiveHeat!;
        active.RecordingStopped=true;
        engine.ConfirmOrder(active.Id,active.Version,"clip",active.RunIds.AsEnumerable().Reverse().ToArray());
        Save();
    }
    var completed=await Read();
    host.PublicFields=LiveHost.Disclosure.Names;
    var publicText=await client.GetStringAsync(url);
    var named=JsonSerializer.Deserialize<Board>(publicText,Wire.Json)!.Flights.Single();
    Check(named.Matches.SelectMany(p=>p.Rows).All(r=>r[1].StartsWith("PRIVATE_NAME ")) &&
        named.Starts[0].Rows[0][1]=="PRIVATE_NAME 1" &&
        named.Results[0].Rows.All(r=>r[1].StartsWith("PRIVATE_NAME ")) &&
        !publicText.Contains("PRIVATE_UNIT") && !publicText.Contains("PRIVATE_NOTE"),"names opt-in, numbers retained, other fields excluded");
    host.PublicFields=LiveHost.Disclosure.NamesAndTeams;
    var fullText=await client.GetStringAsync(url);
    var fullBoard=JsonSerializer.Deserialize<Board>(fullText,Wire.Json)!.Flights.Single();
    Check(fullBoard.Starts.Concat(fullBoard.Results).Concat(fullBoard.Matches).SelectMany(p=>p.Rows)
        .All(r=>r[1].StartsWith("PRIVATE_NAME（PRIVATE_UNIT） ")) && !fullText.Contains("PRIVATE_NOTE"),
        "authorized names and teams in starts, results and PK");
    host.PublicFields=LiveHost.Disclosure.Numbers;
    Check(await client.GetStringAsync(url+"?local=1")==fullText && !(await client.GetStringAsync(url)).Contains("PRIVATE_UNIT"),
        "local details never change public disclosure");
    Check(!(await client.GetStringAsync(url)).Contains("PRIVATE_NAME"),"hide names without score changes");
    Check(completed.Results[0].Rows.Count==5 && completed.Matches.Count==2,"QHR to final");
    Check(completed.Matches.All(m=>m.Rows.All(row=>row.Length==3&&!row.Any(x=>x.Contains('.')))),"PK no times");
    var res=await client.GetAsync(url);
    var req=new HttpRequestMessage(HttpMethod.Get,url);
    req.Headers.IfNoneMatch.Add(res.Headers.ETag!);
    Check((await client.SendAsync(req)).StatusCode==HttpStatusCode.NotModified,"unchanged result");
    Check((await client.PostAsync(url,null)).StatusCode==HttpStatusCode.NotFound,"no writes");
    var other=new HttpRequestMessage(HttpMethod.Get,url);
    other.Headers.Host="untrusted.example";
    Check((await client.SendAsync(other)).StatusCode==HttpStatusCode.NotFound,"foreign host denied");
}
await using(var hub=new TimingHub(dir,desktopPreview:true)){
    var url=await hub.ResultsUrl();
    Check(url==await hub.ResultsUrl(),"same desktop link");
    var board=JsonSerializer.Deserialize<Board>(await client.GetStringAsync(url+"snapshot"),Wire.Json)!;
    Check(board.Flights.Single().Results[0].Rows.Count==5,"restart restores standings");
    var probe=new TestUpload();
    var restored=new Publication(dir,config);
    Check(restored.Enabled && restored.LastUpload!=null,"restart keeps consent and receipt");
    await using var publisher=new CloudPublisher(url,key,probe,restored);
    Check(publisher.Url==fixedUrl,"same QR after reopening database");
    if(args is ["--qr-test",var output])
    {
        File.WriteAllBytes(output+".png",MainWindow.LiveQr(publisher));
        File.WriteAllText(output+".txt",publisher.Url);
    }
    var sent=await probe.Posted.Task.WaitAsync(TimeSpan.FromSeconds(12));
    Check(sent.url==publisher.Url+"snapshot"&&sent.url.StartsWith("https://live.snowbaby-sports.online:8443/e/"),"isolated endpoint");
    Check(!sent.body.Contains("PRIVATE_")&&sent.body==await client.GetStringAsync(url+"snapshot"),"retry only public data after outage");
}

var paused=new Publication(dir,config);
paused.SetShowNames(true);
Check(new Publication(dir,config).ShowTeams,"same event remembers display choice");
paused.SetEnabled(false);
var reopen=new Publication(dir,config);
Check(!reopen.Enabled && !reopen.ShowNames && reopen.Id==state.Id,"pause persists without rotating link");
var copy=Path.Combine(dir,"copy");
Directory.CreateDirectory(copy);
File.Copy(Path.Combine(dir,"timing.sqlite"),Path.Combine(copy,"timing.sqlite"));
var otherEvent=new Publication(copy,config);
Check(!otherEvent.Enabled && otherEvent.Id!=state.Id,"copied event cannot inherit consent");
Check(!File.ReadAllText(Directory.GetFiles(config,"*.json").Single()).Contains(key),"no credential on disk");
sealed class SwitchUpload:HttpMessageHandler
{
    public volatile bool Offline;
    public int Failures;
    public volatile string? Body;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken token)
    {
        if(Offline){Interlocked.Increment(ref Failures);throw new HttpRequestException();}
        Body=await req.Content!.ReadAsStringAsync(token);
        return new HttpResponseMessage(HttpStatusCode.NoContent);
    }
}
sealed class TestUpload:HttpMessageHandler
{
    public TaskCompletionSource<(string url,string body)> Posted=new(TaskCreationOptions.RunContinuationsAsynchronously);
    int calls;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken token)
    {
        if(req.Headers.Authorization?.Parameter!=new string('b',64))throw new Exception("Missing token");
        if(++calls==1)throw new HttpRequestException();
        Posted.TrySetResult((req.RequestUri!.ToString(),await req.Content!.ReadAsStringAsync(token)));
        return new HttpResponseMessage(HttpStatusCode.NoContent);
    }
}
