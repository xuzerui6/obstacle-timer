using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Wpf;
using Microsoft.Web.WebView2.Core;
using ObstacleTimer.Core;
using ObstacleTimer.Desktop;

internal static class Program
{
    static void Pump(){var frame=new DispatcherFrame();Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background,new Action(()=>frame.Continue=false));Dispatcher.PushFrame(frame);Thread.Sleep(10);}
    static T Wait<T>(Task<T> task){Until(()=>task.IsCompleted,"async operation");return task.GetAwaiter().GetResult();}
    static void Until(Func<bool> condition,string label,int seconds=30){var end=DateTime.UtcNow.AddSeconds(seconds);while(!condition()&&DateTime.UtcNow<end)Pump();if(!condition())throw new Exception("Timeout: "+label);}
    static void Check(bool value,string label){if(!value)throw new Exception(label);Console.WriteLine("PASS "+label);}
    static int FindMonitorPort()
    {
        // Windows runners can reserve entire ranges. TimingHub also binds port + 1 for TLS.
        for(int attempt=0; ;attempt++)
        {
            int port=Random.Shared.Next(41000,49000);
            using var http=new TcpListener(IPAddress.Loopback,port);
            using var https=new TcpListener(IPAddress.Loopback,port+1);
            try
            {
                http.Start();
                https.Start();
                return port;
            }
            catch(SocketException e) when(attempt<31 && (e.SocketErrorCode is SocketError.AccessDenied or SocketError.AddressAlreadyInUse))
            {
                // Dispose both listeners before trying a different pair.
            }
        }
    }

    [STAThread]static int Main()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        // Load production brushes without starting the production application or connecting to a real device.
        // Keep resources available while the dispatcher drains queued refreshes during hub disposal.
        var app=new Application {ShutdownMode=ShutdownMode.OnExplicitShutdown};
        var source=System.Xml.Linq.XDocument.Load(Path.Combine(AppContext.BaseDirectory,"App.styles.source.xaml"));
        System.Xml.Linq.XNamespace wpf="http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var styles=new System.Xml.Linq.XElement(wpf+"ResourceDictionary",
            source.Root!.Attributes().Where(a=>a.IsNamespaceDeclaration),
            source.Root.Element(wpf+"Application.Resources")!.Elements());
        app.Resources=(ResourceDictionary)System.Windows.Markup.XamlReader.Parse(styles.ToString());
        string folder=Path.Combine(Path.GetTempPath(),"Obstacle-monitor-"+Wire.Id());int port=FindMonitorPort();
        var hub=new TimingHub(folder,port,true);var window=new MainWindow(hub){Left=-10000,Top=-10000,ShowInTaskbar=false,ShowActivated=false};
        var view=(EmbeddedMonitor)window.FindName("PhoneMonitor");
        try{
            Check(!view.BrowserCreated,"monitor does not create a browser process until selected");
            Check(view.MonitorAddress?.Query.Contains("v="+Wire.AppVersion)==true,"monitor entry URL changes with the installed version without clearing stored drafts");
            Check(view.AllowsNavigation($"http://127.0.0.1:{port}/phone/desktop.html")&&!view.AllowsNavigation("https://example.com/")&&!view.AllowsNavigation($"http://127.0.0.1:{port+1}/phone/desktop.html"),"embedded monitor navigation stays on its local server");
            Wait(hub.StartAsync().ContinueWith(t=>{t.GetAwaiter().GetResult();return true;}));
            using var http=new HttpClient{BaseAddress=new Uri($"http://127.0.0.1:{port}")};
            using(var html=Wait(http.GetAsync("/phone/desktop.html")))Check(html.Headers.CacheControl?.NoStore==true,"monitor HTML cannot be reused from an obsolete installed release");
            using var pair=Wait(http.PostAsync("/api/pair",new StringContent(JsonSerializer.Serialize(new{secret=hub.PairSecret,deviceId="monitor-phone"}),Encoding.UTF8,"application/json")));
            string token=JsonDocument.Parse(Wait(pair.Content.ReadAsStringAsync())).RootElement.GetProperty("token").GetString()!;http.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",token);
            using var phone=new ClientWebSocket();phone.Options.SetRequestHeader("Authorization","Bearer "+token);
            Wait(phone.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/api/ws"),default).ContinueWith(t=>{t.GetAwaiter().GetResult();return true;}));
            window.Show();Pump();Check(!view.BrowserCreated,"normal timing screen does not initialize the embedded browser");
            typeof(MainWindow).GetMethod("OpenLivePreview",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance)!.Invoke(window,[null!,new RoutedEventArgs()]);
            Check(((TabItem)window.FindName("FieldTab")).IsSelected && ((Grid)window.FindName("FinishDesk")).IsVisible,"main live-preview button selects the in-software tab");
            // WebView2 cold start on a slow CI runner can exceed 30s; this is a
            // startup wait, not a product timing assertion, so allow 120s.
            Until(()=>view.BrowserCreated&&((Grid)view.Content).Children.OfType<WebView2>().First().CoreWebView2!=null,"WebView2 initialization",120);
            var browser=((Grid)view.Content).Children.OfType<WebView2>().First();
            void CheckLinePixel(string id,string label){
                // A slow CI compositor may not have painted the line yet on the
                // first capture; re-scroll and re-capture for up to 15s before
                // failing the same pixel assertion.
                var deadline=DateTime.UtcNow.AddSeconds(15);bool green=false;
                while(!green){
                    Wait(browser.ExecuteScriptAsync($"document.querySelector('#{id}').scrollIntoView({{block:'center',behavior:'instant'}})"));Pump();
                    var geometry=JsonDocument.Parse(Wait(browser.ExecuteScriptAsync($"(()=>{{const r=document.querySelector('#{id}').getBoundingClientRect();return {{x:r.x+r.width/2,y:r.y+r.height*.6,w:innerWidth,h:innerHeight}};}})()"))).RootElement;
                    using var imageBytes=new MemoryStream();Wait(browser.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png,imageBytes).ContinueWith(t=>{t.GetAwaiter().GetResult();return true;}));
                    imageBytes.Position=0;var source=BitmapFrame.Create(imageBytes,BitmapCreateOptions.None,BitmapCacheOption.OnLoad);var image=new FormatConvertedBitmap(source,PixelFormats.Bgra32,null,0);
                    int x=(int)Math.Round(geometry.GetProperty("x").GetDouble()*image.PixelWidth/geometry.GetProperty("w").GetInt32()),y=(int)Math.Round(geometry.GetProperty("y").GetDouble()*image.PixelHeight/geometry.GetProperty("h").GetInt32());
                    for(int dx=-2;dx<=2;dx++){byte[] pixel=new byte[4];image.CopyPixels(new Int32Rect(Math.Clamp(x+dx,0,image.PixelWidth-1),Math.Clamp(y,0,image.PixelHeight-1),1,1),pixel,4,0);green|=pixel[1]>180&&pixel[2]<100&&pixel[0]<180;}
                    if(!green&&DateTime.UtcNow>=deadline)break;
                    if(!green)Pump();
                }
                Check(green,label);
            }
            Until(()=>Wait(browser.ExecuteScriptAsync("document.querySelector('h1')?.textContent"))=="\"手机实时画面\"","embedded viewer page",120);
            Until(()=>JsonDocument.Parse(Wait(http.GetStringAsync("/api/native/session"))).RootElement.GetProperty("previewWanted").GetBoolean(),"embedded viewer WebSocket watch");
            Check(true,"actual embedded WebView2 loads the viewer and requests the paired phone preview");
            var pixels=Enumerable.Repeat((byte)90,64*64*3).ToArray();var bitmap=BitmapSource.Create(64,64,96,96,PixelFormats.Rgb24,null,pixels,64*3);
            var encoder=new JpegBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));using var image=new MemoryStream();encoder.Save(image);
            using var sent=Wait(http.PostAsync($"/api/native/preview?sessionId={hub.Engine.SessionId}&clientUs=123456",new ByteArrayContent(image.ToArray())));sent.EnsureSuccessStatusCode();
            Until(()=>Wait(browser.ExecuteScriptAsync("document.querySelector('#native-preview').naturalWidth"))=="64","native image displayed inside software");
            Check(true,"real native image renders inside the software without launching an external browser");
            Until(()=>Wait(browser.ExecuteScriptAsync("document.querySelector('#live-finish-line').getBoundingClientRect().height>10"))=="true","live reference line geometry");
            CheckLinePixel("live-finish-line","green finish line is actually painted over live video inside WPF WebView2");
            Wait(browser.ExecuteScriptAsync("document.querySelector('#live-line-position').value='650';document.querySelector('#live-line-position').dispatchEvent(new Event('input'))"));
            CheckLinePixel("live-finish-line","moving the live slider moves visible reference-line pixels inside software");
            Wait(browser.ExecuteScriptAsync("""
                window.hfrFixture=[];window.hfrFixtureDone=false;window.hfrFixtureError='';
                (async()=>{
                  const canvas=document.createElement('canvas');canvas.width=320;canvas.height=180;const ctx=canvas.getContext('2d');let description,sequence=0,codec;
                  const encoder=new VideoEncoder({error:e=>window.hfrFixtureError=String(e),output:(chunk,metadata)=>{
                    if(metadata.decoderConfig){description=new Uint8Array(metadata.decoderConfig.description);codec=metadata.decoderConfig.codec;}
                    const header={v:1,streamId:'embedded-hfr-fixture',sequence:++sequence,ptsUs:chunk.timestamp,clientUs:chunk.timestamp+1000,key:chunk.type==='key',width:320,height:180,fps:120};
                    if(header.key){header.codec=codec;header.description=btoa(String.fromCharCode(...description));}
                    const json=new TextEncoder().encode(JSON.stringify(header)),packet=new Uint8Array(4+json.length+chunk.byteLength);new DataView(packet.buffer).setUint32(0,json.length);packet.set(json,4);chunk.copyTo(packet.subarray(4+json.length));window.hfrFixture.push(btoa(String.fromCharCode(...packet)));
                  }});
                  encoder.configure({codec:'avc1.42E01F',width:320,height:180,bitrate:800000,framerate:120,latencyMode:'realtime',avc:{format:'avc'}});
                  for(let i=0;i<40;i++){ctx.fillStyle=`hsl(${i*8} 70% 50%)`;ctx.fillRect(0,0,320,180);const frame=new VideoFrame(canvas,{timestamp:Math.round(i*1e6/120)});encoder.encode(frame,{keyFrame:i===0});frame.close();}
                  await encoder.flush();encoder.close();window.hfrFixtureDone=true;
                })().catch(e=>{window.hfrFixtureError=String(e);window.hfrFixtureDone=true;});
                """));
            Until(()=>Wait(browser.ExecuteScriptAsync("window.hfrFixtureDone"))=="true","embedded encoder fixture",120);
            Check(Wait(browser.ExecuteScriptAsync("window.hfrFixtureError"))=="\"\"","embedded renderer supports actual H264 encoding fixture");
            var packets=JsonSerializer.Deserialize<string[]>(Wait(browser.ExecuteScriptAsync("window.hfrFixture")))!;
            using var producer=new ClientWebSocket();producer.Options.SetRequestHeader("Authorization","Bearer "+token);
            Wait(producer.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/api/native/hfr/ws?sessionId={hub.Engine.SessionId}"),default).ContinueWith(t=>{t.GetAwaiter().GetResult();return true;}));
            int delivered=0;
            foreach(var packet in packets){
                Wait(producer.SendAsync(Convert.FromBase64String(packet),WebSocketMessageType.Binary,true,default).ContinueWith(t=>{t.GetAwaiter().GetResult();return true;}));
                // This is a decode-correctness fixture, not a throughput benchmark.
                // Wait for each real frame so a slow CI decoder does not trigger
                // the live viewer's intentional latest-frame queue shedding.
                string expected=JsonSerializer.Serialize((++delivered).ToString());
                Until(()=>Wait(browser.ExecuteScriptAsync("document.querySelector('#hfr-preview').dataset.decoded"))==expected,"embedded H264 fixture frame "+delivered,120);
            }
            Until(()=>Wait(browser.ExecuteScriptAsync("document.querySelector('#hfr-preview').dataset.decoded"))=="\"40\"","HFR decoded in embedded software",120);
            Check(Wait(browser.ExecuteScriptAsync("document.querySelector('#hfr-preview').dataset.received"))=="\"40\"","all 40 actual H264 frames received and decoded inside WPF WebView2");
            producer.Abort();
            Wait(browser.ExecuteScriptAsync("""
                window.replayVideoFixture=null;
                (async()=>{const c=document.createElement('canvas');c.width=180;c.height=320;const x=c.getContext('2d'),stream=c.captureStream(30),r=new MediaRecorder(stream,{mimeType:'video/mp4'}),chunks=[];r.ondataavailable=e=>chunks.push(e.data);const done=new Promise(resolve=>r.onstop=resolve);const timer=setInterval(()=>{x.fillStyle='#555555';x.fillRect(0,0,c.width,c.height);},30);r.start();await new Promise(resolve=>setTimeout(resolve,1100));r.stop();await done;clearInterval(timer);stream.getTracks().forEach(t=>t.stop());const b=new Uint8Array(await new Blob(chunks).arrayBuffer());window.replayVideoFixture=btoa(String.fromCharCode(...b));})();
                """));
            Until(()=>Wait(browser.ExecuteScriptAsync("typeof window.replayVideoFixture==='string'"))=="true","embedded MP4 replay fixture",120);
            byte[] original=Convert.FromBase64String(JsonSerializer.Deserialize<string>(Wait(browser.ExecuteScriptAsync("window.replayVideoFixture")))!);
            using(var registered=Wait(http.PostAsync("/api/native/recordings",new StringContent(JsonSerializer.Serialize(new{recordingId="embedded-replay",deviceId="monitor-phone",sessionId=hub.Engine.SessionId,heatId=(string?)null,createdUtc=DateTimeOffset.UtcNow.ToString("O")},Wire.Json),Encoding.UTF8,"application/json"))))registered.EnsureSuccessStatusCode();
            foreach(var part in new[]{(kind:"video",bytes:original),(kind:"frames",bytes:Encoding.UTF8.GetBytes("{\"cameraMappingVerified\":false,\"framePtsUs\":[0],\"frameClientUs\":[1]}"))}){
                string sha=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(part.bytes)).ToLowerInvariant();
                using var sentPart=Wait(http.PostAsync($"/api/native/recordings/embedded-replay/{part.kind}?offset=0&length={part.bytes.Length}&sha256={sha}",new ByteArrayContent(part.bytes)));sentPart.EnsureSuccessStatusCode();
            }
            Wait(browser.ExecuteScriptAsync("window.obstacleMonitor.setMode('review')"));
            Until(()=>Wait(browser.ExecuteScriptAsync("!!document.querySelector('#recordings button')"))=="true","synced original listed in embedded software");
            Wait(browser.ExecuteScriptAsync("document.querySelector('#recordings button').click()"));
            Until(()=>Wait(browser.ExecuteScriptAsync("document.querySelector('#original').readyState>=2&&document.querySelector('#original-finish-line').getBoundingClientRect().height>10"))=="true","embedded replay frame and reference line");
            CheckLinePixel("original-finish-line","green finish line is painted over the original replay inside WPF WebView2");
            Wait(browser.ExecuteScriptAsync("document.querySelector('#original-line-position').value='700';document.querySelector('#original-line-position').dispatchEvent(new Event('input'))"));
            CheckLinePixel("original-finish-line","replay reference line visibly moves after adjustment inside software");
            var nativeRoot=(Grid)window.Content;var previousMonitorParent=view.Parent;var previousStyle=window.WindowStyle;
            var chromeBefore=nativeRoot.Children.Cast<UIElement>().ToDictionary(e=>e,e=>e.Visibility);
            double originalMonitorHeight=view.ActualHeight;double originalImageHeight=JsonDocument.Parse(Wait(browser.ExecuteScriptAsync("document.querySelector('#original-surface').getBoundingClientRect().height"))).RootElement.GetDouble();
            Wait(browser.ExecuteScriptAsync("window.nativeFullscreenMarker='same-recording';chrome.webview.postMessage({type:'replayFullscreen',open:'true'});chrome.webview.postMessage({type:'unrecognized',open:true})"));
            Pump();Check(!view.PresentationFullscreen,"invalid web messages cannot change native fullscreen state");
            Wait(browser.ExecuteScriptAsync("document.querySelector('#original').dispatchEvent(new MouseEvent('dblclick',{bubbles:true}))"));
            Until(()=>Wait(browser.ExecuteScriptAsync("document.querySelector('#replay-player').classList.contains('is-fullscreen')"))=="true","embedded fullscreen player");
            Until(()=>view.PresentationFullscreen&&window.WindowStyle==WindowStyle.None&&view.ActualHeight>originalMonitorHeight+100,"native window enters real fullscreen");
            Check(ReferenceEquals(view.Parent,nativeRoot)&&nativeRoot.Children.Cast<UIElement>().Where(e=>!ReferenceEquals(e,view)).All(e=>e.Visibility==Visibility.Collapsed),"real software fullscreen hides header, timing banner, tabs and outer controls");
            Check(view.ActualWidth>=window.ActualWidth-2&&view.ActualHeight>=window.ActualHeight-2,"video workspace occupies the whole native window rather than its former tab");
            Check(window.ActualHeight>=SystemParameters.PrimaryScreenHeight-2,"borderless fullscreen fills screen height including the former taskbar area");
            Console.WriteLine("fullscreen geometry: "+Wait(browser.ExecuteScriptAsync("JSON.stringify({innerHeight,innerWidth,stage:document.querySelector('#video-stage').clientHeight,ratio:document.querySelector('#video-stage').clientHeight/innerHeight,topbar:document.querySelector('.player-topbar').clientHeight,review:document.querySelector('#original-review').clientHeight,tools:document.querySelector('.frame-tools').clientHeight,quick:document.querySelector('.quick-judge').clientHeight,messages:document.querySelector('.player-messages').clientHeight,picture:document.querySelector('.replay-picture')?.clientHeight})")));
            Check(Wait(browser.ExecuteScriptAsync("document.querySelector('#video-stage').clientHeight/innerHeight>=.70"))=="true","actual fullscreen video uses at least seventy percent of available screen height");
            double fullscreenImageHeight=JsonDocument.Parse(Wait(browser.ExecuteScriptAsync("document.querySelector('#original-surface').getBoundingClientRect().height"))).RootElement.GetDouble();
            Check(fullscreenImageHeight>originalImageHeight*1.5,"portrait video itself becomes at least fifty percent taller, not just its surrounding black area");
            Check(Wait(browser.ExecuteScriptAsync("document.querySelector('#original-fullscreen').textContent"))=="\"退出全屏\"","software fullscreen always offers a visible exit button");
            Check(Wait(browser.ExecuteScriptAsync("['original-position','previous-frame','next-frame','original-clock','manual-runner','manual-save'].every(id=>{const e=document.querySelector('#'+id),r=e.getBoundingClientRect();return e.closest('#replay-player')&&r.width>0&&r.height>0;})"))=="true","software fullscreen retains timeline, frame controls, timing and save controls");
            CheckLinePixel("original-finish-line","finish line remains painted in the real native fullscreen window");
            string fullscreenOutput=Environment.GetEnvironmentVariable("E2E_OUTPUT")??Path.Combine(Environment.CurrentDirectory,"artifacts");Directory.CreateDirectory(fullscreenOutput);
            using(var fullscreenImage=File.Create(Path.Combine(fullscreenOutput,"embedded-fullscreen.png")))Wait(browser.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png,fullscreenImage).ContinueWith(t=>{t.GetAwaiter().GetResult();return true;}));
            File.WriteAllText(Path.Combine(fullscreenOutput,"native-fullscreen-geometry.json"),JsonSerializer.Serialize(new{screenHeight=SystemParameters.PrimaryScreenHeight,windowHeight=window.ActualHeight,windowWidth=window.ActualWidth,viewHeight=view.ActualHeight,viewWidth=view.ActualWidth,previousViewHeight=originalMonitorHeight,previousImageHeight=originalImageHeight,fullscreenImageHeight,allOuterChromeHidden=chromeBefore.Keys.All(e=>e.Visibility==Visibility.Collapsed),sameVideoDocument=true}));
            Wait(browser.ExecuteScriptAsync("document.querySelector('#original-fullscreen').click()"));
            Until(()=>Wait(browser.ExecuteScriptAsync("!document.querySelector('#replay-player').classList.contains('is-fullscreen')"))=="true","embedded fullscreen exits without replacing replay");
            Until(()=>!view.PresentationFullscreen,"native fullscreen exit");
            Check(window.WindowStyle==previousStyle&&ReferenceEquals(view.Parent,previousMonitorParent)&&chromeBefore.All(e=>e.Key.Visibility==e.Value),"exiting restores original window chrome, tab, parent and layout visibility");
            Check(Wait(browser.ExecuteScriptAsync("window.nativeFullscreenMarker"))=="\"same-recording\"","native fullscreen never reloads the video document or loses judgment memory");
            Wait(browser.ExecuteScriptAsync("window.preservedDraftMarker='same-webview';window.obstacleMonitor.setMode('review')"));
            view.SetActive(false);
            Until(()=>!JsonDocument.Parse(Wait(http.GetStringAsync("/api/native/session"))).RootElement.GetProperty("previewWanted").GetBoolean(),"paused monitor releases preview demand");
            Check(view.BrowserCreated,"switching tabs retains the original WebView2 and draft memory");
            view.SetActive(true);
            Check(Wait(browser.ExecuteScriptAsync("window.preservedDraftMarker"))=="\"same-webview\"","returning to monitor retains original playback document");
            Check(Wait(Dispatcher.CurrentDispatcher.InvokeAsync(()=>view.SaveDraftAsync()).Task.Unwrap()),"embedded close checkpoint confirms draft persistence");
            string output=Environment.GetEnvironmentVariable("E2E_OUTPUT")??Path.Combine(Environment.CurrentDirectory,"artifacts");Directory.CreateDirectory(output);
            using(var screenshot=File.Create(Path.Combine(output,"embedded-monitor.png")))Wait(browser.CoreWebView2.CapturePreviewAsync(Microsoft.Web.WebView2.Core.CoreWebView2CapturePreviewImageFormat.Png,screenshot).ContinueWith(t=>{t.GetAwaiter().GetResult();return true;}));
            Check(hub.Engine.Runs.Count==0&&hub.Engine.DeviceImpulses.Count==0,"opening and closing monitor does not change race results or device events");
            var nav=(ListBox)window.FindName("WorkspaceNavigation");
            nav.SelectedValue="FieldTab";
            var athlete=hub.AddAthlete("27","回放测试","");
            var heat=hub.PrepareHeat([athlete.Id],"资格赛测试",new TimingProfile(10_000,RoundingMode.Cut,true),phase:HeatPhase.Qualification);
            Until(()=>((ComboBox)window.FindName("HeatList")).SelectedItem is Heat h && h.Id==heat.Id,"field heat selected");
            nav.SelectedValue="HistoryTab";Pump();
            ((Button)window.FindName("HistoryReview")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump();
            Until(()=>Wait(browser.ExecuteScriptAsync($"document.querySelector('#heat-filter').value===''&&!Array.from(document.querySelector('#heat-filter').options).some(o=>o.value==='{heat.Id}')&&!document.querySelector('#review-panel').hidden"))=="true","qualification excluded from video review");
            Until(()=>Wait(browser.ExecuteScriptAsync("!!document.querySelector('#recordings button')"))=="true","unassigned video remains available");
            Wait(browser.ExecuteScriptAsync("document.querySelector('#recordings .recording-row button:last-child').click()"));
            Until(()=>Wait(browser.ExecuteScriptAsync("!!document.querySelector('dialog[open] select')"))=="true","manual association opens a heat chooser");
            Check(Wait(browser.ExecuteScriptAsync("document.querySelector('dialog[open] select').options.length"))=="1","qualification cannot be selected for recording association");
            Wait(browser.ExecuteScriptAsync("document.querySelector('dialog[open]').close()"));
            Check(hub.Engine.DeviceImpulses.Count==0,"review navigation does not generate timing events");
            Check(!Wait(view.PickMemberAsync("different-group","different-run")),"a runner from another heat cannot alter the open review");
            ((Button)window.FindName("FinishSwitch")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump();
            Check(nav.SelectedValue?.ToString()=="HistoryTab","archive returns to history");
            nav.SelectedValue="FieldTab";Pump();
            Check(!((Grid)window.FindName("FinishDesk")).IsVisible,"qualification timing restores the original desk after archive review");
            view.Suspend();Check(!view.BrowserCreated,"leaving monitor disposes its view and releases monitoring connection");
            return 0;
        }catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
        finally
        {
            view.Dispose();
            window.Close();
            Wait(hub.DisposeAsync().AsTask().ContinueWith(t=>{t.GetAwaiter().GetResult();return true;}));
            app.Shutdown();
        }
    }
}
