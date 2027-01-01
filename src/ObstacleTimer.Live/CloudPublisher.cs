using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.RegularExpressions;

namespace ObstacleTimer.Live;

public sealed class CloudPublisher : IAsyncDisposable
{
    readonly CancellationTokenSource stop = new();
    readonly Task worker;
    volatile string status = "正在连接";
    public string Status => status;
    public string Url { get; }
    readonly SemaphoreSlim retry = new(0,1);
    readonly Publication? publication;
    long lastAck;
    public DateTimeOffset? LastAck => Interlocked.Read(ref lastAck) is > 0 and var ticks
        ? new DateTimeOffset(ticks,TimeSpan.Zero) : publication?.LastUpload;
    public bool UploadedThisSession => Interlocked.Read(ref lastAck)>0;
    public static bool ValidKey(string key) => Regex.IsMatch(key,@"\A[a-f0-9]{64}\z");
    internal const string Origin="https://live.snowbaby-sports.online:8443";
    public static async Task<bool> Reachable(HttpMessageHandler? transport=null)
    {
        using var client=OpenTarget(transport);
        // The service deliberately hides its root. Never send credentials or an event ID here.
        using var reply=await client.GetAsync(Origin+"/",HttpCompletionOption.ResponseHeadersRead);
        return reply.StatusCode==System.Net.HttpStatusCode.NotFound &&
            reply.Headers.CacheControl?.NoStore==true &&
            reply.Headers.TryGetValues("X-Robots-Tag",out var tags) && tags.Contains("noindex");
    }
    int force;
    public void Retry() { Interlocked.Exchange(ref force,1); Changed(); }
    public void Changed()
    {
        try { retry.Release(); }
        catch(SemaphoreFullException) { /* A retry is already queued. */ }
    }

    // Virtual adapters may remain online when the physical uplink disappears.
    // Address changes are a wake-up signal only. Never gate uploads on OS status.
    void AddressChanged(object? sender,EventArgs args)=>Retry();

    static HttpClient OpenTarget(HttpMessageHandler? transport)=>new(transport??
        new SocketsHttpHandler{AllowAutoRedirect=false,ConnectTimeout=TimeSpan.FromSeconds(3)})
        {Timeout=TimeSpan.FromSeconds(6)};

    // Only the publishing worker owns the pool. Do not close a POST from the OS callback.
    sealed class UploadConnection(HttpMessageHandler? transport):IDisposable
    {
        public HttpClient Client {get;private set;}=OpenTarget(transport);
        public void Reset()
        {
            if(transport!=null)return;
            Client.Dispose();
            Client=OpenTarget(null);
        }
        public void Dispose()=>Client.Dispose();
    }

    static string Failure(Exception error)=>error switch
    {
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Unauthorized } => "发布凭据无效",
        HttpRequestException { StatusCode: {} code } => $"云端返回 {(int)code}，待重试",
        OperationCanceledException => "连接超时，待补传",
        HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } => "域名解析失败，待补传",
        HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } => "安全连接失败，待补传",
        _ => "连接中断，待补传"
    };

    public CloudPublisher(string local,string key,HttpMessageHandler? transport=null, Publication? publication=null,bool? showNames=null)
    {
        if(!Uri.TryCreate(local,UriKind.Absolute,out var uri)||uri.Host!="127.0.0.1"||uri.Scheme!="http")
            throw new ArgumentException("需要本机成绩页");
        if(!ValidKey(key))
            throw new ArgumentException("未配置发布凭据");
        this.publication=publication;
        publication?.SetEnabled(true,showNames);
        Url=$"{Origin}/e/{publication?.Id ?? Guid.NewGuid():N}/";
        worker=Task.Run(()=>Run(local,key,transport,stop.Token));
    }

    async Task Run(string local,string key,HttpMessageHandler? transport,CancellationToken token)
    {
        bool listening=false;
        try
        {
            if(OperatingSystem.IsWindows())
            {
                try { NetworkChange.NetworkAddressChanged+=AddressChanged; listening=true; }
                catch(NetworkInformationException) { /* Timed retries remain available. */ }
            }
            await Publish(local,key,transport,token);
        }
        finally
        {
            if(listening) NetworkChange.NetworkAddressChanged-=AddressChanged;
        }
    }

    async Task Publish(string local,string key,HttpMessageHandler? transport,CancellationToken token)
    {
        using var source=new HttpClient(new HttpClientHandler{UseProxy=false,AllowAutoRedirect=false}){Timeout=TimeSpan.FromSeconds(3)};
        using var connection=new UploadConnection(transport);
        int failures=0;
        string? sent=null;
        long next=0;
        while(!token.IsCancellationRequested)
        {
            bool reading=true;
            try
            {
                var data=await source.GetStringAsync(local+"snapshot",token);
                if(data!=sent||Environment.TickCount64>=next)
                {
                    reading=false;
                    if(data!=sent && status is "正在连接" or "已同步") status="同步中";
                    using var request=new HttpRequestMessage(HttpMethod.Post,Url+"snapshot");
                    request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",key);
                    request.Content=new StringContent(data,Encoding.UTF8,"application/json");
                    using var reply=await connection.Client.SendAsync(request,token);
                    if(reply.StatusCode!=System.Net.HttpStatusCode.NoContent)
                        throw new HttpRequestException("发布失败",null,reply.StatusCode);
                    var now=DateTimeOffset.UtcNow;
                    Interlocked.Exchange(ref lastAck,now.UtcTicks);
                    if(sent!=data) {
                        try { publication?.Acknowledge(now); }
                        catch(Exception e) when(e is IOException or UnauthorizedAccessException)
                        {
                            status="已上传，回执保存失败";
                            sent=null;
                            await retry.WaitAsync(3000,token);
                            continue;
                        }
                    }
                    failures=0;
                    sent=data;
                    next=Environment.TickCount64+10000;
                    status="已同步";
                }
            }
            catch(Exception e) when(e is HttpRequestException or OperationCanceledException or IOException)
            {
                sent=null;
                token.ThrowIfCancellationRequested();
                status=reading ? "读取失败，待重试" : Failure(e);
                if(!reading && e is not HttpRequestException { StatusCode: not null })
                {
                    failures++;
                    connection.Reset();
                }
            }
            // Wake on commit. Keep a fallback for changes made outside this hub.
            if(sent==null)
            {
                var until=Environment.TickCount64+(failures==1 ? 1000 : 3000);
                while(Volatile.Read(ref force)==0 && until-Environment.TickCount64 is >0 and var remaining)
                    await retry.WaitAsync((int)remaining,token);
            }
            else await retry.WaitAsync(1000,token);
            if(Interlocked.Exchange(ref force,0)!=0)
            {
                next=0;
                connection.Reset();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        try{await worker;}catch(OperationCanceledException){}
        finally{stop.Dispose();}
    }
}