namespace ObstacleTimer.Core;

public sealed record MixedSlot(string Age, int Group, bool Women, bool Final)
{
    public string Label => $"{Age} 混合团体 {(Women?"女子":"男子")}" + (Final?"决赛":$"预赛 第{Group}组");
}

public sealed record TeamTime(string Man,string Woman,long? TotalUs,string Total,bool Pending)
{
    [System.Text.Json.Serialization.JsonIgnore] public long? ManUs { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public long? WomanUs { get; init; }
}
public sealed record MixedResult(MixedEntry Entry,TeamTime Qualifying,TeamTime? Final,int? Rank,int? Overall,bool Tie,bool FinalTie);

public static class MixedRace
{
    // RaceRun retains microseconds. Never apply the individual qualification profile to a team.
    public static string Seconds(long us) =>
        (us / 1_000_000m).ToString("F6", System.Globalization.CultureInfo.InvariantCulture);

    public static int FinalCount(IEnumerable<MixedResult> rows) => Math.Min(4,rows.Count(r=>r.Rank.HasValue));

    public static MixedSlot? Next(MixedEntry[] entries,IEnumerable<Heat> heats)
    {
        if(entries.Length==0 || entries.Any(t=>t.Group<1)) return null;
        string age=entries[0].Age;
        bool final=entries.Any(t=>t.FinalSeed>0);
        var existing=heats.Where(h=>!h.Deleted && h.ReplacedByHeatId==null && h.Mixed?.Age==age).Select(h=>h.Mixed).ToHashSet();
        int[] groups=final?[1]:entries.Select(t=>t.Group).Distinct().Order().ToArray();
        return (from women in new[]{false,true} from number in groups
                select new MixedSlot(age,number,women,final)).FirstOrDefault(s=>!existing.Contains(s));
    }

    public static MixedResult[] Results(MixedEntry[] entries,IEnumerable<Heat> heats,IEnumerable<RaceRun> runs)
    {
        if(entries.Length==0) return [];
        var stages=heats.Where(h=>!h.Deleted && h.ReplacedByHeatId==null && h.Mixed?.Age==entries[0].Age).ToDictionary(h=>h.Mixed!);
        var stageIds=stages.Values.Select(h=>h.Id).ToHashSet();
        var scores=runs.Where(r=>!r.HeatDeleted && r.HeatId!=null && stageIds.Contains(r.HeatId))
            .ToLookup(r=>(r.HeatId,r.Athlete.Id));
        TeamTime Time(MixedEntry t,bool final)
        {
            var slot=new MixedSlot(t.Age,final?1:t.Group,false,final);
            var men=stages.GetValueOrDefault(slot);
            var women=stages.GetValueOrDefault(slot with {Women=true});
            bool pending=false;
            string Leg(Heat? h,string id,out long? value)
            {
                value=null;
                var r=h==null?null:scores[(h.Id,id)].FirstOrDefault();
                if(h?.State!=HeatState.Closed || r==null || !r.IsTerminal)
                {
                    pending=true;
                    return h==null?"—":"待确认";
                }
                if(r.State!=RunState.Confirmed) return r.State.ToString().ToUpperInvariant();
                if((r.Start==null && r.OfficialSource!="manual-entry") || r.Start?.Source=="simulation" || r.ElapsedUs is not long us)
                {
                    pending=true;
                    return r.Start?.Source=="simulation"?"模拟":"待核对";
                }
                value=us;
                return Seconds(us);
            }
            string man=Leg(men,t.Man,out var a),woman=Leg(women,t.Woman,out var b);
            long? sum=a+b;
            bool dns=(man=="DNS" && (woman=="DNS" || b.HasValue)) || (woman=="DNS" && a.HasValue);
            return new(man,woman,sum,sum.HasValue?Seconds(sum.Value):pending?"—":dns?"DNS":"待裁定",pending){ManUs=a,WomanUs=b};
        }
        var rows=entries.Select(t=>new MixedResult(t,Time(t,false),t.FinalSeed>0?Time(t,true):null,null,null,false,false)).ToArray();
        bool ready=rows.All(r=>!r.Qualifying.Pending);
        int finalists=rows.Count(r=>r.Final!=null);
        bool finished=finalists>0 && rows.All(r=>r.Final?.Pending!=true);
        // Only the agreed case is automatic. Other missing or disputed results require review.
        bool singleDns=finished && finalists==4 && rows.Count(r=>r.Final?.TotalUs!=null)==3;
        return rows.Select(r=>
        {
            var q=r.Qualifying.TotalUs;
            int? rank=ready && q.HasValue ? rows.Count(x=>x.Qualifying.TotalUs<q)+1:null;
            bool tie=rank.HasValue && rows.Count(x=>x.Qualifying.TotalUs==q)>1;
            long? f=r.Final?.TotalUs;
            int? overall=null;
            bool finalTie=false;
            if(finished && r.Final!=null && f.HasValue)
            {
                overall=1+rows.Count(x=>x.Final?.TotalUs<f);
                finalTie=rows.Count(x=>x.Final?.TotalUs==f)>1;
            }
            if(singleDns && r.Final?.Total=="DNS") overall=4;
            if(finished && r.Final==null && rank.HasValue)
            {
                overall=finalists+1+rows.Count(x=>x.Final==null && x.Qualifying.TotalUs<q);
                finalTie=rows.Count(x=>x.Final==null && x.Qualifying.TotalUs==q)>1;
            }
            return r with {Rank=rank,Tie=tie,Overall=overall,FinalTie=finalTie};
        }).OrderBy(r=>r.Overall??int.MaxValue).ThenBy(r=>r.Rank??int.MaxValue).ThenBy(r=>r.Entry.Group).ToArray();
    }
}

public sealed partial class RaceEngine
{
    public Heat StartMixed(string age,TimingProfile profile)
    {
        var entries=Teams.Where(t=>t.Age==age).ToArray();
        var slot=MixedRace.Next(entries,Heats)??throw new DomainException("请核对抽签、晋级名单或最终成绩");
        var existing=Heats.FirstOrDefault(h=>!h.Deleted && h.ReplacedByHeatId==null && h.Mixed?.Age==age);
        var group=slot.Final?entries.Where(t=>t.FinalSeed>0).OrderBy(t=>t.FinalSeed).ToArray()
            :entries.Where(t=>t.Group==slot.Group).ToArray();
        if(slot.Final && (group.Length is <1 or >4)) throw new DomainException("请核对决赛队伍");
        var heat=PrepareHeat(group.Select(t=>slot.Women?t.Woman:t.Man),slot.Label,existing?.Profile??profile,phase:HeatPhase.MixedTeam);
        heat.Mixed=slot;
        return heat;
    }

