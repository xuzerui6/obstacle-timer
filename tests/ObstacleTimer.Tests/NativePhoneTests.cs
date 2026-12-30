using System.Net;
using System.Net.WebSockets;
using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ObstacleTimer.Core;
using ObstacleTimer.Desktop;

internal static class NativePhoneTests
{
    public static async Task Run(Action<bool,string> check)
    {
        string folder=Path.Combine(Path.GetTempPath(),"Obstacle-native-"+Wire.Id());int port=TestPorts.Pair();
        var manifest=new TimingHub.NativeRecording("native-recording","phone","",null,"2026-12-06T00:00:00Z");
        byte[] video=Encoding.UTF8.GetBytes("synthetic original bytes for resume");string hash=Convert.ToHexString(SHA256.HashData(video)).ToLowerInvariant();
        static StringContent Json(object value)=>new(JsonSerializer.Serialize(value,Wire.Json),Encoding.UTF8,"application/json");
        static async Task<string> Pair(HttpClient client,TimingHub hub,string device){using var r=await client.PostAsync("/api/pair",Json(new{secret=hub.PairSecret,deviceId=device}));r.EnsureSuccessStatusCode();return JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.GetProperty("token").GetString()!;}
        static async Task<JsonElement> State(HttpClient client,string path)=>JsonDocument.Parse(await client.GetStringAsync(path)).RootElement.Clone();
        async Task<HttpResponseMessage> Chunk(HttpClient client,int offset,int count,string? sha=null)=>await client.PostAsync($"/api/native/recordings/native-recording/video?offset={offset}&length={video.Length}&sha256={sha??hash}",new ByteArrayContent(video[offset..(offset+count)]));
        await using(var hub=new TimingHub(folder,port,true)){
            await hub.StartAsync();using var client=new HttpClient{BaseAddress=new Uri($"http://127.0.0.1:{port}")};
            using(var denied=await client.GetAsync("/api/native/session"))check(denied.StatusCode==HttpStatusCode.Unauthorized,"native transport and upload APIs require the paired token");
            string other=await Pair(client,hub,"other");client.DefaultRequestHeaders.Authorization=new("Bearer",await Pair(client,hub,"phone"));
            var session=await State(client,"/api/native/session");check(session.GetProperty("protocol").GetInt32()==1&&session.GetProperty("transport").GetProperty("kind").GetString()!="usb-ethernet","loopback simulation is never mislabeled as a verified USB cable");
            hub.Engine.OnlinePhone="phone";var athlete=hub.AddAthlete("N","native fixture","");var heat=hub.PrepareHeat([athlete.Id],"native fixture",new(10000,RoundingMode.Cut,true));
            manifest=manifest with{SessionId=hub.Engine.SessionId,HeatId=heat.Id};
            var unassociated=manifest with {RecordingId="unassociated-original",HeatId=null,ComputerId=hub.ComputerId};
            using(var rejected=await client.PostAsync("/api/native/recordings",Json(unassociated with {ComputerId="different-pc"})))
                check(rejected.StatusCode==HttpStatusCode.Conflict,"unassociated upload rejects another PC even with a valid current session and token");
            using(var rejected=await client.PostAsync("/api/native/recordings",Json(unassociated with {SessionId="other-pc-session",ComputerId=null})))
                check(rejected.StatusCode==HttpStatusCode.Conflict && !Directory.Exists(Path.Combine(folder,"native-recordings",unassociated.RecordingId)),
                    "an unassociated legacy original cannot create an upload or receipt in a foreign session");
            using(var accepted=await client.PostAsync("/api/native/recordings",Json(unassociated))) accepted.EnsureSuccessStatusCode();
            using(var registered=await client.PostAsync("/api/native/recordings",Json(manifest)))check(registered.IsSuccessStatusCode,"native original registers its immutable heat and owner");
            using(var duplicate=await client.PostAsync("/api/native/recordings",Json(manifest)))check(duplicate.IsSuccessStatusCode,"repeated original registration is idempotent");
            using(var conflict=await client.PostAsync("/api/native/recordings",Json(manifest with{HeatId=null})))check(conflict.StatusCode==HttpStatusCode.Conflict,"same recording ID cannot silently change its heat association");
            using(var part=await Chunk(client,0,10))check(part.IsSuccessStatusCode,"original starts uploading independently of result submission");
            var checkpoint=await State(client,"/api/native/recordings/native-recording/video");check(checkpoint.GetProperty("offset").GetInt64()==10&&!checkpoint.GetProperty("complete").GetBoolean(),"partial original acknowledges only durable bytes");
            using(var conflict=await Chunk(client,10,1,new string('0',64)))check(conflict.StatusCode==HttpStatusCode.Conflict,"changed original hash conflicts without overwriting the partial");
            using var foreign=new HttpClient{BaseAddress=client.BaseAddress};foreign.DefaultRequestHeaders.Authorization=new("Bearer",other);
            using(var denied=await foreign.GetAsync("/api/native/recordings/native-recording/video"))check(denied.StatusCode==HttpStatusCode.Conflict,"another paired phone cannot read or overwrite the original checkpoint");
            using var preview=new HttpRequestMessage(HttpMethod.Post,"/api/native/preview?sessionId="+hub.Engine.SessionId+"&clientUs=12345"){Content=new ByteArrayContent([255,216,1,2,255,217])};
            using(var sent=await client.SendAsync(preview))check(sent.IsSuccessStatusCode,"paired native camera can publish a bounded live preview frame");
            using(var frame=await client.GetAsync("/api/native-view/preview"))check(frame.IsSuccessStatusCode&&frame.Content.Headers.ContentType?.MediaType=="image/jpeg","local desktop viewer receives the native preview without a WebRTC offer");
            using var spoof=new HttpRequestMessage(HttpMethod.Get,"/api/native-view/preview");spoof.Headers.Host="192.0.2.1:"+port;
            using(var denied=await client.SendAsync(spoof))check(denied.StatusCode==HttpStatusCode.Forbidden,"native preview rejects non-loopback Host rebinding");
            using var origin=new HttpRequestMessage(HttpMethod.Get,"/api/native-view/recordings");origin.Headers.Add("Origin","https://unrelated.invalid");
            using(var denied=await client.SendAsync(origin))check(denied.StatusCode==HttpStatusCode.Forbidden,"untrusted origins cannot browse local race originals");
            check(hub.Engine.Members(heat).Single().Revision==0&&hub.Engine.Members(heat).Single().ElapsedUs==null,"preview and original transfer never generate or alter timing results");
            var capture = new TimingHub.NativeCaptureState(manifest.RecordingId, manifest.DeviceId, manifest.SessionId, heat.Id,
                "recording", 1, "", Wire.AppVersion);
            using (var active = await client.PostAsync("/api/native/capture-state", Json(capture))) active.EnsureSuccessStatusCode();
            hub.CloseHeatForReview(heat.Id,heat.Version,"fixture complete");
            var waiting = await State(client,"/api/native/session");
            check(waiting.GetProperty("stopRequests")[0].GetProperty("captureId").GetString()==manifest.RecordingId,
                "close for review requests stop for the exact capture without issuing an upload receipt");
            using (var saved = await client.PostAsync("/api/native/capture-state", Json(capture with { State = "saved", Revision = 2 })))
                saved.EnsureSuccessStatusCode();
            check((await State(client,"/api/native/session")).GetProperty("stopRequests").GetArrayLength()==0,
                "phone save acknowledges stop and leaves the original available for resumed transfer");
        }
        await using(var hub=new TimingHub(folder,port,true)){
            await hub.StartAsync();using var client=new HttpClient{BaseAddress=new Uri($"http://127.0.0.1:{port}")};client.DefaultRequestHeaders.Authorization=new("Bearer",await Pair(client,hub,"phone"));
            using(var registered=await client.PostAsync("/api/native/recordings",Json(manifest)))check(registered.IsSuccessStatusCode,"closed prior-session recording resumes after PC restart with the same phone identity");
            var checkpoint=await State(client,"/api/native/recordings/native-recording/video");check(checkpoint.GetProperty("offset").GetInt64()==10,"partial original checkpoint survives PC restart");
            string originalDirectory = Path.Combine(folder,"native-recordings",manifest.RecordingId);
            // Simulate a power loss once the remaining bytes reach disk, before hash and rename.
            await using (var append = new FileStream(Path.Combine(originalDirectory,"video.mp4.part"),FileMode.Append))
                await append.WriteAsync(video.AsMemory(10));
            using(var done=await client.GetAsync("/api/native/recordings/native-recording/video"))
                check(done.IsSuccessStatusCode,"checkpoint finalizes a full-length partial after restart");
            // Discard the first receipt. Querying again must return the durable confirmation.
            checkpoint=await State(client,"/api/native/recordings/native-recording/video");check(checkpoint.GetProperty("complete").GetBoolean()&&checkpoint.GetProperty("offset").GetInt64()==video.Length,"computer confirms original only after SHA256 verification");
            using(var replay=await Chunk(client,0,10))check(replay.IsSuccessStatusCode,"replayed completed chunks do not append duplicate bytes");
            using(var original=await client.GetAsync("/api/native-view/recordings/native-recording/video"))check((await original.Content.ReadAsByteArrayAsync()).SequenceEqual(video),"local playback serves the exact verified original");
            var list=await State(client,"/api/native-view/recordings?heatId="+manifest.HeatId);check(list.GetArrayLength()==1&&list[0].GetProperty("videoComplete").GetBoolean()&&!list[0].GetProperty("timeEvidenceComplete").GetBoolean(),"original transfer and timing-evidence receipt have separate completion states");
            async Task UploadJson(string kind,object data){byte[] body=JsonSerializer.SerializeToUtf8Bytes(data,Wire.Json);string sha=Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant();using var uploaded=await client.PostAsync($"/api/native/recordings/native-recording/{kind}?offset=0&length={body.Length}&sha256={sha}",new ByteArrayContent(body));uploaded.EnsureSuccessStatusCode();}
            await UploadJson("frames",new{cameraMappingVerified=true,framePtsUs=new long[]{0,8333,16667},frameClientUs=new long[]{1000000,1008333,1016667}});
            using(var framesOnly=await client.GetAsync("/api/native-view/recordings/native-recording/timing")){framesOnly.EnsureSuccessStatusCode();var data=JsonDocument.Parse(await framesOnly.Content.ReadAsStringAsync()).RootElement;check(data.GetProperty("frames").GetProperty("framePtsUs").GetArrayLength()==3&&data.GetProperty("alignment").ValueKind==JsonValueKind.Null,"manual frame index remains available while clock alignment is missing; elapsed cannot be fabricated");}
            await UploadJson("alignment",new{version=2,sessionId=manifest.SessionId,maps=new[]{new{sessionId=manifest.SessionId,sampledClientUs=1000000,offsetUs=100000,rttUs=1000,jitterUs=0,samples=new[]{1,2,3,4,5}}},anchors=new[]{new{sessionId=manifest.SessionId,hostUs=1100000,deviceTimeUs=43200000000L}}});
            var run=hub.Engine.Runs.Single();
            string heatId=manifest.HeatId!;
            var linkedHeat=hub.Engine.GetHeat(heatId);
            var previousStart=linkedHeat.Start;
            try
            {
                linkedHeat.Start=TimyParser.Parse("0001 C0 12:00:00.0000 00","device","wire",1000)!;
                var projection=await State(client,"/api/native-view/recordings/native-recording/timing");
                check(projection.GetProperty("alignment").GetProperty("start").GetProperty("eventId").GetString()==linkedHeat.Start.EventId,
                    "replay navigation uses linked Timy start when phone archived no start");
            }
            finally { linkedHeat.Start=previousStart; }
            var before=hub.ReadFieldStatus(heatId);
            check(before.PendingReview==1&&before.PendingAdoption==0,"unjudged runner counts once in the desktop list");
            var closingBefore=await State(client,"/api/native-view/recordings/native-recording/closing-check");
            check(closingBefore.GetProperty("heatId").GetString()==heatId&&
                closingBefore.GetProperty("reviewList")[0].GetProperty("state").GetString()=="待判"&&
                closingBefore.GetProperty("evidenceGaps").GetArrayLength()>0,
                "read-only closing check includes the current heat's unjudged runner and missing evidence");
            hub.Changed += () => throw new InvalidOperationException("synthetic notification failure");
            var request=new TimingHub.NativeReviewSubmission("manual-fixture",run.Id,8333,0,"manual finish",Convert.ToBase64String([255,216,1,2,255,217]));
            using(var saved=await client.PostAsync("/api/native-view/recordings/native-recording/reviews",Json(request))){saved.EnsureSuccessStatusCode();var row=JsonDocument.Parse(await saved.Content.ReadAsStringAsync()).RootElement;check(row.GetProperty("deviceUs").GetInt64()==43200008333L&&row.GetProperty("elapsedUs").ValueKind==JsonValueKind.Null,"manual review uses exact archived frame clock and never invents a missing start");}
            using(var repeated=await client.PostAsync("/api/native-view/recordings/native-recording/reviews",Json(request)))
                check(repeated.IsSuccessStatusCode&&JsonDocument.Parse(await repeated.Content.ReadAsStringAsync()).RootElement.GetProperty("version").GetInt32()==1,
                    "a failed observer leaves the saved judgment and its idempotent receipt intact");
            var after=hub.ReadFieldStatus(heatId);
            check(after.PendingReview==0&&after.PendingAdoption==1&&after.ReviewList.Single().RunId==run.Id,
                "desktop pending counts and runner list switch together after the committed review");
            int heatVersion=hub.Engine.GetHeat(heatId).Version;
            var closingSaved=await State(client,"/api/native-view/recordings/native-recording/closing-check");
            var reviewWorkspace=await State(client,"/api/native-view/recordings/native-recording/reviews");
            check(closingSaved.GetProperty("reviewList")[0].GetProperty("state").GetString()=="待采用"&&
                reviewWorkspace.GetProperty("reviewList").GetRawText()==closingSaved.GetProperty("reviewList").GetRawText()&&
                closingSaved.GetProperty("unmatchedFinishes").GetArrayLength()==0&&hub.Engine.GetHeat(heatId).Version==heatVersion,
                "the workspace and read-only closing check reuse the status roster without changing heat versions");
            run.State=RunState.Dnf;
            check(hub.ReadFieldStatus(heatId).ReviewList.Count==0,"terminal runners are excluded from the pending counts");
            using(var conflict=await client.PostAsync("/api/native-view/recordings/native-recording/reviews",Json(request with{FramePtsUs=16667})))check(conflict.StatusCode==HttpStatusCode.Conflict,"immutable manual request cannot silently change frames");
            using(var stale=await client.PostAsync("/api/native-view/recordings/native-recording/reviews",Json(request with{RequestId="manual-stale"})))check(stale.StatusCode==HttpStatusCode.Conflict,"manual correction rejects a stale version");
            using(var corrected=await client.PostAsync("/api/native-view/recordings/native-recording/reviews",Json(request with{RequestId="manual-corrected",ExpectedVersion=1,FramePtsUs=16667})))check(corrected.IsSuccessStatusCode,"manual correction appends the new selected frame");
            var manual=await State(client,"/api/native-view/recordings/native-recording/reviews");check(manual.GetProperty("reviews").GetArrayLength()==2&&run.State==RunState.Dnf&&run.ElapsedUs==null,"manual evidence retains history without torso detection, changing DNF or adopting an official time");
            var zeroRequest=new TimingHub.NativeZeroSubmission("zero-fixture",8333,0);
            var zeroPath="/api/native-view/recordings/native-recording/zeros";
            using(var saved=await client.PostAsync(zeroPath,Json(zeroRequest))){saved.EnsureSuccessStatusCode();var z=JsonDocument.Parse(await saved.Content.ReadAsStringAsync()).RootElement;
                check(z.GetProperty("deviceUs").GetInt64()==43200008333L&&z.GetProperty("proof").GetProperty("frameClientUs").GetInt64()==1008333&&z.GetProperty("timingEvidenceHash").GetString()!.Length==64&&!z.TryGetProperty("syncBounds",out _),"zero frame freezes its historical T0, archived mapping/USB proof and evidence hash, not replay-current clock");}
            using(var repeated=await client.PostAsync(zeroPath,Json(zeroRequest)))check(repeated.IsSuccessStatusCode,"zero request replay is idempotent");
            using(var conflict=await client.PostAsync(zeroPath,Json(zeroRequest with{FramePtsUs=16667})))
                check(conflict.StatusCode==HttpStatusCode.Conflict&&JsonDocument.Parse(await conflict.Content.ReadAsStringAsync()).RootElement.GetProperty("reason").GetString()=="request-content-conflict",
                    "changed content under the same zero request ID has its own conflict reason");
            using var judgeTwo=new HttpClient{BaseAddress=client.BaseAddress};
            async Task ExpectStale(TimingHub.NativeZeroSubmission submission,bool same,long currentPts)
            {
                using var response=await judgeTwo.PostAsync(zeroPath,Json(submission));
                var rejection=JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
                check(response.StatusCode==HttpStatusCode.Conflict&&rejection.GetProperty("reason").GetString()=="version-stale"&&
                    rejection.GetProperty("sameBasis").GetBoolean()==same&&rejection.GetProperty("current").GetProperty("framePtsUs").GetInt64()==currentPts,
                    $"competing zero {submission.RequestId} returns the current frame and same-basis decision");
            }
            await ExpectStale(zeroRequest with{RequestId="zero-same"},true,8333);
            await ExpectStale(zeroRequest with{RequestId="zero-other",FramePtsUs=0},false,8333);
            var zeroReview=request with{RequestId="manual-fixed-zero",ExpectedVersion=2,FramePtsUs=16667,ZeroId="zero-fixture",ZeroVersion=1};
            using(var saved=await client.PostAsync("/api/native-view/recordings/native-recording/reviews",Json(zeroReview))){saved.EnsureSuccessStatusCode();var row=JsonDocument.Parse(await saved.Content.ReadAsStringAsync()).RootElement;
                check(row.GetProperty("deviceUs").GetInt64()==43200016667L&&row.GetProperty("relativeUs").GetInt64()==8334&&row.GetProperty("zeroDeviceUs").GetInt64()==43200008333L&&row.GetProperty("timingMethod").GetString()=="fixed-zero-pts-v1","manual judgment pins the zero version and uses actual PTS delta rather than a frame-count estimate");}
            using(var changed=await client.PostAsync(zeroPath,Json(new TimingHub.NativeZeroSubmission("zero-new",16667,1))))check(changed.IsSuccessStatusCode,"changing zero appends a version without overwriting its predecessor");
            await ExpectStale(zeroRequest with{RequestId="zero-second-race",ExpectedVersion=1},false,16667);
            using(var lost=await judgeTwo.PostAsync(zeroPath,Json(new TimingHub.NativeZeroSubmission("zero-new",16667,1))))
                check(lost.IsSuccessStatusCode&&JsonDocument.Parse(await lost.Content.ReadAsStringAsync()).RootElement.GetProperty("version").GetInt32()==2,
                    "lost zero response replays the original ID and content even after its expected version is stale");
            using(var replay=await client.PostAsync("/api/native-view/recordings/native-recording/reviews",Json(zeroReview)))check(replay.IsSuccessStatusCode,"queued review retains its frozen old zero after a newer origin is chosen");
            using(var forged=await client.PostAsync("/api/native-view/recordings/native-recording/reviews",Json(zeroReview with{RequestId="wrong-zero",ExpectedVersion=3,ZeroVersion=2})))check(forged.StatusCode==HttpStatusCode.Conflict,"review cannot mix origin identity and version");
            manual=await State(client,"/api/native-view/recordings/native-recording/reviews");
            check(manual.GetProperty("reviews").GetArrayLength()==3&&manual.GetProperty("reviews")[0].GetProperty("deviceUs").GetInt64()==43200008333L&&run.State==RunState.Dnf&&run.ElapsedUs==null,"origin changes preserve legacy reviews, DNF and adopted results");
            var zeros=await State(client,zeroPath);check(zeros.GetArrayLength()==2,"repeated immutable zero requests never append another version");
            using(var notFrame=await client.PostAsync(zeroPath,Json(new TimingHub.NativeZeroSubmission("zero-not-frame",12345,2))))check(notFrame.StatusCode==HttpStatusCode.PreconditionFailed&&JsonDocument.Parse(await notFrame.Content.ReadAsStringAsync()).RootElement.GetProperty("reason").GetString()=="evidence-precondition","frame outside archived evidence has a distinct precondition response");
            using(var registered=await client.PostAsync("/api/native/recordings",Json(manifest with{RecordingId="pending-clock"})))registered.EnsureSuccessStatusCode();
            byte[] pendingFrames=JsonSerializer.SerializeToUtf8Bytes(new{cameraMappingVerified=true,framePtsUs=new long[]{0,8333},frameClientUs=new long[]{1000000,1008333}},Wire.Json);
            foreach(var part in new[]{(kind:"video",bytes:video),(kind:"frames",bytes:pendingFrames)}){
                string sha=Convert.ToHexString(SHA256.HashData(part.bytes)).ToLowerInvariant();
                using var uploaded=await client.PostAsync($"/api/native/recordings/pending-clock/{part.kind}?offset=0&length={part.bytes.Length}&sha256={sha}",new ByteArrayContent(part.bytes));uploaded.EnsureSuccessStatusCode();
            }
            using(var pending=await client.PostAsync("/api/native-view/recordings/pending-clock/zeros",Json(new TimingHub.NativeZeroSubmission("pending-zero",0,0)))){
                pending.EnsureSuccessStatusCode();var row=JsonDocument.Parse(await pending.Content.ReadAsStringAsync()).RootElement;check(row.GetProperty("deviceUs").ValueKind==JsonValueKind.Null,"missing archived alignment stores a pending zero, not the live device clock");}
            var pendingReview=request with{RequestId="pending-review",FramePtsUs=8333,ExpectedVersion=0,ZeroId="pending-zero",ZeroVersion=1};
            using(var saved=await client.PostAsync("/api/native-view/recordings/pending-clock/reviews",Json(pendingReview))){saved.EnsureSuccessStatusCode();var row=JsonDocument.Parse(await saved.Content.ReadAsStringAsync()).RootElement;check(row.GetProperty("deviceUs").ValueKind==JsonValueKind.Null&&row.GetProperty("elapsedUs").ValueKind==JsonValueKind.Null,"pending zero still allows a screenshot judgment with time explicitly blank");}
            using(var foreignZero=await client.PostAsync("/api/native-view/recordings/pending-clock/reviews",Json(pendingReview with{RequestId="foreign-origin",ExpectedVersion=1,ZeroId="zero-fixture"})))check(foreignZero.StatusCode==HttpStatusCode.Conflict,"an origin from another original cannot be reused");
            byte[] json=Encoding.UTF8.GetBytes("{\"test\":true}"),bad=Encoding.UTF8.GetBytes("{\"test\":fals}");string jsonHash=Convert.ToHexString(SHA256.HashData(json)).ToLowerInvariant();
            string endpoint=$"/api/native/recordings/native-recording/cadence?offset=0&length={json.Length}&sha256={jsonHash}";
            using(var corrupt=await client.PostAsync(endpoint,new ByteArrayContent(bad)))check((int)corrupt.StatusCode==422,"corrupt original fragment is retained separately and never acknowledged");
            var reset=await State(client,"/api/native/recordings/native-recording/cadence");check(reset.GetProperty("offset").GetInt64()==0,"corrupt transfer restarts at a verified zero checkpoint");
            using(var corrected=await client.PostAsync(endpoint,new ByteArrayContent(json)))check(corrected.IsSuccessStatusCode,"correct original can be retransmitted after checksum failure without changing identity");
            using(var rotated=await client.PostAsync("/api/native-view/recordings/native-recording/reviews",Json(zeroReview with{RequestId="rotated-evidence",ExpectedVersion=3,DisplayRotation=90}))){
                rotated.EnsureSuccessStatusCode();var row=JsonDocument.Parse(await rotated.Content.ReadAsStringAsync()).RootElement;
                check(row.GetProperty("displayRotation").GetInt32()==90&&row.GetProperty("framePtsUs").GetInt64()==16667&&row.GetProperty("deviceUs").GetInt64()==43200016667L&&run.State==RunState.Dnf,"rotated evidence preserves exact original PTS, frozen device time and terminal athlete state");
            }
            // Exercise startup/commit crash windows without changing the existing audit history.
            string reviewPath="/api/native-view/recordings/native-recording/reviews";
            string reviewDirectory=Path.Combine(originalDirectory,"desktop-reviews");
            string lineImage=Path.Combine(reviewDirectory,"line-evidence.jpg");
            string interruptedTemp=lineImage+".writing-interrupted";
            File.WriteAllBytes(interruptedTemp,[255,216,1]);
            Directory.CreateDirectory(lineImage);
            var lineRequest=zeroReview with{RequestId="line-evidence",ExpectedVersion=4,DisplayRotation=90,FinishLine=.7};
            using(var interrupted=await client.PostAsync(reviewPath,Json(lineRequest)))
                check(interrupted.StatusCode==HttpStatusCode.InternalServerError&&(await State(client,reviewPath)).GetProperty("reviews").GetArrayLength()==4,
                    "failed image rename cannot create a review version");
            Directory.Delete(lineImage);
            File.WriteAllBytes(lineImage,[255,216,1]);
            using(var fault=new SqliteConnection("Data Source="+Path.Combine(folder,"timing.sqlite")))
            {
                fault.Open();
                using var trigger=fault.CreateCommand();
                trigger.CommandText="CREATE TRIGGER fail_review_commit BEFORE INSERT ON native_manual_reviews BEGIN SELECT RAISE(ABORT,'forced-review-commit-failure'); END";
                trigger.ExecuteNonQuery();
                using var failed=await client.PostAsync(reviewPath,Json(lineRequest));
                check(failed.StatusCode==HttpStatusCode.InternalServerError&&(await State(client,reviewPath)).GetProperty("reviews").GetArrayLength()==4&&
                    File.ReadAllBytes(lineImage).SequenceEqual(Convert.FromBase64String(lineRequest.ImageBase64))&&
                    File.Exists(interruptedTemp)&&Directory.GetFiles(reviewDirectory,"line-evidence.jpg.incomplete-*").Length==1,
                    "interrupted temporary write is ignored and untracked partial JPEG is preserved before atomic rename and failed commit");
                trigger.CommandText="DROP TRIGGER fail_review_commit";trigger.ExecuteNonQuery();
            }
            using(var lined=await client.PostAsync("/api/native-view/recordings/native-recording/reviews",Json(zeroReview with{RequestId="line-evidence",ExpectedVersion=4,DisplayRotation=90,FinishLine=.7}))){
                lined.EnsureSuccessStatusCode();var row=JsonDocument.Parse(await lined.Content.ReadAsStringAsync()).RootElement;
                check(row.GetProperty("finishLine").GetDouble()==.7&&row.GetProperty("deviceUs").GetInt64()==43200016667L,"finish-line evidence is versioned without changing the chosen frame or frozen device time");
            }
            byte[] completeImage=File.ReadAllBytes(lineImage);
            File.WriteAllBytes(lineImage,[255,216,1]);
            using(var corruptAudit=await client.PostAsync(reviewPath,Json(lineRequest)))
                check(corruptAudit.StatusCode==HttpStatusCode.Conflict&&File.ReadAllBytes(lineImage).Length==3,
                    "audited half-written JPEG is reported and never overwritten on a request replay");
            File.WriteAllBytes(lineImage,completeImage);
            var lackingSession=(await State(client,"/api/native-view/recordings")).EnumerateArray().Single(r=>r.GetProperty("recordingId").GetString()==manifest.RecordingId);
            check(lackingSession.GetProperty("upload").GetProperty("state").GetString()!="confirmed","one missing required file blocks computer confirmation even when an old phone job says done");
            string sessionFile=Path.Combine(originalDirectory,"session.json");
            File.WriteAllText(sessionFile+".upload.json",JsonSerializer.Serialize(new{length=json.Length,sha256=jsonHash},Wire.Json));
            File.WriteAllBytes(sessionFile+".part",json);
        }
        await using(var hub=new TimingHub(folder,port,true)){
            await hub.StartAsync();using var client=new HttpClient{BaseAddress=new Uri($"http://127.0.0.1:{port}")};
            client.DefaultRequestHeaders.Authorization=new("Bearer",await Pair(client,hub,"phone"));
            async Task<string?> UploadState()=>(await State(client,"/api/native-view/recordings")).EnumerateArray()
                .Single(r=>r.GetProperty("recordingId").GetString()==manifest.RecordingId).GetProperty("upload").GetProperty("state").GetString();
            check(await UploadState()=="verifying","all required bytes without all receipts are explicitly pending verification after restart");
            check((await State(client,"/api/native/recordings/native-recording/session")).GetProperty("complete").GetBoolean()&&
                await UploadState()=="confirmed","last recovered receipt alone advances the recording to computer confirmed");
            await VerifySnapshotAndStatus(hub,client,port,manifest,check);
            var zeros=await State(client,"/api/native-view/recordings/native-recording/zeros");
            var reviews=await State(client,"/api/native-view/recordings/native-recording/reviews");
            check(zeros.GetArrayLength()==2&&zeros[0].GetProperty("deviceUs").GetInt64()==43200008333L&&reviews.GetProperty("reviews")[2].GetProperty("zeroVersion").GetInt32()==1,"restarting the host restores every zero and the historical version pinned by a review");
            using var spoof=new HttpRequestMessage(HttpMethod.Post,"/api/native-view/recordings/native-recording/zeros"){Content=Json(new TimingHub.NativeZeroSubmission("forbidden-zero",0,2))};spoof.Headers.Add("Origin","https://unrelated.invalid");
            using var denied=await client.SendAsync(spoof);check(denied.StatusCode==HttpStatusCode.Forbidden,"untrusted origins cannot change the local replay zero");
        }
        using var frameFixture=JsonDocument.Parse("""{"cameraMappingVerified":true,"framePtsUs":[0,8333,50000],"frameClientUs":[1000000,1008333,1050000]}""");
        using var noCurrentMaps=JsonDocument.Parse("{}");
        var fixedZero=new TimingHub.NativeVideoZero("z","r",8333,1,43200008333,43199000000,"estimate",null,"evidence","request","created");
        var derived=TimingHub.CalculateNativeFromZero(frameFixture.RootElement,noCurrentMaps.RootElement,fixedZero,50000);
        check(derived.DeviceUs==43200050000&&derived.ElapsedUs==1050000,"frozen zero calculation crosses dropped frames with exact original timestamps and no later network mapping");
        check(TimingHub.CalculateNativeFromZero(frameFixture.RootElement,noCurrentMaps.RootElement,fixedZero with{DeviceUs=null},50000).DeviceUs==null,"missing historical T0 leaves a pending record instead of using replay time");
        check(TimingHub.CalculateNativeFromZero(frameFixture.RootElement,noCurrentMaps.RootElement,fixedZero,0).DeviceUs==null,"frames preceding the chosen zero do not produce a segment time");
        check(TimingHub.CalculateNativeFromZero(frameFixture.RootElement,noCurrentMaps.RootElement,fixedZero with{DeviceUs=86399999999},50000).DeviceUs==null,"midnight is not silently wrapped into a valid result");
        using var invalid=JsonDocument.Parse("""{"invalidFromClientUs":1040000}""");
        check(TimingHub.CalculateNativeFromZero(frameFixture.RootElement,invalid.RootElement,fixedZero,50000).DeviceUs==null,"an invalidated capture interval cannot be bypassed by freezing the zero");
    }

