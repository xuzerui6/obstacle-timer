using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using ObstacleTimer.Core;
using ObstacleTimer.Desktop;

internal static class ManualTimingTests
{
    public static async Task Run(Action<bool,string> check)
    {
        string folder=Path.Combine(Path.GetTempPath(),"Obstacle-manual-time-"+Wire.Id());
        ReviewSubmission saved=null!;string runId="";
        async Task<HttpResponseMessage> Post(HttpClient http,string path,object value)=>await http.PostAsync(path,new StringContent(JsonSerializer.Serialize(value,Wire.Json),Encoding.UTF8,"application/json"));
        async Task<HttpClient> Client(TimingHub hub,int port)
        {
            var http=new HttpClient(new HttpClientHandler{ServerCertificateCustomValidationCallback=(_,_,_,_)=>true}){BaseAddress=new Uri($"https://127.0.0.1:{port+1}")};
            using var pair=await Post(http,"/api/pair",new{secret=hub.PairSecret,deviceId="phone"});pair.EnsureSuccessStatusCode();
            http.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",JsonDocument.Parse(await pair.Content.ReadAsStringAsync()).RootElement.GetProperty("token").GetString());return http;
        }
        async Task<VideoReview> Review(HttpClient http,ReviewSubmission s)
        {
            using var response=await Post(http,"/api/reviews",s);response.EnsureSuccessStatusCode();
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("review").Deserialize<VideoReview>(Wire.Json)!;
        }
        int port=TestPorts.Pair();
        await using(var hub=new TimingHub(folder,port,true))
        {
            await hub.StartAsync();
            var listeners=System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Where(p=>p.Port==port||p.Port==port+1).ToArray();
            check(listeners.Length==2&&listeners.All(p=>p.Address.Equals(System.Net.IPAddress.Loopback)),"simulation regression services bind only loopback and never expose LAN/public listeners");
            using var http=await Client(hub,port);using var ws=new ClientWebSocket();ws.Options.RemoteCertificateValidationCallback=(_,_,_,_)=>true;
            await ws.ConnectAsync(new Uri($"wss://127.0.0.1:{port+1}/api/ws?access_token={http.DefaultRequestHeaders.Authorization!.Parameter}"),default);
            async Task<JsonElement> Receive(string type)
            {
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while(true){using var body=new MemoryStream();WebSocketReceiveResult part;do{var buffer=new byte[32768];part=await ws.ReceiveAsync(buffer,timeout.Token);body.Write(buffer,0,part.Count);}while(!part.EndOfMessage);using var doc=JsonDocument.Parse(body.ToArray());if(doc.RootElement.GetProperty("type").GetString()==type)return doc.RootElement.GetProperty("data").Clone();}
            }
            await Receive("state");var a=hub.AddAthlete("1","人工时间回归","");var h=hub.PrepareHeat([a.Id],"人工选帧",new(10000,RoundingMode.Cut,true));hub.ArmHeat(h.Id);hub.Inject("0001 C0 12:00:00.00 00");
            using var ready=await Post(http,"/api/recording-ready",new RecordingReady(h.Id,"original","phone","video/webm",30,640,480,1));ready.EnsureSuccessStatusCode();
            hub.Inject("TIMY: 432100000\r");var clock=hub.GetDeviceClock(h.Start)!;var envelope=await Receive("deviceClock");
            check(envelope.GetProperty("reading").GetProperty("id").GetString()==clock.Id&&envelope.GetProperty("sessionId").GetString()==h.SessionId,"phone receives session-bound USB device clock without a result or full state refresh");
            var samples=new List<SignedSyncSample>();
            for(int i=0;i<5;i++){
                long t1=Wire.NowUs()-1_000_000;string id=Wire.Id();
                await ws.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new{type="sync",data=new{id,t1}},Wire.Json)),WebSocketMessageType.Text,true,default);
                var d=await Receive("sync");long t2=d.GetProperty("t2").GetInt64(),t3=d.GetProperty("t3").GetInt64();samples.Add(new(id,t1,t2,t3,t1+(t3-t2)+2000,d.GetProperty("proof").GetString()!));
            }
            var map=SyncEstimator.Estimate(h.SessionId,samples.Select(s=>new SyncSample(s.T1,s.T2,s.T3,s.T4)));long client=(long)Math.Round(clock.HostUs-map.OffsetUs);
            var frame=new FrameClockEvidence(h.SessionId,"page","map","rvfc-presentationTime",10_000_000,client,client+1000,samples.ToArray());
            var evidence=new ManualTimingEvidence(clock.Id,frame,10_000_000,100_000);
            var run=hub.Engine.Members(h).Single();runId=run.Id;
            var s=new ReviewSubmission("manual-1",h.Id,run.Id,"original","phone",0,2_100_000,.5,"image-1","人工确认","",evidence);
            var review=await Review(http,s);
            check(Math.Abs(review.Timing!.ElapsedUs!.Value-12_000_000)<=1&&review.Timing.Quality.Contains("估算"),"PC computes selected-frame finish and 12s total using a stored Timy anchor, signed network samples and actual PTS");
            check(run.ElapsedUs==null&&run.Revision==0&&!hub.Engine.Ranking().Any(),"manual estimate stays separate from official time, ranking and result revisions");
            var calculator=typeof(TimingHub).GetMethod("CalculateManualTiming",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!;
            var corrected=(ManualTimingResult)calculator.Invoke(hub,[s with{TimingEvidence=evidence with{DelayCorrectionUs=50000}}])!;
            check(corrected.ElapsedUs==11_950_000&&corrected.UncorrectedFinishDeviceTimeUs-corrected.FinishDeviceTimeUs==50000&&corrected.DelayCorrectionUs==50000,"fixed experimental delay is subtracted once while preserving the independently computed original time");
            var outOfRange=(ManualTimingResult)calculator.Invoke(hub,[s with{TimingEvidence=evidence with{DelayCorrectionUs=2_000_001}}])!;
            check(outOfRange.ElapsedUs==null&&run.ElapsedUs==null&&run.Revision==0,"out-of-range corrections cannot create candidate or official elapsed times");
            using var diagnostic=await Post(http,"/api/recording-time-diagnostics",new{heatId=h.Id,recordingId="original",references=4,mapped=0,anchored=4,sources=new{invalid=4}});diagnostic.EnsureSuccessStatusCode();
            check(run.Reviews.Count==1&&run.Revision==0,"phone time-reference diagnostics never create a review or score");
            using var foreignDiagnostic=await Post(http,"/api/recording-time-diagnostics",new{heatId=h.Id,recordingId="another"});
            check(!foreignDiagnostic.IsSuccessStatusCode,"timing diagnostics require the paired recording's ownership");
            var originalStart=h.Start!;
            try{
                h.Start=originalStart with{DeviceTimeUs=originalStart.DeviceTimeUs+15_000_000,HostUs=clock.HostUs+5_000_000};
                var calculate=typeof(TimingHub).GetMethod("CalculateManualTiming",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!;
                var before=(ManualTimingResult)calculate.Invoke(hub,[s])!;
                var after=(ManualTimingResult)calculate.Invoke(hub,[s with{FramePtsUs=7_100_000}])!;
                check(before.ElapsedUs==null&&before.Reasons.Any(v=>v.Contains("起跑前"))&&Math.Abs(after.ElapsedUs!.Value-2_000_000)<=1,"pre-start recording maps frames after START without declaring its earlier reference a rollback");
            }finally{h.Start=originalStart;}
            var replay=JsonSerializer.Deserialize<ReviewSubmission>(JsonSerializer.Serialize(s,Wire.Json),Wire.Json)!;
            check((await Review(http,replay)).Revision==1&&run.Reviews.Count==1,"JSON roundtrip and repeated review with nested clock arrays are idempotent");
            using var conflict=await Post(http,"/api/reviews",s with{FramePtsUs=3_100_000});check(!conflict.IsSuccessStatusCode&&run.Reviews.Count==1,"immutable request identifier cannot silently change its chosen frame");
            var bad=evidence with{ReferenceFrame=frame with{Samples=samples.Select(v=>v with{Proof="forged"}).ToArray()}};
            var missing=await Review(http,s with{RequestId="bad-proof",EvidenceId="bad-proof-image",ExpectedReviewRevision=1,TimingEvidence=bad});
            check(missing.Timing!.ElapsedUs==null&&missing.Timing.Reasons.Any(v=>v.Contains("验证")),"forged synchronization preserves evidence as unmapped and cannot supply a time");
            var noAnchor=await Review(http,s with{RequestId="no-anchor",EvidenceId="no-anchor-image",ExpectedReviewRevision=2,TimingEvidence=evidence with{DeviceClockId="unknown"}});
            check(noAnchor.Timing!.ElapsedUs==null,"missing device-clock audit record cannot fabricate a total");
            hub.SetStatus(run.Id,RunState.Dnf,"明确未完成",hub.Engine.GetHeat(h.Id).Version,hub.Engine.Get(run.Id).Revision);
            saved=s with{RequestId="manual-correction",EvidenceId="correction-image",ExpectedReviewRevision=3,FramePtsUs=3_100_000,TimingEvidence=evidence with{ReferenceFrame=frame with{Source="rvfc-callback-estimate"}}};
            check((await Review(http,saved)).Revision==4&&hub.Engine.Get(run.Id).State==RunState.Dnf&&hub.Engine.Get(run.Id).ElapsedUs==null,"append-only frame correction cannot undo DNF or adopt an estimated score");
            check(hub.Engine.Get(run.Id).Reviews.Last().Timing!.Reasons.Any(v=>v.Contains("回调")),"callback timestamp fallback is explicitly estimated and never described as sensor capture time");
            string csv=Path.Combine(folder,"manual.csv");hub.ExportCsv(csv);check(File.ReadAllText(csv).Contains("人工估算原始微秒")&&File.ReadAllText(csv).Contains("人工视频估算"),"CSV keeps manual-review time and quality in independent columns");
            ws.Abort();
        }
        int restoredPort=TestPorts.Pair();
        await using(var restored=new TimingHub(folder,restoredPort,true))
        {
            await restored.StartAsync();using var http=await Client(restored,restoredPort);
            var result=await Review(http,saved with{RequestId="after-restart",EvidenceId="after-restart-image",ExpectedReviewRevision=4,FramePtsUs=4_100_000});
            check(result.Revision==5&&Math.Abs(result.Timing!.ElapsedUs!.Value-14_000_000)<=1,"PC restart validates persisted original-session clock proofs and accepts a delayed offline review");
            check(restored.Engine.Get(runId).State==RunState.Dnf&&restored.Engine.Get(runId).ElapsedUs==null,"restart plus late evidence never changes terminal status or official result");
        }
    }
}