    public Heat RepeatMixed(string id, int version)
    {
        var old = EditableHeat(id, version);
        if (old.Phase != HeatPhase.MixedTeam || old.Mixed is not {} slot ||
            old.Start == null && (old != ActiveHeat || !old.RecordingSaveConfirmed))
            throw new DomainException("混合团体未起跑时请先保存本组录像");
        if (ActiveHeat is {} active && active != old)
            throw new DomainException("请先处理当前采集组，再安排其他组重跑");
        if (old.RecordingLive || !old.RecordingStopped)
            throw new DomainException("请先停止录像，等待手机保存原片");
        var members = Members(old).ToArray();
        int attempt = Heats.Count(h => h.Mixed == slot);
        var originalState = old.State;
        // PrepareHeat requires an empty capture slot. Restore it on validation
        // failure even when used without the desktop transaction.
        old.State = HeatState.Closed;
        Heat repeat;
        try
        {
            repeat = PrepareHeat(members.Select(r => r.Athlete.Id), $"{slot.Label} · 重跑 {attempt}",
                old.Profile, old.RequireRecordingBeforeStart, phase: HeatPhase.MixedTeam);
        }
        catch { old.State = originalState; throw; }
        repeat.Mixed = slot;
        repeat.ReplacesHeatId = old.Id;
        old.ReplacedByHeatId = repeat.Id;
        old.AcceptingFinishes = false;
        old.Version++;
        foreach (var run in members.Where(r => !r.IsTerminal)) run.State = RunState.Pending;
        Audit(old, "mixedSuperseded", $"保留原片和原成绩，仅统计重跑组 {repeat.Id}");
        Audit(repeat, "mixedRepeat", $"重新计时，原组 {old.Id}");
        return repeat;
    }

    public void ConfirmMixed(string age,string[] men)
    {
        var entries=Teams.Where(t=>t.Age==age).ToArray();
        var rows=MixedRace.Results(entries,Heats,Runs);
        int count=MixedRace.FinalCount(rows);
        if(count==0 || ActiveHeat!=null || entries.Any(t=>t.FinalSeed>0) || rows.Any(r=>r.Qualifying.Pending) ||
           men.Distinct().Count()!=count || men.Length!=count || rows.Count(r=>r.Rank!=null && men.Contains(r.Entry.Man))!=count)
            throw new DomainException("请完成全部预赛，按有效成绩确认晋级名单（最多四队）");
        var cutoff=rows.Where(r=>men.Contains(r.Entry.Man)).Max(r=>r.Qualifying.TotalUs);
        if(rows.Any(r=>!men.Contains(r.Entry.Man) && r.Qualifying.TotalUs<cutoff))
            throw new DomainException("仅可在晋级线并列的队伍之间调整名单");
        Teams=Teams.Select(t=>t.Age==age?t with {FinalSeed=Array.IndexOf(men,t.Man)+1}:t).ToList();
    }
}
