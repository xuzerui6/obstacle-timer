namespace ObstacleTimer.Core;

public sealed record MixedSlot(string Age, int Group, bool Women, bool Final)
{
    public string Label => $"{Age} 混合团体 {(Women?"女子":"男子")}" + (Final?"决赛":$"预赛 第{Group}组");
}

public sealed record TeamTime(string Man,string Woman,long? TotalUs,string Total,bool Pending);
public sealed record MixedResult(MixedEntry Entry,TeamTime Qualifying,TeamTime? Final,int? Rank,int? Overall,bool Tie,bool FinalTie);

public static class MixedRace
{
    public static MixedSlot? Next(MixedEntry[] entries,IEnumerable<Heat> heats)
    {
        if(entries.Length==0 || entries.Any(t=>t.Group<1)) return null;
        string age=entries[0].Age;
        bool final=entries.Any(t=>t.FinalSeed>0);
        var existing=heats.Where(h=>!h.Deleted && h.Mixed?.Age==age).Select(h=>h.Mixed).ToHashSet();
        int[] groups=final?[1]:entries.Select(t=>t.Group).Distinct().Order().ToArray();
        return (from women in new[]{false,true} from number in groups
                select new MixedSlot(age,number,women,final)).FirstOrDefault(s=>!existing.Contains(s));
    }

    public static MixedResult[] Results(MixedEntry[] entries,IEnumerable<Heat> heats,IEnumerable<RaceRun> runs)
    {
        if(entries.Length==0) return [];
        var stages=heats.Where(h=>!h.Deleted && h.Mixed?.Age==entries[0].Age).ToDictionary(h=>h.Mixed!);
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
                if(r.Start==null || r.Start.Source=="simulation" || r.ElapsedUs is not long us)
                {
                    pending=true;
                    return r.Start?.Source=="simulation"?"模拟":"待核对";
                }
                value=h.Profile.Round(us);
                return h.Profile.Format(us);
            }
            string man=Leg(men,t.Man,out var a),woman=Leg(women,t.Woman,out var b);
            long? sum=a+b;
            return new(man,woman,sum,sum.HasValue?men!.Profile.Format(sum.Value):pending?"—":"待裁定",pending);
        }
        var rows=entries.Select(t=>new MixedResult(t,Time(t,false),t.FinalSeed>0?Time(t,true):null,null,null,false,false)).ToArray();
        bool ready=rows.All(r=>!r.Qualifying.Pending);
        bool finished=rows.Count(r=>r.Final is {Pending:false})==4;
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
            if(finished && r.Final==null && rank.HasValue)
            {
                overall=5+rows.Count(x=>x.Final==null && x.Qualifying.TotalUs<q);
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
        var existing=Heats.FirstOrDefault(h=>!h.Deleted && h.Mixed?.Age==age);
        var group=slot.Final?entries.Where(t=>t.FinalSeed>0).OrderBy(t=>t.FinalSeed).ToArray()
            :entries.Where(t=>t.Group==slot.Group).ToArray();
        if(slot.Final && group.Length!=4) throw new DomainException("请核对四支决赛队");
        var heat=PrepareHeat(group.Select(t=>slot.Women?t.Woman:t.Man),slot.Label,existing?.Profile??profile,phase:HeatPhase.MixedTeam);
        heat.Mixed=slot;
        return heat;
    }

    public void ConfirmMixed(string age,string[] men)
    {
        var entries=Teams.Where(t=>t.Age==age).ToArray();
        var rows=MixedRace.Results(entries,Heats,Runs);
        if(ActiveHeat!=null || entries.Any(t=>t.FinalSeed>0) || rows.Any(r=>r.Qualifying.Pending) ||
           men.Distinct().Count()!=4 || men.Length!=4 || rows.Count(r=>r.Rank!=null && men.Contains(r.Entry.Man))!=4)
            throw new DomainException("请完成全部预赛并确认四支有效队伍");
        var cutoff=rows.Where(r=>men.Contains(r.Entry.Man)).Max(r=>r.Qualifying.TotalUs);
        if(rows.Any(r=>!men.Contains(r.Entry.Man) && r.Qualifying.TotalUs<cutoff))
            throw new DomainException("仅可在晋级线并列的队伍之间调整名单");
        Teams=Teams.Select(t=>t.Age==age?t with {FinalSeed=Array.IndexOf(men,t.Man)+1}:t).ToList();
    }
}
