using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

// A row belongs to a division, never to a single timing impulse or start.
public enum OverviewState { Waiting, Live, Attention, Complete }
public enum OverviewTarget { Draw, Timing, Standings, Bracket, Teams }

public sealed record OverviewPhase(string Name, int Done, int Total, OverviewState State)
{
    public string Progress => Total==0 ? "—" : $"{Done} / {Total}";
    public string Hint => Total==0 ? $"{Name} · 未编排" : $"{Name} · 已完成 {Done} / {Total}";
}

public sealed record OverviewGroup(string Name, string Size, OverviewState State, string Status,
    string Detail, OverviewPhase[] Phases, OverviewTarget Target, string? HeatId=null, bool Team=false, bool CanOpen=true)
{
    public string Hint => CanOpen?Name:"当前场次结束后可切换计时组";
    public string Action => Target switch
    {
        OverviewTarget.Draw => "去编排", OverviewTarget.Standings => "看成绩",
        OverviewTarget.Bracket => "对阵图", OverviewTarget.Teams => State==OverviewState.Complete?"团体成绩":"团体编排",
        _ => "现场计时"
    };
}

public sealed record OverviewSection(string Title, string[] Headers, OverviewGroup[] Groups);

public static class CompetitionOverview
{
    private const OverviewState Waiting=OverviewState.Waiting, Live=OverviewState.Live,
        Review=OverviewState.Attention, Done=OverviewState.Complete;

    private static (OverviewState State,string Text) Active(Heat h,string? uploadedHeatId)
    {
        if(h.Interrupted) return (Review,"待复核");
        if(h.RecordingStopped && h.Phase is HeatPhase.Knockout or HeatPhase.MixedTeam)
            return (Review,h.Phase==HeatPhase.MixedTeam?"待确认":h.Id==uploadedHeatId?"待判读":"等待原片");
        return h.State switch
        {
            HeatState.Pending or HeatState.Closed => (Review,"待复核"),
            HeatState.Running => (Live,"比赛中"),
            HeatState.Armed => (Live,"待发令"),
            HeatState.Ready => (Live,"已就绪"),
            _ => (Live,"准备中")
        };
    }

