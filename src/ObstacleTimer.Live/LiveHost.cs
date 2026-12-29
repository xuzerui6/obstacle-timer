using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using ObstacleTimer.Core;

namespace ObstacleTimer.Live;

public sealed class LiveHost : IAsyncDisposable
{
    readonly WebApplication app;
    readonly SqliteConnection db;
    readonly SemaphoreSlim refresh = new(1,1);
    readonly string path = "/results/"+Wire.Id()+"/";
    long version=-1;
    public enum Disclosure { Numbers, Names, NamesAndTeams }
    public volatile Disclosure PublicFields;
    Disclosure cachedFields;
    string? data;
    string etag="";
    public string Url => app.Urls.Single().TrimEnd('/')+path;

    LiveHost(string directory,int port)
    {
        var file=Path.Combine(directory,"timing.sqlite");
        if(!File.Exists(file)) throw new FileNotFoundException("赛事数据库不存在");
        db = new(new SqliteConnectionStringBuilder{
            DataSource=file,Mode=SqliteOpenMode.ReadOnly,Pooling=false,DefaultTimeout=1
        }.ToString());
        var builder=WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k=>k.Listen(IPAddress.Loopback,port));
        app=builder.Build();
        app.Use(async (ctx,next)=>{
            var request=ctx.Request;
            if(request.Host.Host!="127.0.0.1" || !HttpMethods.IsGet(request.Method) ||
                request.Headers["Sec-Fetch-Site"]=="cross-site" ||
                (request.Headers.Origin.Count>0 && request.Headers.Origin!="http://"+request.Host.Value))
            {
                ctx.Response.StatusCode=404;
                return;
            }
            ctx.Response.Headers.CacheControl="no-store";
            ctx.Response.Headers["Referrer-Policy"]="no-referrer";
            ctx.Response.Headers["Content-Security-Policy"]="default-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
            await next(ctx);
        });
        foreach(var (asset,type) in new[]{("board.html","text/html"),("board.js","text/javascript"),("live.css","text/css"),("mountains.svg","image/svg+xml")})
        {
            using var stream=typeof(LiveHost).Assembly.GetManifestResourceStream("board."+asset) ?? throw new InvalidOperationException(asset);
            using var bytes=new MemoryStream();
            stream.CopyTo(bytes);
            var blob=bytes.ToArray();
            app.MapGet(path+(asset=="board.html"?"":asset),()=>Results.Bytes(blob,type+"; charset=utf-8"));
        }
        app.MapGet(path+"snapshot",(Func<HttpContext,Task<IResult>>)Snapshot);
    }

    // The SQLite commit is the durable source. Even after restart the first poll
    // projects the latest state, never a replay of older superseded results.
    async Task<IResult> Snapshot(HttpContext ctx)
    {
        await refresh.WaitAsync(ctx.RequestAborted);
        try
        {
            if(db.State!=System.Data.ConnectionState.Open){ db.Open();version=-1; }
            using var change=db.CreateCommand();
            change.CommandText="PRAGMA data_version";
            var current=(long)change.ExecuteScalar()!;
            var fields=ctx.Request.Query["local"]=="1" ? Disclosure.NamesAndTeams : PublicFields;
            if(version!=current || fields!=cachedFields)
            {
                var fresh=JsonSerializer.Serialize(Scoreboard.Read(db,fields!=Disclosure.Numbers,fields==Disclosure.NamesAndTeams),Wire.Json);
                if(data!=fresh){data=fresh;etag="\""+Wire.Id()+"\"";}
                cachedFields=fields;
                version=current;
            }
            ctx.Response.Headers.ETag=etag;
            if(ctx.Request.Headers.IfNoneMatch==etag) return Results.StatusCode(304);
            return Results.Text(data,"application/json; charset=utf-8");
        }
        catch(Exception ex)
        {
            Console.Error.WriteLine("Live snapshot: "+ex.GetType().Name);
            db.Close(); version=-1;
            return Results.StatusCode(503);
        }
        finally { refresh.Release(); }
    }

    public static async Task<LiveHost> Start(string directory,int port=0)
    {
        var host=new LiveHost(directory,port);
        try{await host.app.StartAsync();return host;}
        catch{await host.DisposeAsync();throw;}
    }
    public async ValueTask DisposeAsync()
    {
        await app.StopAsync();
        await app.DisposeAsync();
        db.Dispose();
        refresh.Dispose();
    }
}
