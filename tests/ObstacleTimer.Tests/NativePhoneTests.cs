using System.Net;
using System.Net.Http.Headers;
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
            hub.CloseHeatForReview(heat.Id,heat.Version,"fixture complete");
        }
        await using(var hub=new TimingHub(folder,port,true)){
            await hub.StartAsync();using var client=new HttpClient{BaseAddress=new Uri($"http://127.0.0.1:{port}")};client.DefaultRequestHeaders.Authorization=new("Bearer",await Pair(client,hub,"phone"));
            using(var registered=await client.PostAsync("/api/native/recordings",Json(manifest)))check(registered.IsSuccessStatusCode,"closed prior-session recording resumes after PC restart with the same phone identity");
            var checkpoint=await State(client,"/api/native/recordings/native-recording/video");check(checkpoint.GetProperty("offset").GetInt64()==10,"partial original checkpoint survives PC restart");
            using(var done=await Chunk(client,10,video.Length-10))check(done.IsSuccessStatusCode,"remaining original bytes complete after restart");
            checkpoint=await State(client,"/api/native/recordings/native-recording/video");check(checkpoint.GetProperty("complete").GetBoolean()&&checkpoint.GetProperty("offset").GetInt64()==video.Length,"computer confirms original only after SHA256 verification");
            using(var replay=await Chunk(client,0,10))check(replay.IsSuccessStatusCode,"replayed completed chunks do not append duplicate bytes");
            using(var original=await client.GetAsync("/api/native-view/recordings/native-recording/video"))check((await original.Content.ReadAsByteArrayAsync()).SequenceEqual(video),"local playback serves the exact verified original");
            var list=await State(client,"/api/native-view/recordings");check(list.GetArrayLength()==1&&list[0].GetProperty("videoComplete").GetBoolean()&&!list[0].GetProperty("timeEvidenceComplete").GetBoolean(),"original transfer and timing-evidence receipt have separate completion states");
            async Task UploadJson(string kind,object data){byte[] body=JsonSerializer.SerializeToUtf8Bytes(data,Wire.Json);string sha=Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant();using var uploaded=await client.PostAsync($"/api/native/recordings/native-recording/{kind}?offset=0&length={body.Length}&sha256={sha}",new ByteArrayContent(body));uploaded.EnsureSuccessStatusCode();}
            await UploadJson("frames",new{cameraMappingVerified=true,framePtsUs=new long[]{0,8333,16667},frameClientUs=new long[]{1000000,1008333,1016667}});
            using(var framesOnly=await client.GetAsync("/api/native-view/recordings/native-recording/timing")){framesOnly.EnsureSuccessStatusCode();var data=JsonDocument.Parse(await framesOnly.Content.ReadAsStringAsync()).RootElement;check(data.GetProperty("frames").GetProperty("framePtsUs").GetArrayLength()==3&&data.GetProperty("alignment").ValueKind==JsonValueKind.Null,"manual frame index remains available while clock alignment is missing; elapsed cannot be fabricated");}
            await UploadJson("alignment",new{version=2,sessionId=manifest.SessionId,maps=new[]{new{sessionId=manifest.SessionId,sampledClientUs=1000000,offsetUs=100000,rttUs=1000,jitterUs=0,samples=new[]{1,2,3,4,5}}},anchors=new[]{new{sessionId=manifest.SessionId,hostUs=1100000,deviceTimeUs=43200000000L}}});
            var run=hub.Engine.Runs.Single();run.State=RunState.Dnf;
            var request=new TimingHub.NativeReviewSubmission("manual-fixture",run.Id,8333,0,"manual finish",Convert.ToBase64String([255,216,1,2,255,217]));
            using(var saved=await client.PostAsync("/api/native-view/recordings/native-recording/reviews",Json(request))){saved.EnsureSuccessStatusCode();var row=JsonDocument.Parse(await saved.Content.ReadAsStringAsync()).RootElement;check(row.GetProperty("deviceUs").GetInt64()==43200008333L&&row.GetProperty("elapsedUs").ValueKind==JsonValueKind.Null,"manual review uses exact archived frame clock and never invents a missing start");}
            using(var repeated=await client.PostAsync("/api/native-view/recordings/native-recording/reviews",Json(request)))check(repeated.IsSuccessStatusCode,"retrying the same manual request is idempotent");
            using(var conflict=await client.PostAsync("/api/native-view/recordings/native-recording/reviews",Json(request with{FramePtsUs=16667})))check(conflict.StatusCode==HttpStatusCode.Conflict,"immutable manual request cannot silently change frames");
            using(var stale=await client.PostAsync("/api/native-view/recordings/native-recording/reviews",Json(request with{RequestId="manual-stale"})))check(stale.StatusCode==HttpStatusCode.Conflict,"manual correction rejects a stale version");
            using(var corrected=await client.PostAsync("/api/native-view/recordings/native-recording/reviews",Json(request with{RequestId="manual-corrected",ExpectedVersion=1,FramePtsUs=16667})))check(corrected.IsSuccessStatusCode,"manual correction appends the new selected frame");
            var manual=await State(client,"/api/native-view/recordings/native-recording/reviews");check(manual.GetProperty("reviews").GetArrayLength()==2&&run.State==RunState.Dnf&&run.ElapsedUs==null,"manual evidence retains history without torso detection, changing DNF or adopting an official time");
            var zeroRequest=new TimingHub.NativeZeroSubmission("zero-fixture",8333,0);
            var zeroPath="/api/native-view/recordings/native-recording/zeros";
            using(var saved=await client.PostAsync(zeroPath,Json(zeroRequest))){saved.EnsureSuccessStatusCode();var z=JsonDocument.Parse(await saved.Content.ReadAsStringAsync()).RootElement;
                check(z.GetProperty("deviceUs").GetInt64()==43200008333L&&z.GetProperty("proof").GetProperty("frameClientUs").GetInt64()==1008333&&z.GetProperty("timingEvidenceHash").GetString()!.Length==64,"zero frame freezes its historical T0, archived mapping/USB proof and evidence hash, not replay-current clock");}
            using(var repeated=await client.PostAsync(zeroPath,Json(zeroRequest)))check(repeated.IsSuccessStatusCode,"zero request replay is idempotent");
            using(var conflict=await client.PostAsync(zeroPath,Json(zeroRequest with{FramePtsUs=16667})))check(conflict.StatusCode==HttpStatusCode.Conflict,"zero request cannot change its selected frame");
            using(var stale=await client.PostAsync(zeroPath,Json(zeroRequest with{RequestId="zero-stale"})))check(stale.StatusCode==HttpStatusCode.Conflict,"concurrent zero edits reject a stale expected version");
            var zeroReview=request with{RequestId="manual-fixed-zero",ExpectedVersion=2,FramePtsUs=16667,ZeroId="zero-fixture",ZeroVersion=1};
            using(var saved=await client.PostAsync("/api/native-view/recordings/native-recording/reviews",Json(zeroReview))){saved.EnsureSuccessStatusCode();var row=JsonDocument.Parse(await saved.Content.ReadAsStringAsync()).RootElement;
                check(row.GetProperty("deviceUs").GetInt64()==43200016667L&&row.GetProperty("relativeUs").GetInt64()==8334&&row.GetProperty("zeroDeviceUs").GetInt64()==43200008333L&&row.GetProperty("timingMethod").GetString()=="fixed-zero-pts-v1","manual judgment pins the zero version and uses actual PTS delta rather than a frame-count estimate");}
            using(var changed=await client.PostAsync(zeroPath,Json(new TimingHub.NativeZeroSubmission("zero-new",16667,1))))check(changed.IsSuccessStatusCode,"changing zero appends a version without overwriting its predecessor");
            using(var replay=await client.PostAsync("/api/native-view/recordings/native-recording/reviews",Json(zeroReview)))check(replay.IsSuccessStatusCode,"queued review retains its frozen old zero after a newer origin is chosen");
            using(var forged=await client.PostAsync("/api/native-view/recordings/native-recording/reviews",Json(zeroReview with{RequestId="wrong-zero",ExpectedVersion=3,ZeroVersion=2})))check(forged.StatusCode==HttpStatusCode.Conflict,"review cannot mix origin identity and version");
            manual=await State(client,"/api/native-view/recordings/native-recording/reviews");
            check(manual.GetProperty("reviews").GetArrayLength()==3&&manual.GetProperty("reviews")[0].GetProperty("deviceUs").GetInt64()==43200008333L&&run.State==RunState.Dnf&&run.ElapsedUs==null,"origin changes preserve legacy reviews, DNF and adopted results");
            var zeros=await State(client,zeroPath);check(zeros.GetArrayLength()==2,"repeated immutable zero requests never append another version");
            using(var notFrame=await client.PostAsync(zeroPath,Json(new TimingHub.NativeZeroSubmission("zero-not-frame",12345,2))))check(notFrame.StatusCode==HttpStatusCode.Conflict,"origin must be an actual archived frame, never a seek approximation");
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
            using(var lined=await client.PostAsync("/api/native-view/recordings/native-recording/reviews",Json(zeroReview with{RequestId="line-evidence",ExpectedVersion=4,DisplayRotation=90,FinishLine=.7}))){
                lined.EnsureSuccessStatusCode();var row=JsonDocument.Parse(await lined.Content.ReadAsStringAsync()).RootElement;
                check(row.GetProperty("finishLine").GetDouble()==.7&&row.GetProperty("deviceUs").GetInt64()==43200016667L,"finish-line evidence is versioned without changing the chosen frame or frozen device time");
            }
        }
        await using(var hub=new TimingHub(folder,port,true)){
            await hub.StartAsync();using var client=new HttpClient{BaseAddress=new Uri($"http://127.0.0.1:{port}")};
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
}
