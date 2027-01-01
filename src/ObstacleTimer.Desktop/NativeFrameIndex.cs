using System.Text.Json;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

// Immutable indexes are safe for concurrent readers even after cache eviction.
public sealed class NativeFrameIndex
{
    public JsonElement Frames { get; }
    public JsonElement Alignment { get; }
    public long[] Pts { get; }
    private readonly long[] clients;
    private readonly int[] broken;
    public NativeFrameIndex(JsonElement frames,JsonElement alignment)
    {
        Frames=frames.Clone();Alignment=alignment.Clone();
        Pts=frames.GetProperty("framePtsUs").EnumerateArray().Select(x=>x.GetInt64()).ToArray();
        clients=frames.TryGetProperty("frameClientUs",out var times)&&times.ValueKind==JsonValueKind.Array?times.EnumerateArray().Select(x=>x.GetInt64()).ToArray():[];
        broken=new int[Pts.Length];
        for(int i=0;i<Pts.Length;i++){
            if(Pts[i]<0||i>0&&Pts[i]<=Pts[i-1])throw new DomainException("原片帧索引重复或回拨");
            broken[i]=(i>0?broken[i-1]:0)+(i>0&&clients.Length==Pts.Length&&clients[i]<=clients[i-1]?1:0);
        }
    }
    public long? ClientAt(long pts){int i=Array.BinarySearch(Pts,pts);return i>=0&&clients.Length==Pts.Length?clients[i]:null;}
    public long? PrecisionClientAt(long pts)
    {
        int index = Array.BinarySearch(Pts, pts);
        return index >= 0 && clients.Length == Pts.Length && clients[0] > 0 && broken[index] == 0 ? clients[index] : null;
    }

    public TimingHub.NativeFrameTime FromZero(TimingHub.NativeVideoZero zero,long framePts)
    {
        int index=Array.BinarySearch(Pts,framePts),origin=Array.BinarySearch(Pts,zero.FramePtsUs);
        if(index<0||origin<0)throw new DomainException("所选帧或基准帧不在原片索引中");
        TimingHub.NativeFrameTime Missing(string reason)=>new(null,null,reason);
        if(index<origin)return Missing("所选帧在片段0秒之前，请重新选择片段基准");
        if(zero.DeviceUs==null)return Missing("片段基准电计时间待核验："+zero.Reason);
        if(!Frames.TryGetProperty("cameraMappingVerified",out var valid)||valid.ValueKind!=JsonValueKind.True||clients.Length!=Pts.Length)return Missing("原片帧时钟待核验");
        if(clients[origin]<=0||broken[index]!=broken[origin])return Missing("片段采集时钟回拨，需人工核验");
        if(Alignment.ValueKind==JsonValueKind.Object&&Alignment.TryGetProperty("invalidFromClientUs",out var invalid)&&invalid.ValueKind==JsonValueKind.Number&&clients[index]>=invalid.GetInt64())return Missing("片段跨越时钟中断，需人工核验");
        long delta=framePts-zero.FramePtsUs;
        if(delta>=86400000000||zero.DeviceUs.Value+delta is <0 or >=86400000000)return Missing("片段跨午夜，需人工核验");
        long device=zero.DeviceUs.Value+delta;
        return new(device,zero.StartDeviceUs is long start&&device>=start?device-start:null,"固定基准T₀＋原片实际PTS差 · "+(zero.SyncBounds is {} verified ? $"基准对时{verified.Grade}级" : "人工视频／精度未验收"));
    }
}

public sealed partial class TimingHub
{
    private sealed record CachedNativeClock(string Key,NativeFrameIndex Index,string EvidenceHash,long Bytes,string FramesReceipt,string AlignmentReceipt);
    private readonly object indexGate=new();
    private readonly Dictionary<string,CachedNativeClock> nativeIndexes=[];
    private readonly LinkedList<string> nativeIndexOrder=[];
    private CachedNativeClock ReadNativeClock(string id)
    {
        string folder=NativeFolder(id),frameFile=NativeFile(folder,"frames"),alignmentFile=NativeFile(folder,"alignment");
        string framesHash,alignmentHash;
        lock(gate){framesHash=store.EvidenceHash("native-"+id,"frames",id);alignmentHash=store.EvidenceHash("native-"+id,"alignment",id);}
        if(framesHash.Length==0)throw new DomainException("请等待原片帧索引完整接收");
        var fi=new FileInfo(frameFile);var ai=new FileInfo(alignmentFile);
        string key=framesHash+alignmentHash+fi.Length+":"+fi.LastWriteTimeUtc.Ticks+(alignmentHash.Length>0?":"+ai.Length+":"+ai.LastWriteTimeUtc.Ticks:"");
        lock(indexGate)if(nativeIndexes.TryGetValue(id,out var old)&&old.Key==key){nativeIndexOrder.Remove(id);nativeIndexOrder.AddLast(id);return old;}
        string frameJson=File.ReadAllText(frameFile),alignmentJson=alignmentHash.Length>0?File.ReadAllText(alignmentFile):"{}";
        using var frames=JsonDocument.Parse(frameJson);using var alignment=JsonDocument.Parse(alignmentJson);
        string digest=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(frameJson+"\n"+alignmentJson))).ToLowerInvariant();
        var index=new NativeFrameIndex(frames.RootElement,alignment.RootElement);
        long bytes=3L*(frameJson.Length+alignmentJson.Length)+20L*index.Pts.Length;
        var entry=new CachedNativeClock(key,index,digest,bytes,framesHash,alignmentHash);
        lock(indexGate){
            nativeIndexes.Remove(id);nativeIndexOrder.Remove(id);
            if(bytes<=128L*1024*1024){nativeIndexes[id]=entry;nativeIndexOrder.AddLast(id);}
            while(nativeIndexes.Count>3||nativeIndexes.Values.Sum(x=>x.Bytes)>128L*1024*1024){string first=nativeIndexOrder.First!.Value;nativeIndexOrder.RemoveFirst();nativeIndexes.Remove(first);}
        }
        return entry;
    }
}
