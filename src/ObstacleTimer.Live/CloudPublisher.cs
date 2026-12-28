using System.Net.Http.Headers;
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
    int force;
    public void Retry() { Interlocked.Exchange(ref force,1); Changed(); }
    public void Changed()
    {
        try { retry.Release(); }
        catch(SemaphoreFullException) { /* A retry is already queued. */ }
    }

    public CloudPublisher(string local,string key,HttpMessageHandler? transport=null, Publication? publication=null,bool? showNames=null)
    {
        if(!Uri.TryCreate(local,UriKind.Absolute,out var uri)||uri.Host!="127.0.0.1"||uri.Scheme!="http")
            throw new ArgumentException("需要本机成绩页");
        if(!Regex.IsMatch(key,@"\A[a-f0-9]{64}\z"))
            throw new ArgumentException("未配置发布凭据");
        this.publication=publication;
        publication?.SetEnabled(true,showNames);
        Url=$"https://live.snowbaby-sports.online:8443/e/{publication?.Id ?? Guid.NewGuid():N}/";
        worker=Task.Run(()=>Run(local,key,transport,stop.Token));
    }

    async Task Run(string local,string key,HttpMessageHandler? transport,CancellationToken token)
    {
        using var source=new HttpClient(new HttpClientHandler{UseProxy=false,AllowAutoRedirect=false}){Timeout=TimeSpan.FromSeconds(3)};
        using var target=new HttpClient(transport??new HttpClientHandler{AllowAutoRedirect=false}){Timeout=TimeSpan.FromSeconds(6)};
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
                    using var reply=await target.SendAsync(request,token);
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
                    sent=data;
                    next=Environment.TickCount64+10000;
                    status="已同步";
                }
            }
            catch(Exception e) when(e is HttpRequestException or OperationCanceledException or IOException)
            {
                sent=null;
                status=reading ? "读取失败，待重试" : e switch
                {
                    HttpRequestException { StatusCode: System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Unauthorized } => "发布凭据无效",
                    HttpRequestException { StatusCode: not null } => "云端拒收，待重试",
                    _ => "连接中断，待补传"
                };
            }
            // Wake on commit. Keep a fallback for changes made outside this hub.
            if(sent==null)
            {
                var until=Environment.TickCount64+3000;
                while(Volatile.Read(ref force)==0 && until-Environment.TickCount64 is >0 and var remaining)
                    await retry.WaitAsync((int)remaining,token);
            }
            else await retry.WaitAsync(1000,token);
            if(Interlocked.Exchange(ref force,0)!=0)next=0;
        }
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        try{await worker;}catch(OperationCanceledException){}
        finally{stop.Dispose();}
    }
}