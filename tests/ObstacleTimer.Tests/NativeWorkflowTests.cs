using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ObstacleTimer.Core;
using ObstacleTimer.Desktop;

internal static class NativeWorkflowTests
{
    public static async Task Run(Action<bool,string> check, bool automatic = false)
    {
        string folder=Path.Combine(Path.GetTempPath(),"native-workspace-"+Wire.Id()),runId="",heatId="";
        var pending=new List<Task>();
        static StringContent Json(object x)=>new(JsonSerializer.Serialize(x,Wire.Json),Encoding.UTF8,"application/json");
        static async Task<T> Post<T>(HttpClient http,string path,object x){using var r=await http.PostAsync(path,Json(x));if(!r.IsSuccessStatusCode)throw new Exception(path+": "+await r.Content.ReadAsStringAsync());return JsonSerializer.Deserialize<T>(await r.Content.ReadAsStringAsync(),Wire.Json)!;}
        int port=TestPorts.Pair();
        await using(var hub=new TimingHub(folder,port,true)){
            await hub.StartAsync();
            using var http=new HttpClient(new HttpClientHandler{ServerCertificateCustomValidationCallback=(_,_,_,_)=>true}){BaseAddress=new Uri($"https://127.0.0.1:{port+1}")};
            var paired=await Post<JsonElement>(http,"/api/pair",new{secret=hub.PairSecret,deviceId="native-phone"});
            http.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",paired.GetProperty("token").GetString());
            using var ws=new ClientWebSocket();ws.Options.RemoteCertificateValidationCallback=(_,_,_,_)=>true;
            await ws.ConnectAsync(new Uri($"wss://127.0.0.1:{port+1}/api/ws?access_token={http.DefaultRequestHeaders.Authorization.Parameter}"),default);
            async Task<JsonElement> Receive(string type){using var cancel=new CancellationTokenSource(10000);while(true){using var body=new MemoryStream();WebSocketReceiveResult part;do{var b=new byte[65536];part=await ws.ReceiveAsync(b,cancel.Token);body.Write(b,0,part.Count);}while(!part.EndOfMessage);using var doc=JsonDocument.Parse(body.ToArray());if(doc.RootElement.GetProperty("type").GetString()==type)return doc.RootElement.GetProperty("data").Clone();}}
            await Receive("state");
            var athlete=hub.AddAthlete("7","native manual","");var heat=hub.PrepareHeat([athlete.Id],"native workflow",new(10000,RoundingMode.Cut,true));
            heatId=heat.Id;hub.ArmHeat(heat.Id);hub.Inject("0001 C0 12:00:00.0000 00");hub.Inject("TIMY: 432100000\r");
            var clock=hub.GetDeviceClock(heat.Start)!;runId=hub.Engine.Members(heat).Single().Id;
            var samples=new List<SignedSyncSample>();
            for(int i=0;i<5;i++){
                string id=Wire.Id();long t1=Wire.NowUs()-1000000;
                await ws.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new{type="sync",data=new{id,t1}},Wire.Json)),WebSocketMessageType.Text,true,default);
                var d=await Receive("sync");long t2=d.GetProperty("t2").GetInt64(),t3=d.GetProperty("t3").GetInt64();
                samples.Add(new(id,t1,t2,t3,t1+t3-t2+2000,d.GetProperty("proof").GetString()!));
            }
            var offsets=samples.Select(s=>((double)s.T2-s.T1+s.T3-s.T4)/2).Order().ToArray();double offset=offsets[2];
            long client=(long)Math.Floor(clock.HostUs-offset+.5);
            const string recording="workflow-original";
            await Post<JsonElement>(http,"/api/native/recordings",new TimingHub.NativeRecording(recording,"native-phone",heat.SessionId,heat.Id,"2026-12-07T00:00:00Z"));
            async Task Upload(string kind,object value){byte[] bytes=kind=="video"?(byte[])value:JsonSerializer.SerializeToUtf8Bytes(value,Wire.Json);string sha=Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();using var response=await http.PostAsync($"/api/native/recordings/{recording}/{kind}?offset=0&length={bytes.Length}&sha256={sha}",new ByteArrayContent(bytes));response.EnsureSuccessStatusCode();}
            await Upload("video",new byte[]{1,2,3,4,5,6});
            await Upload("frames",new{cameraMappingVerified=true,framePtsUs=new long[]{0,8333,50000},frameClientUs=new[]{client,client+8333,client+50000}});
            if(automatic){
                long sampled=samples.Max(s=>s.T4);var fit=NativeAutoSync.Estimate(samples,sampled)!;
                await Upload("alignment",new{version=3,sessionId=heat.SessionId,clockImplementation="fixture-auto-v1",maps=new[]{new{
                    sessionId=heat.SessionId,sampledClientUs=sampled,algorithm=NativeAutoSync.Algorithm,offsetUs=fit.OffsetUs,
                    rttUs=fit.RttUs,jitterUs=fit.JitterUs,driftPpm=fit.DriftPpm,fitResidualUs=fit.FitResidualUs,
                    sampleSpanUs=fit.SampleSpanUs,driftState=fit.DriftState,samples=fit.Samples}},anchors=new[]{clock},start=heat.Start});
            }else await Upload("alignment",new{version=2,sessionId=heat.SessionId,clockImplementation="fixture",maps=new[]{new{sessionId=heat.SessionId,sampledClientUs=client,offsetUs=offset,rttUs=2000,jitterUs=offsets[^1]-offsets[0],samples}},anchors=new[]{clock},start=heat.Start});
            var zero=await Post<TimingHub.NativeVideoZero>(http,$"/api/native-view/recordings/{recording}/zeros",new TimingHub.NativeZeroSubmission("native-zero",0,0));
            check(zero.DeviceUs!=null&&zero.Proof!=null,"native zero retains real PC-issued signed clock samples and audited USB anchor");
            var reviewRequest=new TimingHub.NativeReviewSubmission("native-review",runId,8333,0,"finish",Convert.ToBase64String([255,216,3,4,255,217]),zero.RequestId,zero.Version);
            var review=await Post<TimingHub.NativeManualReview>(http,$"/api/native-view/recordings/{recording}/reviews",reviewRequest);
            var run=hub.Engine.Get(runId);check(run.ElapsedUs==null&&run.Revision==0,"saving a native screenshot alone never adopts a score");
            var capture=new TimingHub.NativeCaptureState(recording,"native-phone",heat.SessionId,heat.Id,"recording",2,"","0.5.0");
            await Post<JsonElement>(http,"/api/native/capture-state",capture);
            check(heat.RecordingLive,"native lifecycle updates recording flags without requiring browser recording IDs");
            hub.Inject("0001 C1 12:00:11.0000 00");
            hub.CloseHeatForReview(heat.Id,heat.Version,"group finished, review later");
            var session=await http.GetStringAsync("/api/native/session");check(session.Contains(recording)&&session.Contains("stopRequests"),"closed group retains a capture-scoped stop request");
            await Post<JsonElement>(http,"/api/native/capture-state",capture with{State="saved",Revision=4});
            await Post<JsonElement>(http,"/api/native/capture-state",capture with{State="stopping",Revision=3});
            check(heat.RecordingSaveConfirmed&&!heat.RecordingLive,"late stopping callback cannot revive an acknowledged saved capture");
            using(var conflict=await http.PostAsync("/api/native/capture-state",Json(capture with{State="recording",Revision=5})))check(conflict.StatusCode==HttpStatusCode.Conflict,"a higher version cannot reopen a terminal capture");
            heat=hub.Engine.GetHeat(heatId);run=hub.Engine.Get(runId);
            var adopt=new ManualResultCommand("native-adopt",heat.Id,runId,heat.Version,run.Revision,review.RequestId,"");
            string endpoint=$"/api/native-view/heats/{heat.Id}/manual-results/";
            await Post<ResultRevision>(http,endpoint+"adopt",adopt);
            await Post<ResultRevision>(http,endpoint+"adopt",adopt);
            heat=hub.Engine.GetHeat(heatId);run=hub.Engine.Get(runId);
            check(run.Revision==adopt.ExpectedRevision+1&&run.ElapsedUs==review.ElapsedUs&&run.OfficialSource=="manual-video"&&heat.State==HeatState.Closed,"explicit native adoption validates proof and atomically confirms a closed-group result exactly once");
            var closing=JsonSerializer.Deserialize<JsonElement>(await http.GetStringAsync($"/api/native-view/recordings/{recording}/closing-check"),Wire.Json);
            check(closing.GetProperty("unmatchedFinishes").GetArrayLength()==1&&
                closing.GetProperty("reviewList").GetArrayLength()==0&&
                !closing.GetProperty("evidenceGaps").EnumerateArray().Any(item=>item.GetString()!.Contains("截图")),
                "closing check includes unassigned photocell events and accepts intact adopted screenshots");
            await Post<TimingHub.NativeVideoZero>(http,$"/api/native-view/recordings/{recording}/zeros",new TimingHub.NativeZeroSubmission("new-zero",8333,1));
            check(run.Revision==adopt.ExpectedRevision+1&&run.Revisions.Last().ManualVideo!.ZeroId==zero.RequestId,"new zero never rewrites an adopted result's frozen evidence");
            using(var changed=await http.PostAsync(endpoint+"adopt",Json(adopt with{Note="changed"})))check(changed.StatusCode==HttpStatusCode.Conflict,"immutable adoption rejects changed request contents after successful response");
            heat=hub.Engine.GetHeat(heatId);run=hub.Engine.Get(runId);
            string csv=Path.Combine(folder,"manual.csv");hub.ExportCsv(csv);check(File.ReadAllText(csv).Contains("manual-video")&&File.ReadAllText(csv).Contains(review.RequestId),"CSV exports adopted source and native review identity together");
            var revoke=adopt with{RequestId="revoke-native",ExpectedHeatVersion=heat.Version,ExpectedRevision=run.Revision,Note="wrong finish"};
            await Post<ResultRevision>(http,endpoint+"revoke",revoke);check(run.ElapsedUs==null&&run.Revision==adopt.ExpectedRevision+2,"explicit revoke preserves prior native proof without selecting a backup automatically");
            hub.ReopenHeat(heatId,heat.Version,"explicit status correction");
            hub.SetStatus(runId,RunState.Dnf,"did not finish");
            hub.CloseHeatForReview(heatId,heat.Version,"status checked");
            var command=adopt with{RequestId="terminal-adopt",ExpectedHeatVersion=heat.Version,ExpectedRevision=run.Revision};
            using(var blocked=await http.PostAsync(endpoint+"adopt",Json(command)))check(blocked.StatusCode==HttpStatusCode.Conflict&&hub.Engine.Get(runId).State==RunState.Dnf,"native adoption cannot restore a terminal runner implicitly");
            heat=hub.Engine.GetHeat(heatId);run=hub.Engine.Get(runId);
            command=command with{RequestId="explicit-restore",Note="judge restored runner"};
            await Post<ResultRevision>(http,endpoint+"restore",command);
            command=command with{RequestId="restored-adopt",ExpectedHeatVersion=heat.Version,ExpectedRevision=run.Revision};
            await Post<ResultRevision>(http,endpoint+"adopt",command);
            check(run.State==RunState.Confirmed&&run.Revisions.Count>=5,"explicit restore and readoption each preserve separate audit revisions");
            string audit=Path.Combine(folder,"audit.json");hub.ExportAudit(audit);
            check(File.ReadAllText(audit).Contains("native-review")&&File.ReadAllText(audit).Contains("explicit-restore"),"JSON audit preserves adopted evidence and explicit status restoration history");
            string backup=hub.BackupWorkspace();
            check(File.Exists(Path.Combine(backup,"timing.sqlite"))&&File.Exists(Path.Combine(backup,"timing.sync-proof.key")),"idle database snapshot includes the matching clock-proof key and discloses separate original archive");
            string original=Path.Combine(folder,"native-recordings",recording,"video.mp4");File.WriteAllBytes(original,[7,8,9,4,5,6]);
            using(var corrupted=await http.PostAsync(endpoint+"adopt",Json(command with{RequestId="tampered-original",ExpectedHeatVersion=heat.Version,ExpectedRevision=run.Revision})))
                check(corrupted.StatusCode==HttpStatusCode.Conflict,"changed original cannot be newly adopted even when upload receipt and frame metadata still exist");
            File.Delete(Path.Combine(folder,"native-recordings",recording,"desktop-reviews",review.RequestId+".jpg"));
            var missingImage=JsonSerializer.Deserialize<JsonElement>(await http.GetStringAsync($"/api/native-view/recordings/{recording}/closing-check"),Wire.Json);
            check(missingImage.GetProperty("evidenceGaps").EnumerateArray().Any(item=>item.GetString()!.Contains("截图缺失"))&&
                run.State==RunState.Confirmed,"closing check reports a lost adopted screenshot without changing official results");
            ws.Abort();
        }
        await using(var restarted=new TimingHub(folder,TestPorts.Pair(),true)){
            check(restarted.Engine.Get(runId).OfficialSource=="manual-video"&&restarted.Engine.Get(runId).Revisions.Last().ManualVideo!=null,"restarting retains the adopted native result, independent of current clock session");
        }
    }
}