    private static async Task VerifySnapshotAndStatus(TimingHub hub,HttpClient client,int port,TimingHub.NativeRecording previous,Action<bool,string> check)
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var socket=new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization",client.DefaultRequestHeaders.Authorization!.ToString());
        await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/api/ws"),timeout.Token);
        async Task<JsonElement> Receive()
        {
            using var message=new MemoryStream();
            var bytes=new byte[4096];WebSocketReceiveResult result;
            do
            {
                result=await socket.ReceiveAsync(new ArraySegment<byte>(bytes),timeout.Token);
                if(result.MessageType!=WebSocketMessageType.Text)throw new InvalidOperationException("Expected text state push");
                message.Write(bytes,0,result.Count);
            }while(!result.EndOfMessage);
            return JsonSerializer.Deserialize<JsonElement>(message.ToArray(),Wire.Json);
        }
        await Receive();
        var athletes=hub.Engine.Athletes.ToArray();
        var current=hub.PrepareHeat([athletes[0].Id],"new capture",new(10000,RoundingMode.Cut,true));
        string recordingId="current-capture";
        string sessionId=hub.Engine.SessionId;
        static StringContent Body(object value)=>new(JsonSerializer.Serialize(value,Wire.Json),Encoding.UTF8,"application/json");
        async Task Post(string route,object value)
        {
            using var result=await client.PostAsync(route,Body(value),timeout.Token);result.EnsureSuccessStatusCode();
        }
        await Post("/api/native/capture-state",new TimingHub.NativeCaptureState(recordingId,previous.DeviceId,sessionId,current.Id,"recording",1,"",Wire.AppVersion));
        await Post("/api/native/recordings",previous with{RecordingId=recordingId,SessionId=sessionId,HeatId=current.Id});
        using(var missing=await client.PostAsync("/api/native-view/recordings/"+recordingId+"/zeros",Body(new TimingHub.NativeZeroSubmission("missing-evidence",0,0)),timeout.Token))
            check(missing.StatusCode==HttpStatusCode.PreconditionFailed,"registered original without proof cannot be set to zero");
        foreach(var file in new[]{(Kind:"video",Bytes:new byte[]{1,2,3}),(Kind:"frames",Bytes:Encoding.UTF8.GetBytes("{\"framePtsUs\":[0]}"))})
        {
            string sha=Convert.ToHexString(SHA256.HashData(file.Bytes)).ToLowerInvariant();
            using var upload=await client.PostAsync($"/api/native/recordings/{recordingId}/{file.Kind}?length={file.Bytes.Length}&offset=0&sha256={sha}",new ByteArrayContent(file.Bytes),timeout.Token);
            upload.EnsureSuccessStatusCode();
        }

