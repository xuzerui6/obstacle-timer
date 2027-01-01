using System.IO.Compression;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using ObstacleTimer.Core;

namespace ObstacleTimer.Live;

public sealed record CheckinRow(string Id,string Bib,string Name,string Team,string Division,string Group,string Sex,
    int Order=0,string Status="pending",string Rev="0")
{
    public string DisplayStatus => Status switch {"done"=>"已拍摄","absent"=>"缺席",_=>"待拍"};
}
public sealed record CheckinBoard(string Title,CheckinRow[] Rows,bool Active=false,string? Access=null,string? Pin=null)
{
    public static CheckinBoard FromDraw(string title,IEnumerable<Athlete> athletes,IEnumerable<Division> divisions)
    {
        var index=athletes.ToDictionary(x=>x.Id);
        var rows=new List<CheckinRow>();
        var seen=new HashSet<string>();
        foreach(var d in divisions)
        {
            var sex=d.Name.EndsWith("男子")?"男":d.Name.EndsWith("女子")?"女":"未指定";
            string age=sex=="未指定"?d.Name:d.Name[..^2];
            var first=d.OriginalStarts.Length>0?d.OriginalStarts:d.Starts.Distinct().ToArray();
            foreach(var id in first)
            {
                if(!index.TryGetValue(id,out var a)||!seen.Add(id))throw new InvalidOperationException("请核对出发名单");
                rows.Add(new(CheckinClient.Hash(a.Id),a.Bib,a.Name,a.Team,d.Name,age==""?"未分组":age,sex));
            }
        }
        if(rows.Count==0)throw new InvalidOperationException("请先在竞赛编排中确认出发顺序");
        return new(title,rows.ToArray());
    }
}

public sealed class CheckinClient : IDisposable
{
    readonly HttpClient http;
    public string Url=>http.BaseAddress!.AbsoluteUri;
    internal static string Hash(string value)=>Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];
    public CheckinClient(Guid eventId,string key,HttpMessageHandler? transport=null)
    {
        if(!CloudPublisher.ValidKey(key))throw new InvalidOperationException("请先配置发布密钥");
        http=new HttpClient(transport??new SocketsHttpHandler {AllowAutoRedirect=false,ConnectTimeout=TimeSpan.FromSeconds(8)})
        {
            BaseAddress=new Uri(CloudPublisher.Origin+"/checkin/"+Hash("checkin:"+eventId.ToString("N"))+"/"),
            Timeout=TimeSpan.FromSeconds(35)
        };
        http.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",key);
    }
    static void Verify(HttpResponseMessage r)
    {
        if(r.IsSuccessStatusCode)return;
        throw new InvalidOperationException((int)r.StatusCode switch {
            401=>"发布密钥无效",404=>"检录服务未部署或记录不存在",409=>"名单或照片已变更，请刷新。已拍选手变更前请先导出并核对照片",
            413=>"文件过大",415=>"需要 JPEG 照片",429=>"请求繁忙，请稍后再试",_=>"检录服务返回 "+(int)r.StatusCode
        });
    }
    public async Task<CheckinBoard> Status()
    {
        using var r=await http.GetAsync("status");return await Parse(r);
    }
    static async Task<CheckinBoard> Parse(HttpResponseMessage r)
    {
        Verify(r);
        return await r.Content.ReadFromJsonAsync<CheckinBoard>()??throw new IOException("检录状态无效");
    }
    public async Task<CheckinBoard> Open(CheckinBoard data)
    {
        using var r=await http.PostAsJsonAsync("open",new{data.Title,rows=data.Rows.Select(x=>new{x.Id,x.Bib,x.Name,x.Sex,x.Team,x.Group,x.Division})});
        return await Parse(r);
    }
    public async Task<CheckinBoard> Close()
    {
        using var r=await http.PostAsync("close",null);return await Parse(r);
    }
    public async Task Clear()
    {
        using var r=await http.DeleteAsync("clear");Verify(r);
    }
    public async Task<byte[]> View(CheckinRow row)
    {
        using var r=await http.GetAsync("photo/"+row.Id);Verify(r);
        return await r.Content.ReadAsByteArrayAsync();
    }
    public async Task<CheckinBoard> Change(CheckinRow row,byte[]? jpeg)
    {
        using var msg=new HttpRequestMessage(HttpMethod.Post,(jpeg==null?"reset/":"photo/")+row.Id);
        msg.Headers.TryAddWithoutValidation("If-Match",row.Rev);
        if(jpeg!=null){
            msg.Content=new ByteArrayContent(jpeg);
            msg.Content.Headers.ContentType=new MediaTypeHeaderValue("image/jpeg");
        }
        using var r=await http.SendAsync(msg);return await Parse(r);
    }
    public async Task Export(string path)
    {
        var tmp=path+"."+Guid.NewGuid().ToString("N")+".partial";
        try{
            using var r=await http.GetAsync("export",HttpCompletionOption.ResponseHeadersRead);
            Verify(r);
            using var limit=new CancellationTokenSource(TimeSpan.FromMinutes(20));
            await using(var file=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,true))
                await r.Content.CopyToAsync(file,limit.Token);
            using(var zip=ZipFile.OpenRead(tmp))
                if(!zip.Entries.Any(x=>x.Name.EndsWith(".jpg"))||zip.GetEntry("检录统计表.xlsx")==null)
                    throw new IOException("导出不完整，请重试");
            File.Move(tmp,path,true);
        }finally{File.Delete(tmp);}
    }
    public void Dispose()=>http.Dispose();
}
