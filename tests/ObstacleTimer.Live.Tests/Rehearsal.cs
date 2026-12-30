using System.IO;
using ObstacleTimer.Core;
using ObstacleTimer.Desktop;
using System.Net.Http;
using System.Text.Json;
using ObstacleTimer.Live;

internal static class Rehearsal {
 static readonly HttpClient client=new(new HttpClientHandler{UseProxy=false,AllowAutoRedirect=false});
 static Board Read(TimingHub hub,string? save=null){
    var local=hub.ResultsUrl().GetAwaiter().GetResult();
    var json=client.GetStringAsync(local+"snapshot").GetAwaiter().GetResult();
    if(json.Contains("PRIVATE")||json.Contains("deviceId"))throw new Exception("Private fields");
    if(save!=null)File.WriteAllText(Path.Combine(hub.DataDirectory,save+".json"),json);
    return JsonSerializer.Deserialize<Board>(json,Wire.Json)!;
 }
 static void check(bool ok,string msg){if(!ok) throw new Exception(msg);Console.WriteLine("PASS "+msg);}
 static void PlayTeam(TimingHub hub,Athlete[] roster){
            var e=hub.Engine;

            foreach(var g in roster.GroupBy(a=>(a.Team,Age:a.Division[..2])))
            foreach(var (m,w) in g.Where(a=>a.Division.EndsWith("男子")).Zip(g.Where(a=>a.Division.EndsWith("女子"))).Take(2))
            {
                if(e.Teams.Count(t=>t.Unit==m.Team)>=2) continue;
                hub.ChangeTeam(m.Id,w.Id);
            }
            check(e.Teams.GroupBy(t=>t.Unit).All(g=>g.Count()<=2),"unit limit");
            hub.ChangeTeam(null,null,4);
            e.OnlinePhone="test";
            foreach(string age in new[]{"甲组","乙组","丙组"})
            {
                var teams=e.Teams.Where(t=>t.Age==age).ToArray();
                check(teams.Length>0,"team roster "+age+" "+teams.Length);
                MixedResult[] Board()=>MixedRace.Results(teams,e.Heats,e.Runs);
                void FinishAll()
                {
                    while(e.ActiveHeat is {} h)
                    {
                        h.Start=TimyParser.Parse("0001 C0 12:00:00.0000 00","device","wire",1000,"test-fixture")!;
                        h.RecordingStopped=true;
                        foreach(var run in e.Members(h))
                        {
                            int n=Array.FindIndex(teams,t=>t.Man==run.Athlete.Id || t.Woman==run.Athlete.Id);
                            if(n<0) throw new Exception("wrong team age");

                            run.Start=h.Start;
                            run.State=RunState.Confirmed;
                            long us=h.Mixed!.Women?31_239_000L+n*1000L:30_129_000L;
                            run.Revisions.Add(new ResultRevision(1,Wire.Id(),"confirmed",us,null,null,null,"test",DateTimeOffset.UtcNow));
                        }
                        hub.CloseHeat(h.Id,h.Version);
                        var flight=Read(hub).Flights.Single(f=>f.Name==age+" · 混合团体");
                        if(flight.Done!=e.Heats.Count(x=>x.Mixed?.Age==age&&x.State==HeatState.Closed))throw new Exception("team progress");
                        if(!h.Mixed!.Women&&!h.Mixed.Final)Read(hub,"men");
                    }
                }
                if(teams.Length==1){
                    try{hub.BeginTeam(age,1,new TimingProfile(10000,RoundingMode.Cut,true));throw new Exception("missing confirmation");}
                    catch(DomainException ex) when(ex.Message.Contains("仅有一队")){}
                }
                hub.BeginTeam(age,1,new TimingProfile(10000,RoundingMode.Cut,true),teams.Length==1?teams[0]:null);
                FinishAll();
                var rows=Board();
                check(rows.All(r=>r.Qualifying.TotalUs==61_368_000L+Array.IndexOf(teams,r.Entry)*1000L) &&
                    rows.Select(r=>r.Entry.Man).SequenceEqual(teams.Select(t=>t.Man)) &&
                    rows.All(r=>!r.Tie),"millisecond separation "+age);
                var pre=Read(hub,"pre").Flights.Single(f=>f.Name==age+" · 混合团体");
                check(pre.Results[0].Rows.Select(r=>r[4]).SequenceEqual(rows.Select(r=>r.Qualifying.Total)),"published exact sums "+age);
                hub.ConfirmTeamFinal(age,teams.Take(4).Select(t=>t.Man).ToArray());
                teams=e.Teams.Where(t=>t.Age==age).ToArray();
                FinishAll();
                var final=Read(hub).Flights.Single(f=>f.Name==age+" · 混合团体");
                check(final.Stage=="比赛结束"&&final.Results[0].Rows.Count==teams.Length&&final.Starts.Last().Rows.Count==Math.Min(4,teams.Length),"published team final "+age);
                check(Board().Select(r=>r.Overall).SequenceEqual(Enumerable.Range(1,teams.Length).Cast<int?>()),"team standings "+age);
            }

 }
 public static void RunLists(string root){
    var dir=Directory.CreateDirectory(Path.Combine(root,Guid.NewGuid().ToString("N"))).FullName;
    Console.WriteLine("REPLAY "+dir);
    foreach(bool snowboard in new[]{true,false}) Run(dir,snowboard);
 }
 static void Run(string dir,bool snowboard){
    string tag=snowboard?"SBX":"SX";
    var warnings=new List<int>();
    var file=Directory.GetFiles(Environment.GetEnvironmentVariable("TEST_PUBLIC_LISTS")!,snowboard?"*单板滑雪障碍追逐*公示表(1).xlsx":"*自由式滑雪障碍追逐*公示表(1).xlsx").Single();
    var raw=RosterImport.Read(file,[],2026,warnings);
    var units=raw.Select(a=>a.Team).Distinct().ToList();
    var roster=raw.Select((a,i)=>new Athlete("p"+i,(101+i).ToString(),"PRIVATE"+i,"PRIVATE_UNIT"+units.IndexOf(a.Team),a.Division)).ToArray();
    check(roster.Length==(snowboard?39:53) && RosterImport.EmptyDivisions(raw).SequenceEqual(snowboard?Array.Empty<string>():["乙组女子"]),tag+" roster");
        var random=new Random(202701);
        var info=CompetitionInformation.Empty with {Name="【模拟测试】吉林省青少年"+(snowboard?"单板":"自由式")+"滑雪障碍追逐",SnowboardCross=snowboard,SkiCross=!snowboard,SnowboardMixedTeam=snowboard,Quota=16};
        var path=CompetitionInformation.Create(dir,info);
        File.WriteAllText(Path.Combine(dir,tag+".txt"),path);
        Console.WriteLine(path);
        var timer=new TimingHub(path,38031,true);
        int starts=0,heats=0,ranked=0;
        try
        {
            timer.ImportRoster(roster);
            var draw=roster.GroupBy(a=>a.Division).SelectMany(g=>
            {
                var ids=g.Select(a=>a.Id).ToArray();
                random.Shuffle(ids);
                return ids;
            }).ToArray();
            timer.SaveDraw(draw);
            var first=Read(timer,"draw");
            check(first.Flights.Count==(snowboard?6:5)&&first.Flights.All(f=>f.Done==0&&f.Matches.Count==0),"draw visible");
            var engine=timer.Engine;
            engine.TimyOnline=true;
            void Pulse(string line,long at)=>typeof(TimingHub).GetMethod("HandleLine",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.Invoke(timer,[line,"test-fixture","local-replay",at,"test-fixture"]);
            foreach(var d in engine.Divisions)
            {
                var ids=draw.Where(id=>roster.Single(a=>a.Id==id).Division==d.Name).ToArray();
                int n=ids.Length;
                check(d.OriginalStarts.SequenceEqual(ids) && d.Starts.Length==n*(snowboard?2:1),"draw "+d.Name+" "+n);
                engine.OnlinePhone=null;
                timer.StartFlight(d.Name,new TimingProfile(10000,RoundingMode.Cut,true));
                var scores=new Dictionary<string,int>();
                foreach(string id in d.Starts)
                {
                    var h=engine.ActiveHeat!;
                    if(engine.Members(h).Single().Athlete.Id!=id)throw new Exception("wrong start slot");
                    int position=Array.IndexOf(ids,id);
                    bool second=d.Qualifiers.IndexOf(h.Id)>=n;
                    int seconds=20+(second?n-1-position:position); int frac=second?1300:0;
                    scores[id]=Math.Min(scores.GetValueOrDefault(id,int.MaxValue),seconds*10000+frac);
                    string clock=$"{10+starts/60:00}:{starts%60:00}";
                    Pulse($"{starts+1:0000} C0 {clock}:00.0000 00",starts*60000000L+1);
                    Pulse($"{starts+1:0000} C1 {clock}:{seconds:00}.{frac:0000} 00",starts*60000000L+seconds*1000000L+frac*100L+1);
                    starts++;
                    var flight=Read(timer).Flights.Single(f=>f.Name==d.Name);
                    if(flight.Done!=d.Qualifiers.Count(id=>engine.GetHeat(id).State==HeatState.Closed)||flight.Matches.Count!=0)throw new Exception("incorrect public progress");
                }
                var table=QualificationPlace.Calculate(engine.Heats.Where(h=>d.Qualifiers.Contains(h.Id)),engine.Runs,d.Quota,d);
                check(engine.ActiveHeat==null && table.Length==n && table.All(p=>p.Run.ElapsedUs==scores[p.Run.Athlete.Id]*100L) &&
                    table.Select(p=>p.Run.ElapsedUs).SequenceEqual(table.Select(p=>p.Run.ElapsedUs).Order()),"timed ranking "+d.Name);
            }
            Read(timer,"qualifications");
            foreach(var d in engine.Divisions){
                var ids=d.OriginalStarts;
                int n=ids.Length;
                var table=QualificationPlace.Calculate(d.Qualifiers.Select(engine.GetHeat),engine.Runs,d.Quota,d);
                int size=n switch {3=>4,5 or 6 or 11=>n,7 or 8=>8,12 or 14 or 20=>16,_=>throw new Exception("unexpected roster size")};
                var seeds=table.Take(size).Select(p=>p.Run.Athlete.Id).ToArray();
                engine.OnlinePhone="test";
                timer.SeedDivision(d.Name,seeds,table.Select(p=>p.Fingerprint).ToArray());
                check(d.Matches[0].Size==size && d.Matches.SelectMany(m=>m.Ids).Order().SequenceEqual(seeds.Skip(Division.UsesQhr(size)?Division.Direct(size):0).Order()),"seed field "+d.Name);
                var published=Read(timer).Flights.Single(f=>f.Name==d.Name);
                check(published.Results[0].Rows.Count(r=>r.Last()=="已晋级")==seeds.Length && published.Matches.Count==d.Matches.Count,"published seeds "+d.Name);
                int played=0;
                while(d.Next is {} match)
                {
                    var heat=engine.ActiveHeat!;
                    heat.RecordingStopped=true;
                    var order=heat.RunIds.ToArray();
                    random.Shuffle(order);
                    typeof(TimingHub).GetMethod("Mutate",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.MakeGenericMethod(typeof(bool)).Invoke(timer,["simulatedPkOrder",(Func<bool>)(()=>{engine.ConfirmOrder(heat.Id,heat.Version,"simulation-"+heat.Id,order);return true;}),null]);
                    if(!match.Order.SequenceEqual(order.Select(r=>engine.Get(r).Athlete.Id)))throw new Exception("wrong finish order");
                    played++;
                    var live=Read(timer).Flights.Single(f=>f.Name==d.Name);
                    if(live.Matches.Count(p=>p.Title.EndsWith("已确认"))!=played)throw new Exception("bracket update");
                    if(played==1&&size>=8)Read(timer,"pk");
                }
                var final=d.Standings(table,engine.Runs);
                check(engine.ActiveHeat==null && played==Division.MainSize(size)/2-1+Division.QhrGroups(size) && final.Length==n &&
                    final.Select(p=>p.Rank).SequenceEqual(Enumerable.Range(1,n).Cast<int?>()) &&
                    final.Select(p=>p.AthleteId).Order().SequenceEqual(ids.Order()) &&
                    final.Take(4).Select(p=>p.AthleteId).SequenceEqual(d.Matches.Last().Order) &&
                    final.Skip(size).Select(p=>p.AthleteId).SequenceEqual(table.Skip(size).Select(p=>p.Run.Athlete.Id)),
                    $"roster {(snowboard?"SBX":"SX")} {d.Name}: athletes={n} seeds={seeds.Length} heats={played} ranks={final.Length}");
                var last=Read(timer).Flights.Single(f=>f.Name==d.Name);
                check(last.Stage=="比赛结束"&&last.Results[0].Rows.Select(r=>r[1]).SequenceEqual(final.Select(x=>roster.Single(a=>a.Id==x.AthleteId).Bib)),"published final "+d.Name);
                ranked+=final.Length;
                heats+=played;
            }
            // Without small finals: bracket counts in 甲男、甲女、乙男、乙女、丙男、丙女 order.
            int expectedHeats=engine.Divisions.Sum(x=>x.OriginalStarts.Length switch
                { <3=>0, <=4=>1, <=6=>2, <=8=>3, <=10=>4, 11=>5, _=>7 });
            check(starts==roster.Length*(snowboard?2:1) && ranked==roster.Length && heats==expectedHeats,
                $"roster totals starts={starts} heats={heats} ranks={ranked}");
                    if(snowboard) PlayTeam(timer,roster);
            Read(timer,"final");
        }
        finally{timer.DisposeAsync().AsTask().GetAwaiter().GetResult();}
        var hub=new TimingHub(path,38031,true);
        try{
            check(JsonSerializer.Serialize(Read(hub),Wire.Json)==File.ReadAllText(Path.Combine(path,"final.json")),"restored public board");
            var e=hub.Engine;
            check(e.Athletes.Count==roster.Length && e.ActiveHeat==null && e.Heats.All(h=>h.State==HeatState.Closed),"restart closed "+tag);
        }finally{hub.DisposeAsync().AsTask().GetAwaiter().GetResult();}
    }
}