        var status=Wire.Pack("nativeStatus",new {
            sessionId,sync=new{quality="ready",rttUs=1100,jitterUs=800},
            queue=new[]{new{captureId=previous.RecordingId,sessionId=previous.SessionId,state="paused"}}
        });
        await socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(status)),WebSocketMessageType.Text,true,timeout.Token);
        await socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(Wire.Pack("ping",new{}))),WebSocketMessageType.Text,true,timeout.Token);
        while((await Receive()).GetProperty("type").GetString()!="pong"){}
        var historical=hub.ReadFieldStatus(current.Id,previous.RecordingId);
        check(historical.Paired&&historical.PhoneOnline&&historical.Sync.Contains("RTT")&&historical.QueuedCaptures==1&&
            historical.ActiveCapture is {CaptureId:"current-capture",State:"recording"}&&historical.ActiveCapture.Upload?.Queue==null&&
            historical.ViewedCapture is {State:"saved",Upload.Queue:"paused"}&&historical.ViewedCapture.CaptureId==previous.RecordingId&&
            historical.ArmBlock==null,"current capture, viewed archive and exact queue identity project independently of preview");
        var expired=hub.ReadFieldStatus(current.Id,previous.RecordingId,Wire.NowUs()+60_000_000);
        check(expired.Sync=="未知"&&expired.QueuedCaptures==null&&expired.ViewedCapture?.Upload?.Queue==null&&
            expired.ViewedCapture?.Upload?.State=="confirmed","stale sync and queue become unknown while computer receipts remain confirmed");

        hub.ArmHeat(current.Id);
        hub.Inject("0001 C0 12:00:00.00 00");
        var frozen=hub.Snapshot();
        string runId=current.RunIds.Single();
        var request=new TimingHub.NativeReviewSubmission("concurrent-review",runId,0,0,"",Convert.ToBase64String([255,216,1,2,255,217]));
        async Task<NativeReceipt> Save()
        {
            using var saved=await client.PostAsync($"/api/native-view/recordings/{recordingId}/reviews",Body(request),timeout.Token);
            saved.EnsureSuccessStatusCode();
            var row=JsonSerializer.Deserialize<TimingHub.NativeManualReview>(await saved.Content.ReadAsStringAsync(timeout.Token),Wire.Json)!;
            return new(row.RequestId,row.Version);
        }
        static bool ValidGroup(JsonElement group,string id)
        {
            if(group.ValueKind!=JsonValueKind.Object)return false;
            var heat=group.GetProperty("heat");
            var runs=group.GetProperty("runs");
            return heat.GetProperty("id").GetString()==id&&runs.GetArrayLength()==1&&
                heat.GetProperty("runIds")[0].GetString()==runs[0].GetProperty("id").GetString();
        }
        var pushing=Task.Run(async()=>{
            int previousVersion=0;
            while(true)
            {
                var message=await Receive();
                if(message.GetProperty("type").GetString()!="state")continue;
                var snapshot=message.GetProperty("data");
                var group=snapshot.GetProperty("currentHeat");
                if(!ValidGroup(group,current.Id)||snapshot.GetProperty("runs").GetArrayLength()!=0)return false;
                var heat=group.GetProperty("heat");
                int version=heat.GetProperty("version").GetInt32();
                if(version<previousVersion)return false;
                previousVersion=version;
                if(heat.GetProperty("finishes").GetArrayLength()==20)return true;
            }
        },timeout.Token);
        var injecting=Task.Run(()=>{
            for(int i=1;i<=20;i++)hub.Inject($"{i:0000} C1 12:00:{i:00}.00 00");
        },timeout.Token);
        var reading=Task.Run(async()=>{
            for(int i=0;i<20;i++)
            {
                var remote=JsonSerializer.Deserialize<JsonElement>(await client.GetStringAsync("/api/state",timeout.Token),Wire.Json);
                var heat=JsonSerializer.Deserialize<JsonElement>(await client.GetStringAsync($"/api/heats/{current.Id}",timeout.Token),Wire.Json);
                var (desktop,summary)=hub.DesktopRefresh(current.Id);
                if(!ValidGroup(remote.GetProperty("currentHeat"),current.Id)||!ValidGroup(heat,current.Id)||
                    !ValidGroup(desktop.GetProperty("currentHeat"),current.Id)||summary.PendingReview+summary.PendingAdoption!=1||
                    summary.ReviewList.Count!=1||summary.ReviewList[0].RunId!=runId)return false;
            }
            return true;
        },timeout.Token);
        var receipt=await Save();
        await injecting;
        check(await pushing&&await reading&&frozen.GetProperty("currentHeat").GetProperty("heat").GetProperty("finishes").GetArrayLength()==0,
            "concurrent finish, review, HTTP state/heat, desktop refresh and ordered socket pushes preserve frozen group membership");
        check(receipt==await Save()&&hub.ReadFieldStatus(current.Id).PendingAdoption==1,
            "concurrent saved review returns the same idempotent receipt and the desktop counts it once");
        socket.Abort();
    }

    private sealed record NativeReceipt(string RequestId,int Version);

}
