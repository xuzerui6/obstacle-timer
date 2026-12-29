using Microsoft.Data.Sqlite;
using ObstacleTimer.Core;
using System.Text.Json;

namespace ObstacleTimer.Live;

// Public transport types deliberately have no references to raw timing, roster or video records.
public record Board(string Name, string Sport, List<Flight> Flights);
public record Flight(string Name, string Stage, int Done, int Total, bool Active,
    List<Panel> Starts, List<Panel> Results, List<Panel> Matches);
public record Panel(string Title, string[] Columns, List<string[]> Rows);

public static class Scoreboard
{
    public static Board Read(SqliteConnection db, bool showNames=false,bool showTeams=false)
    {
        // Copy one committed snapshot, release the read transaction before ranking and formatting.
        using var tx = db.BeginTransaction(deferred:true);
        string[] Rows(string sql)
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            using var reader = cmd.ExecuteReader();
            var rows = new List<string>();
            while (reader.Read()) rows.Add(reader.GetString(0));
            return rows.ToArray();
        }
        string? Info(string key) => Rows($"SELECT json FROM competition_information WHERE id='{key}'").SingleOrDefault();
        var competition = Info("current");
        var divisions = Info("divisions");
        var mixed = Info("mixed");
        var people = Rows("SELECT json FROM athletes ORDER BY rowid");
        var heats = Rows("SELECT json FROM heats ORDER BY rowid");
        var runs = Rows("SELECT json FROM runs ORDER BY rowid");
        tx.Commit();
        using var info = JsonDocument.Parse(competition ?? "{}");
        var root = info.RootElement;
        var name = root.TryGetProperty("name",out var title) ? title.GetString() : null;
        var sport = root.TryGetProperty("snowboardCross",out var sb) && sb.ValueKind==JsonValueKind.True
            ? "单板障碍追逐" : root.TryGetProperty("skiCross",out var sx) && sx.ValueKind==JsonValueKind.True ? "自由式滑雪障碍追逐" : "障碍追逐";
        T Decode<T>(string value) => JsonSerializer.Deserialize<T>(value,Wire.Json)!;
        return Project(string.IsNullOrWhiteSpace(name)?"未命名赛事":name, sport,
            people.Select(Decode<Athlete>), heats.Select(Decode<Heat>), runs.Select(Decode<RaceRun>),
            Decode<Division[]>(divisions ?? "[]"),Decode<MixedEntry[]>(mixed ?? "[]"),showNames,showTeams);
    }

    public static Board Project(string name,string sport,IEnumerable<Athlete> people,IEnumerable<Heat> source,
        IEnumerable<RaceRun> records,Division[] divisions,MixedEntry[] teams,bool showNames=false,bool showTeams=false)
    {
        var heats = source.Where(h=>!h.Deleted).ToDictionary(h=>h.Id);
        var runs = records.Where(r=>r.HeatId!=null && heats.ContainsKey(r.HeatId) && !r.HeatDeleted).ToArray();
        var byHeat = runs.ToLookup(r=>r.HeatId!);
        // Only the public label changes. Internal ranking and seeding still use athlete IDs.
        // Older viewers append 号 to this label and split mixed pairs on " / ".
        static string Clean(string? text) => (text??"").Trim().Replace('/', '／').Replace('\n',' ').Replace('\r',' ').Replace('\t',' ');
        string Label(Athlete a)
        {
            if (!showNames) return a.Bib;
            var name = Clean(a.Name);
            var team = showTeams ? Clean(a.Team) : "";
            var person = team.Length==0 ? name : $"{name}（{team}）";
            return person.Length==0 ? a.Bib : $"{person} {a.Bib}";
        }
        var bibs = people.ToDictionary(a=>a.Id,Label);
        string Bib(string id) => bibs.GetValueOrDefault(id,"—");
        var flights = new List<Flight>();
        static string State(Heat h) => h.Interrupted ? "已中断" : h.State switch {
            HeatState.Running => h.OrderOnly ? "比赛中" : "已出发",
            HeatState.Pending => "待判读", HeatState.Closed => "已结束", _ => "待出发" };
        static string Status(RaceRun? r) => r?.State switch {
            RunState.Dns=>"DNS", RunState.Dnf=>"DNF", RunState.Dsq=>"DSQ", RunState.Cancelled=>"取消",
            RunState.Confirmed when r.Start?.Source=="simulation"=>"模拟",
            RunState.Confirmed=>"已确认", _=>"待确认" };
        foreach (var d in divisions.Where(x=>x.Starts.Length>0))
        {
            var qualification = d.Qualifiers.Where(heats.ContainsKey).Select(id=>heats[id]).ToArray();
            var qRuns = qualification.SelectMany(h=>byHeat[h.Id]).ToArray();
            var table = QualificationPlace.Calculate(qualification,qRuns,Math.Max(1,d.Quota),d);
            bool complete=qualification.Length==d.Starts.Length && qualification.All(h=>h.State==HeatState.Closed) && qRuns.All(r=>r.IsTerminal);
            int quota = d.Places(complete?table.Length:d.Starts.Distinct().Count());
            if (quota>0 && quota!=d.Quota) table = QualificationPlace.Calculate(qualification,qRuns,quota,d);
            var starts = new List<Panel>();
            var results = new List<Panel>();
            var matches = new List<Panel>();
            int perRound = d.TwoRuns ? d.OriginalStarts.Length : d.Starts.Length;
            var done = 0;
            string stage = "待出发";
            bool active = false;
            for(int i=0;i<d.Starts.Length;i++)
            {
                if(i%perRound==0) starts.Add(new($"资格赛 · 第 {i/perRound+1} 轮",["顺序","号码","状态","成绩 / 秒"],[]));
                var id=d.Starts[i];
                var heatId=d.Qualifiers.ElementAtOrDefault(i);
                var h=heatId==null?null:heats.GetValueOrDefault(heatId);
                var r=h==null?null:byHeat[h.Id].FirstOrDefault(x=>x.Athlete.Id==id);
                var state=h==null?(heatId==null?"待出发":"已撤回"):r?.IsTerminal==true?Status(r):h.State==HeatState.Closed?"待确认":State(h);
                if(r?.IsTerminal==true) done++;
                else if(h!=null && h.State!=HeatState.Closed)
                {
                    active=true;
                    stage=$"第 {i/perRound+1} 轮 · {Bib(id)} 号 {state}";
                }
                starts[^1].Rows.Add([(i%perRound+1).ToString(),Bib(id),state,QualificationPlace.Display(r)]);
            }
            var ranking=new Panel(d.Seeds.Length==0?"资格赛 · 暂列排名":"资格赛 · 晋级已确认",
                d.TwoRuns?["排名","号码","一轮","二轮","最佳","状态"]:["排名","号码","用时","状态"],[]);
            foreach(var p in table)
            {
                var id=p.Run.Athlete.Id;
                string label=d.Seeds.Length>0 ? d.Seeds.Contains(id)?"已晋级":"未晋级":
                    quota==0?"待裁定":p.Status==QualificationStatus.CutoffTie?"待裁定":p.Status==QualificationStatus.Qualified?"暂列区内":"—";
                var best=QualificationPlace.Display(p.Run);
                ranking.Rows.Add(d.TwoRuns?[p.Rank.ToString(),Bib(id),QualificationPlace.Display(p.First),QualificationPlace.Display(p.Second),best,label]
                    :[p.Rank.ToString(),Bib(id),best,label]);
            }
            results.Add(ranking);
            if(d.Paused) stage="已暂停";
            else if(done==d.Starts.Length) stage="等待确认晋级";
            else if(!active && done>0) stage="资格赛 · 待出发";
            foreach(var m in d.Matches)
            {
                var h=m.HeatId==null?null:heats.GetValueOrDefault(m.HeatId);
                var confirmed=m.Order.Length>0 && h?.State==HeatState.Closed;
                var label=confirmed?"已确认":h==null?(m.HeatId==null?"待出发":"已撤回"):State(h);
                if(d.Next==m){ stage=m.Label+" · "+label;active=h!=null && h.State!=HeatState.Closed; }
                var panel=new Panel(m.Label+" · "+label,["名次","号码","状态"],[]);
                var start=new Panel(m.Label,["出发位","号码","状态"],[]);
                foreach(var id in m.Ids) start.Rows.Add([(start.Rows.Count+1).ToString(),Bib(id),label]);
                starts.Add(start);
                foreach(var id in confirmed?m.Order:m.Ids)
                {
                    var r=h==null?null:byHeat[h.Id].FirstOrDefault(x=>x.Athlete.Id==id);
                    var place=confirmed&&r?.State==RunState.Confirmed?r.Placement:null;
                    panel.Rows.Add([place?.ToString()??"—",Bib(id),
                        !confirmed?label:place is <=2 && m.Size!=4?"晋级":Status(r)]);
                }
                matches.Add(panel);
            }
            if(d.Matches.Count>0 && d.Matches.All(m=>m.HeatId!=null && heats.GetValueOrDefault(m.HeatId)?.State==HeatState.Closed && m.Order.Length>0))
            {
                var final=d.Standings(table,runs);
                if(final.Length>0){
                    stage="比赛结束";
                    results.Insert(0,new("最终排名",["排名","号码","依据"],final.Select(p=>new[]{p.Label,Bib(p.AthleteId),p.Basis}).ToList()));
                }
            }
            flights.Add(new(d.Name,stage,done,d.Starts.Length,active,starts,results,matches));
        }
        foreach(var age in teams.Where(t=>t.Group>0).GroupBy(t=>t.Age))
        {
            var entries=age.ToArray();
            var rounds=heats.Values.Where(h=>h.ReplacedByHeatId==null && h.Mixed?.Age==age.Key).ToArray();
            var current=rounds.FirstOrDefault(h=>h.State!=HeatState.Closed);
            var next=MixedRace.Next(entries,rounds);
            var rows=MixedRace.Results(entries,rounds,runs);
            var seeded=entries.Any(t=>t.FinalSeed>0);
            var starts = new List<Panel>();
            var results = new List<Panel>();
            foreach(var g in entries.GroupBy(t=>t.Group).OrderBy(g=>g.Key))
                starts.Add(new($"预赛 · 第 {g.Key} 组",["队序","男子号码","女子号码"],
                    g.Select((t,i)=>new[]{(i+1).ToString(),Bib(t.Man),Bib(t.Woman)}).ToList()));
            if(seeded) starts.Add(new("决赛",["种子","男子号码","女子号码"],entries.Where(t=>t.FinalSeed>0)
                .OrderBy(t=>t.FinalSeed).Select(t=>new[]{t.FinalSeed.ToString(),Bib(t.Man),Bib(t.Woman)}).ToList()));
            foreach(bool fin in seeded?new[]{true,false}:new[]{false})
            {
                var panel=new Panel(fin?"决赛 · 用时相加":"预赛 · 用时相加",["排名","男 / 女号","男子","女子","总用时","状态"],[]);
                foreach(var row in rows.OrderBy(x=>(fin?x.Overall:x.Rank)??int.MaxValue)){
                    var t=fin?row.Final:row.Qualifying;
                    if(t==null)continue;
                    var rank=fin?row.Overall:row.Rank;
                    var label=t.Pending?"待确认":(fin?row.FinalTie:row.Tie)?"待裁定":!fin&&row.Entry.FinalSeed>0?"已入围":rank.HasValue?"已确认":"—";
                    panel.Rows.Add([rank?.ToString()??"—",Bib(row.Entry.Man)+" / "+Bib(row.Entry.Woman),ScoreDisplay.Team(t.Man),ScoreDisplay.Team(t.Woman),ScoreDisplay.Team(t.Total),label]);
                }
                results.Add(panel);
            }
            if(rows.Any(r=>r.Overall.HasValue))
                results.Insert(0,new("团体总排名",["排名","男 / 女号","成绩依据","总用时"],rows.Select(r=>new[]{
                    r.FinalTie?"待裁定":r.Overall?.ToString()??"—",Bib(r.Entry.Man)+" / "+Bib(r.Entry.Woman),
                    r.Final==null?"预赛":"决赛",ScoreDisplay.Team((r.Final??r.Qualifying).Total)}).ToList()));
            var stage=current?.ReplacesHeatId!=null ? current.Mixed!.Label+" · 重跑" : current?.Mixed?.Label ?? next?.Label ?? (!seeded?"等待确认入围":rows.Any(r=>r.Final?.Pending==true)?"等待确认":"比赛结束");
            flights.Add(new(age.Key+" · 混合团体",stage,rounds.Count(h=>h.State==HeatState.Closed),
                entries.Select(t=>t.Group).Distinct().Count()*2+(seeded?2:0),current!=null,starts,results,[]));
        }
        // Standalone groups do not have a draw. Never resurrect a superseded
        // qualification heat left behind by RepeatStart in an organised division.
        foreach(var h in heats.Values.Where(h=>h.Mixed==null &&
            (h.Phase==HeatPhase.Legacy || (divisions.Length==0 && h.Phase!=HeatPhase.MixedTeam))))
        {
            var members=byHeat[h.Id].ToArray();
            if(members.Length==0)continue;
            var start=new Panel("出发名单",["顺序","号码","状态"],[]);
            var result=new Panel("本组成绩",h.OrderOnly?["名次","号码","状态"]:["名次","号码","成绩 / 秒"],[]);
            foreach(var r in members)
                start.Rows.Add([(start.Rows.Count+1).ToString(),Label(r.Athlete),r.IsTerminal?Status(r):State(h)]);
            var ready=members.Where(r=>r.IsTerminal && (r.State!=RunState.Confirmed ||
                (h.OrderOnly ? r.Placement.HasValue : RaceEngine.RankOf(r,members).HasValue))).ToArray();
            if(!h.OrderOnly || (h.State==HeatState.Closed && ready.Length==members.Length))
            foreach(var r in ready.OrderBy(r=>RaceEngine.RankOf(r,ready)??int.MaxValue))
            {
                var rank=RaceEngine.RankOf(r,ready);
                var text=!h.OrderOnly && rank!=null?r.Profile!.Display(r.ElapsedUs!.Value):Status(r);
                result.Rows.Add([rank?.ToString()??"—",Label(r.Athlete),text]);
            }
            flights.Add(new(h.Name,State(h),result.Rows.Count,members.Length,h.State!=HeatState.Closed,
                [start],[result],h.OrderOnly?[result]:[]));
        }
        return new(name,sport,flights);
    }
}