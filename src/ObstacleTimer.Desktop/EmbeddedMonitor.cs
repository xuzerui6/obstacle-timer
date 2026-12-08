using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace ObstacleTimer.Desktop;

// Loaded only while the monitor tab is visible. The same local viewer handles
// native JPEG and browser WebRTC, plus verified original-video playback.
public sealed class EmbeddedMonitor : UserControl, IDisposable
{
    private readonly Grid layout=new();
    private readonly TextBlock status=new(){Text="正在准备手机画面…",Margin=new Thickness(16),TextWrapping=TextWrapping.Wrap};
    private WebView2? browser;
    private Uri? address;
    private string profile="";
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
        Content=layout;layout.Children.Add(status);
        Loaded+=async(_,_)=>{if(active)await OpenAsync();};
        Unloaded+=async(_,_)=>{if(!PresentationFullscreen)await PauseAsync();};
    }
    public void Configure(int port,string directory)
    {address=new Uri($"http://127.0.0.1:{port}/phone/desktop.html?v={ObstacleTimer.Core.Wire.AppVersion}");profile=Path.Combine(directory,"monitor-webview");}
    public async void SetActive(bool value){active=value;if(value){await OpenAsync();if(browser?.CoreWebView2!=null)try{await browser.ExecuteScriptAsync("window.obstacleMonitor?.resume()");}catch{}}else await PauseAsync();}
    public async Task PauseAsync(){if(browser?.CoreWebView2!=null)try{await browser.ExecuteScriptAsync("window.obstacleMonitor?.pause()?.catch(()=>{})");}catch{}}
    private string desiredMode="live";private string? desiredHeat;
    public async Task ShowModeAsync(string mode,string? heat){desiredMode=mode;desiredHeat=heat;await OpenAsync();await ApplyModeAsync();}
    private async Task ApplyModeAsync(){if(browser?.CoreWebView2==null)return;string mode=System.Text.Json.JsonSerializer.Serialize(desiredMode),heat=System.Text.Json.JsonSerializer.Serialize(desiredHeat);try{await browser.ExecuteScriptAsync($"window.obstacleMonitor?.setMode({mode}); if({heat})window.obstacleMonitor?.setHeat({heat})");}catch{}}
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
        int ticket=++generation;
        var current=new WebView2();browser=current;layout.Children.Insert(0,current);
        status.Text="正在连接本机监看…";status.Visibility=Visibility.Visible;
        try{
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
                    if(value.ValueKind==JsonValueKind.Object&&value.TryGetProperty("type",out var type)&&type.ValueKind==JsonValueKind.String&&type.GetString()=="replayFullscreen"&&value.TryGetProperty("open",out var open)&&open.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        SetPresentationFullscreen(open.GetBoolean());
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
            PresentationFullscreen=true;presentationWindow=window;presentationRoot=root;previousParent=parent;
            previousIndex=parent.Children.IndexOf(this);previousRow=Grid.GetRow(this);previousColumn=Grid.GetColumn(this);previousRowSpan=Grid.GetRowSpan(this);previousColumnSpan=Grid.GetColumnSpan(this);
            rootMargin=root.Margin;monitorMargin=Margin;previousWindowStyle=window.WindowStyle;previousResizeMode=window.ResizeMode;previousWindowState=window.WindowState;previousWindowBounds=window.RestoreBounds;
            hiddenChrome=root.Children.Cast<UIElement>().Select(e=>(e,e.Visibility)).ToList();
            parent.Children.Remove(this);foreach(var item in hiddenChrome)item.Element.Visibility=Visibility.Collapsed;
            root.Margin=new Thickness(0);Margin=new Thickness(0);Grid.SetRow(this,0);Grid.SetColumn(this,0);Grid.SetRowSpan(this,Math.Max(1,root.RowDefinitions.Count));Grid.SetColumnSpan(this,Math.Max(1,root.ColumnDefinitions.Count));root.Children.Add(this);
            window.WindowState=WindowState.Normal;window.WindowStyle=WindowStyle.None;window.ResizeMode=ResizeMode.NoResize;window.WindowState=WindowState.Maximized;window.PreviewKeyDown+=PresentationKeyDown;
        }else{
            var window=presentationWindow;presentationRoot?.Children.Remove(this);
            if(hiddenChrome!=null)foreach(var item in hiddenChrome)item.Element.Visibility=item.Visibility;
            if(presentationRoot!=null)presentationRoot.Margin=rootMargin;
            Margin=monitorMargin;Grid.SetRow(this,previousRow);Grid.SetColumn(this,previousColumn);Grid.SetRowSpan(this,previousRowSpan);Grid.SetColumnSpan(this,previousColumnSpan);
            if(previousParent!=null)previousParent.Children.Insert(Math.Min(previousIndex,previousParent.Children.Count),this);
            if(window!=null){window.PreviewKeyDown-=PresentationKeyDown;if(window.IsVisible){window.WindowState=WindowState.Normal;window.WindowStyle=previousWindowStyle;window.ResizeMode=previousResizeMode;
                if(!previousWindowBounds.IsEmpty){window.Left=previousWindowBounds.Left;window.Top=previousWindowBounds.Top;window.Width=previousWindowBounds.Width;window.Height=previousWindowBounds.Height;}window.WindowState=previousWindowState;}}
            PresentationFullscreen=false;presentationWindow=null;presentationRoot=null;previousParent=null;hiddenChrome=null;
        }
    }
    private async void PresentationKeyDown(object sender,KeyEventArgs e){if(e.Key!=Key.Escape||!PresentationFullscreen)return;e.Handled=true;
        try{if(browser?.CoreWebView2!=null)await browser.ExecuteScriptAsync("window.obstacleMonitor?.exitFullscreen()");}catch{}finally{SetPresentationFullscreen(false);}}
    public void Suspend(){SetPresentationFullscreen(false);generation++;var old=browser;browser=null;if(old!=null){layout.Children.Remove(old);old.Dispose();}}
    public void Dispose()=>Suspend();
}
