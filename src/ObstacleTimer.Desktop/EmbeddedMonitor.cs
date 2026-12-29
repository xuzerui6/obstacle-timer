using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace ObstacleTimer.Desktop;

// Shared by live timing and recording review. The same local viewer handles
// native JPEG and browser WebRTC, plus verified original-video playback.
public sealed class EmbeddedMonitor : UserControl, IDisposable
{
    private readonly Grid layout=new();
    private readonly DockPanel summary = new() { LastChildFill = true, Background = new SolidColorBrush(Color.FromRgb(16,46,80)), Visibility = Visibility.Collapsed };
    private readonly TextBlock summaryText = new()
    {
        Foreground = Brushes.White, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis,
        Margin = new Thickness(8, 2, 0, 2), VerticalAlignment = VerticalAlignment.Center
    };
    private readonly Button summaryTodo = new()
    {
        Margin = new Thickness(8, 2, 8, 2), Padding = new Thickness(8, 2, 8, 2), VerticalAlignment = VerticalAlignment.Center
    };
    public string? ViewedRecordingId { get; private set; }
    public event Action? ReplayChanged;
    public event Action? ReviewTodoRequested;

    public void SetFieldSummary(string text, string tooltip, string todo, bool hasTodo)
    {
        if (summaryText.Text != text) summaryText.Text = text;
        if (!Equals(summaryText.ToolTip, tooltip)) summaryText.ToolTip = tooltip;
        if (!Equals(summaryTodo.Content, todo)) summaryTodo.Content = todo;
        summaryTodo.IsEnabled = hasTodo;
    }
    private readonly TextBlock status=new(){Text="正在准备手机画面…",Margin=new Thickness(16),TextWrapping=TextWrapping.Wrap};
    private WebView2? browser;
    private Uri? address;
    private string profile="",legacyProfile="";
    private int generation;
    private bool active;
    private Grid? presentationRoot,previousParent;
    private Window? presentationWindow;
    private List<(UIElement Element,Visibility Visibility)>? hiddenChrome;
    private Thickness rootMargin,monitorMargin;
    private int previousIndex,previousRow,previousColumn,previousRowSpan,previousColumnSpan;
    private WindowStyle previousWindowStyle;
    private ResizeMode previousResizeMode;
    private WindowState previousWindowState;
    private Rect previousWindowBounds;
    public bool PresentationFullscreen { get; private set; }
    public Uri? MonitorAddress=>address;
    public bool BrowserCreated=>browser!=null;
    public EmbeddedMonitor()
    {
        Content = layout;
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition());
        DockPanel.SetDock(summaryTodo, Dock.Right);
        summaryTodo.Click += (_, _) => ReviewTodoRequested?.Invoke();
        summary.Children.Add(summaryTodo);
        summary.Children.Add(summaryText);
        layout.Children.Add(summary);
        Grid.SetRow(status, 1);
        layout.Children.Add(status);
        Loaded+=async(_,_)=>{if(active)await OpenAsync();};
        Unloaded+=async(_,_)=>{if(!PresentationFullscreen)await PauseAsync();};
    }
    public void Configure(int port,string directory)
    {address=new Uri($"http://127.0.0.1:{port}/phone/desktop.html?v={ObstacleTimer.Core.Wire.AppVersion}");legacyProfile=Path.Combine(directory,"monitor-webview");profile=ProfilePath(directory);}

    internal static string ProfilePath(string directory)
    {
        string legacy=Path.Combine(directory,"monitor-webview");
        // Chromium appends EBWebView, the origin and LevelDB file names.
        if(legacy.Length<=138)return legacy;
        string identity=Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)).ToUpperInvariant();
        string key=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(identity)))[..32];
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ObstacleTimer","ReviewProfiles",key);
    }

    private void PreserveReviewStores()
    {
        if(legacyProfile==profile || Directory.Exists(profile))return;
        string stage=profile+"."+Guid.NewGuid().ToString("N");
        var target=Path.Combine(stage,"EBWebView","Default");
        Directory.CreateDirectory(target);
        foreach(var name in new[]{"IndexedDB","Local Storage"})
        {
            string from=Path.Combine(legacyProfile,"EBWebView","Default",name);
            if(!Directory.Exists(from))continue;
            foreach(string file in Directory.EnumerateFiles(from,"*",SearchOption.AllDirectories))
            {
                string dest=Path.Combine(target,name,Path.GetRelativePath(from,file));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(file,dest);
            }
        }
        Directory.Move(stage,profile);
    }
    public async void SetActive(bool value){active=value;if(value){await OpenAsync();if(browser?.CoreWebView2!=null)try{await browser.ExecuteScriptAsync("window.obstacleMonitor?.resume()");}catch{}}else await PauseAsync();}
    public async Task PauseAsync(){if(browser?.CoreWebView2!=null)try{await browser.ExecuteScriptAsync("window.obstacleMonitor?.pause()?.catch(()=>{})");}catch{}}
    private bool previewPaused;
    public async void SetPreviewPaused(bool paused)
    {
        if(previewPaused==paused)return;
        previewPaused=paused;
        if(browser?.CoreWebView2==null)return;
        try { await browser.ExecuteScriptAsync($"window.obstacleMonitor?.setPreviewPaused?.({JsonSerializer.Serialize(paused)})"); }
        catch(InvalidOperationException) { }
    }
    private bool timingDesk;
    public async void SetTimingDesk(bool enabled)
    {
        if(timingDesk==enabled)return;
        timingDesk=enabled;
        if(browser?.CoreWebView2==null)return;
        try { await browser.ExecuteScriptAsync($"window.obstacleMonitor?.setDesk?.({JsonSerializer.Serialize(enabled)})"); }
        catch(InvalidOperationException) { }
    }
    public bool IsReview=>desiredMode=="review";
    private string rosterJson="null";
    public async void SetRoster(string heat,object members,object totals)
    {
        string json=JsonSerializer.Serialize(new{heat,members,totals});
        if(json==rosterJson)return;
        rosterJson=json;
        if(browser?.CoreWebView2==null)return;
        try{await browser.ExecuteScriptAsync($"window.obstacleMonitor?.setRoster?.({json})");}
        catch(InvalidOperationException){}
    }
    public async Task<(byte[] Jpeg,long Pts)> FrameAsync(string heat)
    {
        if(!IsReview || browser?.CoreWebView2==null)throw new InvalidOperationException("请先打开本组回放");
        var json=await browser.ExecuteScriptAsync($"window.obstacleMonitor?.frame?.({JsonSerializer.Serialize(heat)})");
        using var doc=JsonDocument.Parse(json);
        var frame=doc.RootElement;
        if(frame.ValueKind!=JsonValueKind.Object)throw new InvalidOperationException("请暂停并定位本组录像后再保存截图");
        return (Convert.FromBase64String(frame.GetProperty("jpeg").GetString()!),frame.GetProperty("pts").GetInt64());
    }
    private string desiredMode="live";private string? desiredHeat,desiredClip;
    public async Task<bool> PickMemberAsync(string heat, string run)
    {
        if(browser?.CoreWebView2 == null || !active) return false;
        string args = JsonSerializer.Serialize(heat) + "," + JsonSerializer.Serialize(run);
        return await browser.ExecuteScriptAsync($"window.obstacleMonitor?.pickMember({args})") == "true";
    }
    public async Task ShowModeAsync(string mode,string? heat,string? clip=null){desiredMode=mode;desiredHeat=heat;desiredClip=clip;await OpenAsync();await ApplyModeAsync();}
    private async Task ApplyModeAsync()
    {
        if (browser?.CoreWebView2 == null) return;
        string mode = JsonSerializer.Serialize(desiredMode);
        string heat = JsonSerializer.Serialize(desiredHeat ?? "");
        try
        {
            await browser.ExecuteScriptAsync($"window.obstacleMonitor?.setRoster?.({rosterJson}); window.obstacleMonitor?.setDesk?.({JsonSerializer.Serialize(timingDesk)}); window.obstacleMonitor?.setPreviewPaused?.({JsonSerializer.Serialize(previewPaused)}); window.obstacleMonitor?.setMode({mode}); if ({mode} === 'review') window.obstacleMonitor?.setHeat({heat},{JsonSerializer.Serialize(desiredClip)});");
        }
        catch { }
    }
    public async Task ShowCameraOptionsAsync()
    {
        await ShowModeAsync("review",null);
        if(browser?.CoreWebView2!=null)
            await browser.ExecuteScriptAsync("document.querySelector('#player-settings-toggle:not([aria-expanded=true])')?.click()");
    }
    public async Task<bool> SaveDraftAsync(){
        var current=browser;if(current?.CoreWebView2==null)return true;
        try{await current.ExecuteScriptAsync("if(window.obstacleMonitor)window.obstacleMonitor.checkpoint();else window.__draftCheckpoint=1");
            for(int i=0;i<100;i++){string value=await current.ExecuteScriptAsync("window.__draftCheckpoint");if(value=="1")return true;if(value=="-1")return false;await Task.Delay(100);}return false;
        }catch{return false;}
    }
    public bool AllowsNavigation(string value) => Uri.TryCreate(value,UriKind.Absolute,out var uri)&&address!=null&&
        uri.GetLeftPart(UriPartial.Authority)==address.GetLeftPart(UriPartial.Authority)&&
        uri.AbsolutePath is "/phone/desktop.html" or "/live";
    public async Task OpenAsync()
    {
        if(address==null||browser!=null||!IsLoaded||!active)return;
        // WebView2 needs the WPF dispatcher context, including during restored window startup.
        if (SynchronizationContext.Current is not System.Windows.Threading.DispatcherSynchronizationContext)
        {
            _ = Dispatcher.InvokeAsync(OpenAsync);
            return;
        }
        int ticket=++generation;
        var current=new WebView2();browser=current;Grid.SetRow(current,1);layout.Children.Insert(0,current);
        status.Text="正在连接本机监看…";status.Visibility=Visibility.Visible;
        try{
            PreserveReviewStores();
            var environment=await CoreWebView2Environment.CreateAsync(userDataFolder:profile);
            if(ticket!=generation)return;
            await current.EnsureCoreWebView2Async(environment);
            if(ticket!=generation)return;
            var core=current.CoreWebView2;
            core.Settings.AreHostObjectsAllowed=false;core.Settings.IsWebMessageEnabled=true;
            core.WebMessageReceived+=(_,e)=>{
                if(ticket!=generation||!Uri.TryCreate(e.Source,UriKind.Absolute,out var source)||
                    source.GetLeftPart(UriPartial.Authority)!=address.GetLeftPart(UriPartial.Authority)||source.AbsolutePath!="/phone/desktop.html")return;
                try{using var message=JsonDocument.Parse(e.WebMessageAsJson);var value=message.RootElement;
                    if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String) return;
                    if (type.GetString() == "replayFullscreen" && value.TryGetProperty("open", out var open) &&
                        open.ValueKind is JsonValueKind.True or JsonValueKind.False) SetPresentationFullscreen(open.GetBoolean());
                    if (type.GetString() == "viewedRecording" && value.TryGetProperty("recordingId", out var id))
                    {
                        string? viewed = id.ValueKind == JsonValueKind.String ? id.GetString() : null;
                        if (viewed != null && !TimingHub.SafeId(viewed)) return;
                        if (ViewedRecordingId == viewed) return;
                        ViewedRecordingId = viewed;
                        ReplayChanged?.Invoke();
                    }
                }catch(JsonException){}
            };
            core.Settings.IsPasswordAutosaveEnabled=false;core.Settings.IsGeneralAutofillEnabled=false;
            core.Settings.AreDevToolsEnabled=false;
            core.NavigationStarting+=(_,e)=>{if(!AllowsNavigation(e.Uri))e.Cancel=true;};
            core.NewWindowRequested+=(_,e)=>e.Handled=true;
            core.DownloadStarting+=(_,e)=>e.Cancel=true;
            core.PermissionRequested+=(_,e)=>e.State=CoreWebView2PermissionState.Deny;
            core.AddWebResourceRequestedFilter("*",CoreWebView2WebResourceContext.All);
            core.WebResourceRequested+=(_,e)=>{
                string origin=address.GetLeftPart(UriPartial.Authority);
                bool local=Uri.TryCreate(e.Request.Uri,UriKind.Absolute,out var uri)&&uri.GetLeftPart(UriPartial.Authority)==origin;
                local|=uri!=null&&uri.Scheme=="ws"&&uri.Host==address.Host&&uri.Port==address.Port&&uri.AbsolutePath is "/api/live-view/ws" or "/api/native-view/hfr/ws";
                if(!local&&!e.Request.Uri.StartsWith("blob:"+origin+"/",StringComparison.Ordinal))
                    e.Response=environment.CreateWebResourceResponse(new MemoryStream(),403,"Local monitor only","");
            };
            core.NavigationCompleted+=async(_,e)=>{
                if(ticket!=generation)return;
                status.Visibility=e.IsSuccess?Visibility.Collapsed:Visibility.Visible;
                if(e.IsSuccess)await ApplyModeAsync();
                if(!e.IsSuccess)status.Text="监看暂时无法加载，请点上方“重连画面”。";
            };
            core.Navigate(address.AbsoluteUri);
        }catch(Exception ex){
            if(ticket!=generation)return;
            Suspend();status.Visibility=Visibility.Visible;status.Text="监看组件启动失败："+ex.Message+"。请点“重连画面”重试。";
        }
    }
    public async Task ReloadAsync(){Suspend();await OpenAsync();}
    private void SetPresentationFullscreen(bool open){
        if(open==PresentationFullscreen)return;
        if(open){
            if(Parent is not Grid parent||Window.GetWindow(this) is not {} window||window.Content is not Grid root)return;
            summary.Visibility = Visibility.Visible;
            PresentationFullscreen=true;presentationWindow=window;presentationRoot=root;previousParent=parent;
            previousIndex=parent.Children.IndexOf(this);previousRow=Grid.GetRow(this);previousColumn=Grid.GetColumn(this);previousRowSpan=Grid.GetRowSpan(this);previousColumnSpan=Grid.GetColumnSpan(this);
            rootMargin=root.Margin;monitorMargin=Margin;previousWindowStyle=window.WindowStyle;previousResizeMode=window.ResizeMode;previousWindowState=window.WindowState;previousWindowBounds=window.RestoreBounds;
            // Keep the alert in its own row, outside the native WebView surface.
            int firstRow=window is MainWindow ? 1 : 0;
            hiddenChrome=root.Children.Cast<UIElement>().Where(e=>Grid.GetRow(e)>=firstRow).Select(e=>(e,e.Visibility)).ToList();
            parent.Children.Remove(this);foreach(var item in hiddenChrome)item.Element.Visibility=Visibility.Collapsed;
            root.Margin=new Thickness(0);Margin=new Thickness(0);Grid.SetRow(this,firstRow);Grid.SetColumn(this,0);Grid.SetRowSpan(this,Math.Max(1,root.RowDefinitions.Count-firstRow));Grid.SetColumnSpan(this,Math.Max(1,root.ColumnDefinitions.Count));root.Children.Add(this);
            window.WindowState=WindowState.Normal;window.WindowStyle=WindowStyle.None;window.ResizeMode=ResizeMode.NoResize;window.WindowState=WindowState.Maximized;window.PreviewKeyDown+=PresentationKeyDown;
        }else{
            var window=presentationWindow;presentationRoot?.Children.Remove(this);
            if(hiddenChrome!=null)foreach(var item in hiddenChrome)item.Element.Visibility=item.Visibility;
            if(presentationRoot!=null)presentationRoot.Margin=rootMargin;
            Margin=monitorMargin;Grid.SetRow(this,previousRow);Grid.SetColumn(this,previousColumn);Grid.SetRowSpan(this,previousRowSpan);Grid.SetColumnSpan(this,previousColumnSpan);
            if(previousParent!=null)previousParent.Children.Insert(Math.Min(previousIndex,previousParent.Children.Count),this);
            if(window!=null){window.PreviewKeyDown-=PresentationKeyDown;if(window.IsVisible){window.WindowState=WindowState.Normal;window.WindowStyle=previousWindowStyle;window.ResizeMode=previousResizeMode;
                if(!previousWindowBounds.IsEmpty){window.Left=previousWindowBounds.Left;window.Top=previousWindowBounds.Top;window.Width=previousWindowBounds.Width;window.Height=previousWindowBounds.Height;}window.WindowState=previousWindowState;}}
            summary.Visibility = Visibility.Collapsed;
            PresentationFullscreen=false;presentationWindow=null;presentationRoot=null;previousParent=null;hiddenChrome=null;
        }
    }
    private async void PresentationKeyDown(object sender,KeyEventArgs e){if(e.Key!=Key.Escape||!PresentationFullscreen)return;e.Handled=true;
        try{if(browser?.CoreWebView2!=null)await browser.ExecuteScriptAsync("window.obstacleMonitor?.exitFullscreen()");}catch{}finally{SetPresentationFullscreen(false);}}
    public void Suspend(){SetPresentationFullscreen(false);if(ViewedRecordingId!=null){ViewedRecordingId=null;ReplayChanged?.Invoke();}generation++;var old=browser;browser=null;if(old!=null){layout.Children.Remove(old);old.Dispose();}}
    public void Dispose()=>Suspend();
}