    public static OverviewSection[] Build(CompetitionInformation info,IEnumerable<Athlete> roster,
        Division[] divisions,MixedEntry[] entries,IEnumerable<Heat> heats,IEnumerable<RaceRun> runs,string? uploadedHeatId=null)
    {
        var byId=heats.Where(h=>!h.Deleted && h.ReplacedByHeatId==null).ToDictionary(h=>h.Id);
        var running=byId.Values.LastOrDefault(h=>h.State!=HeatState.Closed);
        var byHeat=runs.Where(r=>!r.HeatDeleted && r.HeatId!=null).ToLookup(r=>r.HeatId!);
        bool Closed(Heat h) => h.State==HeatState.Closed && byHeat[h.Id].Any() && byHeat[h.Id].All(r=>r.IsTerminal);
        var sections=new List<OverviewSection>();
        var drawn=divisions.ToDictionary(d=>d.Name);
        var people=roster.GroupBy(a=>string.IsNullOrEmpty(a.Division)?"未分组":a.Division)
            .ToDictionary(g=>g.Key,g=>g.Count());
        bool two=info.SnowboardCross || divisions.Any(d=>d.TwoRuns);
        bool include32=info.Quota==32 || divisions.Any(d=>d.Matches.Any(m=>m.Size==32));
        bool consolation=info.SmallFinal || divisions.Any(d=>d.SmallFinal);
        var stages=new List<(string Label,int Size)> { (two?"资格赛 1":"资格赛",0) };
        if(two) stages.Add(("资格赛 2",-1));
        if(include32) stages.Add(("1/8 决赛",32));
        stages.Add(("1/4 决赛",16));
        stages.Add(("半决赛",8));
        if(divisions.Any(d=>d.Matches.Any(m=>Division.UsesQhr(m.Size)))) stages.Add(("QHR",5));
        if(consolation) stages.Add(("小决赛",3));
        stages.Add(("决赛",4));

        OverviewGroup Individual(string name)
        {
            var d=drawn.GetValueOrDefault(name);
            int count=d?.OriginalStarts.Length is >0 ? d.OriginalStarts.Length : people.GetValueOrDefault(name);
            var cells=stages.Select(s=>new OverviewPhase(s.Label,0,0,Waiting)).ToArray();
            OverviewGroup Row(OverviewState state,string status,string detail,OverviewTarget target,string? id=null)
                => new(name,$"{count} 人",state,status,detail,cells,target,id,
                    CanOpen:target!=OverviewTarget.Timing || running==null || running.Id==id);
            var slots=d?.Qualifiers.Select(id=>byId.GetValueOrDefault(id)).ToArray()??[];
            int legs=(d?.TwoRuns??info.SnowboardCross)?2:1;
            int current=-1;
            for(int i=0;i<legs;i++)
            {
                int completed=slots.Skip(i*count).Take(count).Count(h=>h!=null && Closed(h));
                cells[i]=new(stages[i].Label,completed,count,completed==count?Done:Waiting);
                if(completed<count && current<0) current=i;
            }
            if(d==null) return Row(Waiting,"待抽签","尚未编排",OverviewTarget.Draw);
            if(d.Seeds.Length==0)
            {
                if(current>=0)
                {
                    int index=Array.FindIndex(slots,h=>h==null || !Closed(h));
                    Heat? heat=index<0?null:slots[index];
                    if(index<0) index=slots.Length;
                    var (state,status)=heat!=null?Active(heat,uploadedHeatId):
                        index<slots.Length?(Review,"待复核"):index==0?(Waiting,"待开赛"):(Review,"待继续");
                    if(d.Paused && state!=Review) (state,status)=(Review,"轮转暂停");
                    cells[current]=cells[current] with { State=state };
                    string detail=$"{cells[current].Name} · 第{index%count+1}位";
                    return Row(state,status,detail,OverviewTarget.Timing,heat?.Id);
                }
                var table=QualificationPlace.Calculate(slots.OfType<Heat>(),d.Qualifiers.SelectMany(id=>byHeat[id]),d.Quota,d);
                string action=table.Length<3?"待裁定":table.Any(p=>p.Status==QualificationStatus.CutoffTie)?"晋级线并列":"待确认晋级";
                return Row(Review,action,$"有效 {table.Length} 人",OverviewTarget.Standings);
            }

            int format=d.Matches.FirstOrDefault()?.Size??0;
            var next=d.Next;
            var active=next?.HeatId is string id ? byId.GetValueOrDefault(id) : null;
            var (phase,text)=active!=null?Active(active,uploadedHeatId):next==null?(Done,"已完赛"):
                d.Matches.Any(m=>m.Order.Length>0)?(Review,"待下一组"):(Review,"待开始 PK");
            if(next!=null && active==null && next.HeatId!=null) (phase,text)=(Review,"待复核");
            string detailText="决赛结束";
            for(int i=legs;i<stages.Count;i++)
            {
                var (label,size)=stages[i];
                if(size<=0) continue;
                int total=size switch
                {
                    3 => d.SmallFinal && format>=8 ? 1 : 0,
                    4 => 1,
                    5 => Division.UsesQhr(format)?1:0,
                    _ => size<=format?size/4:0
                };
                if(total==0) continue;
                bool InRound(Match m) => size switch
                {
                    3 => m.IsSmallFinal, 5 => Division.UsesQhr(m.Size),
                    _ => !m.IsSmallFinal && m.Size==size
                };
                int confirmed=d.Matches.Count(m=>InRound(m) && m.Order.Length>0);
                bool here=next!=null && InRound(next);
                cells[i]=new(label,confirmed,total,here?phase:confirmed==total?Done:Waiting);
                if(here) detailText=total==1?next!.Label:$"{label} · 第{next!.Number}组";
            }
            return Row(phase,text,detailText,active!=null?OverviewTarget.Timing:OverviewTarget.Bracket,active?.Id);
        }

        var individual=people.Keys.Union(drawn.Keys).Select(Individual).ToList();
        // Preserve access to manual heats that do not belong to a saved draw.
        var assigned=divisions.SelectMany(d=>d.Qualifiers.Concat(d.Matches.Select(m=>m.HeatId))).ToHashSet();
        // Retired qualification starts are retained for audit after a re-run.
        var scheduled=divisions.SelectMany(d=>d.Starts).ToHashSet();
        var extra=byId.Values.Where(h=>h.Mixed==null && !assigned.Contains(h.Id) &&
            !(h.Phase==HeatPhase.Qualification && byHeat[h.Id].Any(r=>scheduled.Contains(r.Athlete.Id)))).ToArray();
        if(extra.Length>0)
        {
            var active=extra.LastOrDefault(h=>h.State!=HeatState.Closed);
            var pending=extra.FirstOrDefault(h=>!Closed(h));
            var focus=active??pending??extra.Last();
            var (state,text)=pending==null?(Done,"已结束"):Active(focus,uploadedHeatId);
            var row=new OverviewGroup("手动计时",$"{extra.Length} 组",state,text,focus.Name,
                [new("采集组次",extra.Count(Closed),extra.Length,state)],OverviewTarget.Timing,focus.Id,CanOpen:running==null || running.Id==focus.Id);
            if(drawn.Count==0 && people.Count==1 && people.ContainsKey("未分组")) individual.Clear();
            sections.Add(new("其他场次",["采集组次"],[row]));
        }
        if(individual.Count>0) sections.Insert(0,new("个人赛",stages.Select(s=>s.Label).ToArray(),individual.ToArray()));

        string[] titles=["男子预赛","女子预赛","男子决赛","女子决赛"];
        OverviewGroup Team(IGrouping<string,MixedEntry> group)
        {
            var teams=group.ToArray();
            bool finals=teams.Any(t=>t.FinalSeed>0);
            int groups=teams.Select(t=>t.Group).Distinct().Count();
            var races=byId.Values.Where(h=>h.Mixed?.Age==group.Key).ToArray();
            int Stage(MixedSlot s)=>(s.Final?2:0)+(s.Women?1:0);
            var cells=titles.Select((label,i)=>
            {
                int total=teams.Any(t=>t.Group<1)?0:i<2?groups:1;
                int n=races.Count(h=>Stage(h.Mixed!)==i && Closed(h));
                return new OverviewPhase(label,n,total,n==total && n>0?Done:Waiting);
            }).ToArray();
            OverviewGroup Row(OverviewState state,string status,string detail,Heat? heat=null) =>
                new(group.Key,$"{teams.Length} 队",state,status,detail,cells,
                    heat!=null?OverviewTarget.Timing:OverviewTarget.Teams,heat?.Id,true);
            if(teams.Any(t=>t.Group<1)) return Row(Waiting,"待抽签","尚未编排");
            var pending=races.LastOrDefault(h=>h.State!=HeatState.Closed)??races.FirstOrDefault(h=>!Closed(h));
            var slot=pending?.Mixed??MixedRace.Next(teams,races);
            if(slot!=null)
            {
                var (state,status)=pending!=null?Active(pending,uploadedHeatId):races.Length>0?(Review,"待下一组"):
                    teams.Length==1?(Review,"待确认参赛"):(Waiting,"待开赛");
                int i=Stage(slot);
                cells[i]=cells[i] with {State=state};
                return Row(state,status,titles[i]+(slot.Final?"":$" · 第{slot.Group}组"),pending);
            }
            var results=MixedRace.Results(teams,races,races.SelectMany(h=>byHeat[h.Id]));
            if(!finals)
            {
                int n=MixedRace.FinalCount(results);
                if(results.Any(r=>r.Qualifying.Pending)||n==0) return Row(Review,"待复核","预赛成绩");
                return Row(Review,results.Count(r=>r.Rank<=n)>n?"晋级线并列":"待确认晋级",$"拟晋级 {n} 队");
            }
            if(results.Any(r=>r.Final is not null && (r.Final.Pending || !r.Overall.HasValue || r.FinalTie)))
                return Row(Review,"待复核","决赛成绩");
            return Row(Done,"已完赛","决赛结束");
        }
        if(entries.Length>0) sections.Add(new("混合团体",titles,entries.GroupBy(t=>t.Age).Select(Team).ToArray()));
        return sections.ToArray();
    }
}
