using System.IO;
using System.Windows;
using System.Windows.Controls;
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
    public Uri? MonitorAddress=>address;
    public bool BrowserCreated=>browser!=null;
    public EmbeddedMonitor()
    {
        Content=layout;layout.Children.Add(status);
        Loaded+=async(_,_)=>{if(active)await OpenAsync();};
        Unloaded+=(_,_)=>Suspend();
    }
    public void Configure(int port,string directory)
    {address=new Uri($"http://127.0.0.1:{port}/phone/desktop.html");profile=Path.Combine(directory,"monitor-webview");}
    public async void SetActive(bool value){active=value;if(value)await OpenAsync();else Suspend();}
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
            core.Settings.AreHostObjectsAllowed=false;core.Settings.IsWebMessageEnabled=false;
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
            core.NavigationCompleted+=(_,e)=>{
                if(ticket!=generation)return;
                status.Visibility=e.IsSuccess?Visibility.Collapsed:Visibility.Visible;
                if(!e.IsSuccess)status.Text="监看暂时无法加载，请点上方“重连画面”。";
            };
            core.Navigate(address.AbsoluteUri);
        }catch(Exception ex){
            if(ticket!=generation)return;
            Suspend();status.Visibility=Visibility.Visible;status.Text="监看组件启动失败："+ex.Message+"。请点“重连画面”重试。";
        }
    }
    public async Task ReloadAsync(){Suspend();await OpenAsync();}
    public void Suspend(){generation++;var old=browser;browser=null;if(old!=null){layout.Children.Remove(old);old.Dispose();}}
    public void Dispose()=>Suspend();
}
