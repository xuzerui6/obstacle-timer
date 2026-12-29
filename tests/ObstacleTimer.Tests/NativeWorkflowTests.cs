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
    public static async Task Run(Action<bool,string> check, bool automatic = false, bool camera = false)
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
            if(camera)
            {
                var team=Enumerable.Range(1,4).Select(i=>hub.AddAthlete(i.ToString(),"test"+i,"").Id).ToArray();
                var group=hub.PrepareHeat(team,"remote",new(10000,RoundingMode.Cut,true),"timy-device",HeatPhase.Knockout);
                var sessionId=hub.Engine.SessionId;
                async Task Send(string type,object data)=>await ws.SendAsync(Encoding.UTF8.GetBytes(Wire.Pack(type,data)),WebSocketMessageType.Text,true,default);
                async Task Ready(long cameraStamp){
                    await Send("nativeStatus",new{sessionId,cameraStamp});
                    for(int n=0;n<100&&!hub.CameraReady(group.Id);n++)await Task.Delay(20);
                    check(hub.CameraReady(group.Id),"paired phone advertises remote recording");
                }
                async Task Block(string id,string? take){
                    try{await hub.ControlCameraAsync(id,take);throw new Exception("unexpected camera command");}
                    catch(DomainException){check(true,"reject stale, duplicate or unsupported camera control");}
                }
                async Task Command(string? take){
                    var result=hub.ControlCameraAsync(group.Id,take);
                    var cmd=await Receive("cameraCommand");
                    check(cmd.GetProperty("heatId").GetString()==group.Id && cmd.GetProperty("action").GetString()==(take==null?"start":"stop"),"camera command targets current heat");
                    await Block(group.Id,take);
                    await Send("cameraReply",new{sessionId,id=cmd.GetProperty("id").GetString(),error=""});
                    await result;
                }
                await Block(group.Id,null);
                await Ready(1234);
                await Block("different",null);
                await Command(null);
                check(!group.RecordingLive&&!hub.CameraReady(group.Id),"ack alone never reports recording or reuses a stale stamp");
                await Post<JsonElement>(http,"/api/native/capture-state",new{deviceId="native-phone",sessionId,heatId=group.Id,captureId="testtake",state="recording",appVersion="0.5.17",revision=1,note=""});
                await Ready(2345);
                await Block(group.Id,null);
                await Block(group.Id,"wrong");
                await Command("testtake");
                check(group.RecordingLive,"stop request waits for actual save");
                return;
            }
            var athlete=hub.AddAthlete("7","native manual","");var heat=hub.PrepareHeat([athlete.Id],"native workflow",new(10000,RoundingMode.Cut,true));
            heatId=heat.Id;hub.ArmHeat(heat.Id);hub.Inject("0001 C0 12:00:00.0000 00");hub.Inject("TIMY: 432100000\r");
            var clock=hub.GetDeviceClock(heat.Start)!;runId=hub.Engine.Members(heat).Single().Id;
            const string epoch = "fixture-epoch";
            long client = clock.HostUs - 1_000_000;
            byte[] key = File.ReadAllBytes(Path.Combine(folder, "sync-proof.key"));
            SignedSyncSample Sample(long t4, long offset)
            {
                string id = Wire.Id();
                long t1 = t4 - 1_000, t2 = t1 + 500 + offset;
                string proof = Convert.ToHexString(HMACSHA256.HashData(key,
                    Encoding.UTF8.GetBytes($"native-epoch-v1|{heat.SessionId}|native-phone|{epoch}|{id}|{t1}|{t2}|{t2}"))).ToLowerInvariant();
                return new(id, t1, t2, t2, t4, proof);
            }
            var samples = Enumerable.Range(0, 100).Select(i => Sample(client + (i - 99) * 500_000L, 1_000_000)).ToArray();
            JsonElement Map(SignedSyncSample[] source)
            {
                long sampled = source.Max(s => s.T4);
                var fit = NativeAutoSync.Estimate(source, sampled)!;
                return JsonSerializer.SerializeToElement(new {
                    sessionId=heat.SessionId,clockEpoch=epoch,sampledClientUs=sampled,algorithm=NativeAutoSync.Algorithm,
                    offsetUs=fit.OffsetUs,rttUs=fit.RttUs,jitterUs=fit.JitterUs,driftPpm=fit.DriftPpm,
                    fitResidualUs=fit.FitResidualUs,sampleSpanUs=fit.SampleSpanUs,driftState=fit.DriftState,samples=fit.Samples
                }, Wire.Json);
            }
            const string recording="workflow-original";
            async Task Register(string id) => await Post<JsonElement>(http,"/api/native/recordings",
                new TimingHub.NativeRecording(id,"native-phone",heat.SessionId,heat.Id,"2026-12-07T00:00:00Z",hub.ComputerId));
            async Task Upload(string kind,object value,string id=recording){byte[] bytes=kind=="video"?(byte[])value:JsonSerializer.SerializeToUtf8Bytes(value,Wire.Json);string sha=Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();using var response=await http.PostAsync($"/api/native/recordings/{id}/{kind}?offset=0&length={bytes.Length}&sha256={sha}",new ByteArrayContent(bytes));response.EnsureSuccessStatusCode();}
            var frames = new {cameraMappingVerified=true,framePtsUs=new long[]{0,8333,50000,9_000_000},frameClientUs=new[]{client,client+8333,client+50000,client+9_000_000}};
            await Register(recording);
            await Upload("video",new byte[]{1,2,3,4,5,6});
            var library = JsonSerializer.Deserialize<JsonElement>(await http.GetStringAsync(
                $"/api/native-view/recordings?reviewLibrary=1&heatId={heat.Id}"),Wire.Json);
            check(library[0].GetProperty("heatId").GetString()==heat.Id &&
                !library[0].GetProperty("automatic").GetBoolean(), "official recording retains its competition heat in the replay library");
            await Upload("frames",frames);
            var map = Map(samples);
            await Upload("alignment",new{version=3,sessionId=heat.SessionId,clockEpoch=epoch,clockImplementation="fixture-auto-v1",
                maps=new[]{map},anchors=new[]{clock},start=heat.Start});
            var fingerprint = new NativeCaptureFingerprint("iPhone17,1","26.1","1.0+20","wide:0:1920x1080",
                "videotoolbox-h264","0.7.13",NativeClockPrecision.Version,"back:120fps",1,1,"off","locked",.5,"locked",1000,1000);
            await Upload("session",new{captureFingerprint=fingerprint});
            check(!(fingerprint with { PcAppVersion=null }).Complete &&
                  !(fingerprint with { MinimumExposureUs=null }).Complete &&
                  (fingerprint with { ExposureMode="measured-unlocked",MaximumExposureUs=1300 }).Complete,
                "missing version or actual exposure cannot produce a complete capture fingerprint");
            var zero=await Post<TimingHub.NativeVideoZero>(http,$"/api/native-view/recordings/{recording}/zeros",new TimingHub.NativeZeroSubmission("native-zero",0,0));
            check(zero.DeviceUs!=null&&zero.Proof!=null&&zero.SyncBounds?.Version==NativeClockPrecision.Version,"native zero retains real PC-issued signed clock samples and audited USB anchor");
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
            var adopted = await Post<ResultRevision>(http,endpoint+"adopt",adopt);
            await Post<ResultRevision>(http,endpoint+"adopt",adopt);
            check(adopted.ManualVideo?.SyncBounds==zero.SyncBounds && adopted.ManualVideo?.Capture?.Fingerprint==fingerprint &&
                adopted.ManualVideo.Capture.Complete, "adoption carries the exact zero bound once and the receipt-backed fingerprint");
            heat=hub.Engine.GetHeat(heatId);run=hub.Engine.Get(runId);
            check(run.Revision==adopt.ExpectedRevision+1&&run.ElapsedUs==review.ElapsedUs&&run.OfficialSource=="manual-video"&&heat.State==HeatState.Closed,"explicit native adoption validates proof and atomically confirms a closed-group result exactly once");
            var closing=JsonSerializer.Deserialize<JsonElement>(await http.GetStringAsync($"/api/native-view/recordings/{recording}/closing-check"),Wire.Json);
            check(closing.GetProperty("unmatchedFinishes").GetArrayLength()==1&&
                closing.GetProperty("reviewList").GetArrayLength()==0&&
                !closing.GetProperty("evidenceGaps").EnumerateArray().Any(item=>item.GetString()!.Contains("截图")),
                "closing check includes unassigned photocell events and accepts intact adopted screenshots");
            await Post<TimingHub.NativeVideoZero>(http,$"/api/native-view/recordings/{recording}/zeros",new TimingHub.NativeZeroSubmission("new-zero",8333,1));
            var zeroReplay = await Post<TimingHub.NativeVideoZero>(http,$"/api/native-view/recordings/{recording}/zeros",new TimingHub.NativeZeroSubmission("native-zero",0,0));
            check(run.Revisions.Last().RequestId==adopted.RequestId && run.Revisions.Last().ElapsedUs==adopted.ElapsedUs && zeroReplay.DeviceUs==zero.DeviceUs && zeroReplay.SyncBounds==zero.SyncBounds &&
                run.Revisions.Last().ManualVideo!.ZeroId==zero.RequestId,"new zero never rewrites an adopted result or its original fixed zero");
            using(var changed=await http.PostAsync(endpoint+"adopt",Json(adopt with{Note="changed"})))check(changed.StatusCode==HttpStatusCode.Conflict,"immutable adoption rejects changed request contents after successful response");
            heat=hub.Engine.GetHeat(heatId);run=hub.Engine.Get(runId);
            var overDuration = await Post<TimingHub.NativeManualReview>(http,$"/api/native-view/recordings/{recording}/reviews",
                reviewRequest with { RequestId="rate-budget-review", ExpectedVersion=1, FramePtsUs=9_000_000 });
            using (var denied = await http.PostAsync(endpoint+"adopt", Json(adopt with { RequestId="rate-budget-adopt", ReviewId=overDuration.RequestId, ExpectedHeatVersion=heat.Version, ExpectedRevision=run.Revision })))
                check(denied.StatusCode==HttpStatusCode.Conflict && overDuration.PrecisionEligible==false && hub.Engine.Get(runId).Revision==adopted.Revision,
                    "a fixed-zero review outside the rate budget never changes the result");
            if (automatic)
            {
                const string steppedRecording = "stepped-original";
                await Register(steppedRecording);
                await Upload("video",new byte[]{1,2,3,4,5,6},steppedRecording);
                await Upload("frames",frames,steppedRecording);
                var steppedSamples = samples.Select((sample,i) => i >= 99 ? Sample(sample.T4, 1_010_000) : sample).ToArray();
                await Upload("alignment",new{version=3,sessionId=heat.SessionId,clockEpoch=epoch,clockImplementation="fixture-auto-v1",
                    maps=new[]{map,Map(steppedSamples)},anchors=new[]{clock},start=heat.Start},steppedRecording);
                string stepped = $"/api/native-view/recordings/{steppedRecording}";
                var unavailable = await Post<TimingHub.NativeVideoZero>(http,stepped+"/zeros",new TimingHub.NativeZeroSubmission("after-step",0,0));
                check(unavailable.SyncBounds==null && unavailable.DeviceUs==null,
                    "a signed step ends the epoch even when a concurrent archived map appears to track");
                var stepReview = await Post<TimingHub.NativeManualReview>(http,stepped+"/reviews",reviewRequest with {
                    RequestId="step-review",ZeroId=unavailable.RequestId,ZeroVersion=unavailable.Version});
                using var blockedStep = await http.PostAsync(endpoint+"adopt",Json(adopt with { RequestId="step-adopt",ReviewId=stepReview.RequestId,ExpectedHeatVersion=heat.Version,ExpectedRevision=run.Revision }));
                check(blockedStep.StatusCode==HttpStatusCode.Conflict && hub.Engine.Get(runId).Revision==adopted.Revision,
                    "a post-step zero cannot support adoption, and the prior result remains unchanged");
            }
            heat=hub.Engine.GetHeat(heatId);run=hub.Engine.Get(runId);
            string csv=Path.Combine(folder,"manual.csv");hub.ExportCsv(csv);check(File.ReadAllText(csv).Contains("manual-video")&&File.ReadAllText(csv).Contains(review.RequestId),"CSV exports adopted source and native review identity together");
            var revoke=adopt with{RequestId="revoke-native",ExpectedHeatVersion=heat.Version,ExpectedRevision=run.Revision,Note="wrong finish"};
            await Post<ResultRevision>(http,endpoint+"revoke",revoke);check(run.ElapsedUs==null&&run.Revision==adopt.ExpectedRevision+2,"explicit revoke preserves prior native proof without selecting a backup automatically");
            hub.ReopenHeat(heatId,heat.Version,"explicit status correction");
            hub.SetStatus(runId,RunState.Dnf,"did not finish",heat.Version,run.Revision);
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
            using(var archive=JsonDocument.Parse(File.ReadAllBytes(audit)))
                check(archive.RootElement.GetProperty("captureFingerprints").EnumerateArray().Any(row =>
                    row.GetProperty("recordingId").GetString()==recording && row.GetProperty("evidence").GetProperty("complete").GetBoolean()),
                    "audit export carries the receipt-backed native configuration fingerprint");
            string capturePath=Path.Combine(folder,"native-recordings",recording,"session.json");
            byte[] receivedCapture=File.ReadAllBytes(capturePath);
            File.WriteAllBytes(capturePath,JsonSerializer.SerializeToUtf8Bytes(new{captureFingerprint=fingerprint with{FormatId=null}},Wire.Json));
            using(var incomplete=await http.PostAsync(endpoint+"adopt",Json(command with{RequestId="incomplete-fingerprint",ExpectedHeatVersion=heat.Version,ExpectedRevision=run.Revision})))
                check(incomplete.StatusCode==HttpStatusCode.Conflict && hub.Engine.Get(runId).Revisions.Last().RequestId==command.RequestId,
                    "a missing or receipt-mismatched capture fingerprint cannot support a new adoption");
            File.WriteAllBytes(capturePath,receivedCapture);
            heat=hub.Engine.GetHeat(heatId);run=hub.Engine.Get(runId);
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

