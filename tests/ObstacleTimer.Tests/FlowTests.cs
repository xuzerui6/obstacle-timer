using ObstacleTimer.Core;
using ObstacleTimer.Desktop;
using System.IO.Compression;

internal static class FlowTests
{
    // Possible pairings for simulation only. Preserve unit membership, never names or birth dates.
    private static void RunTeamList(string dir,Athlete[] imported,Action<bool,string> check)
    {
        var units=imported.Select(a=>a.Team).Distinct().ToList();
        var roster=imported.Select((a,i)=>new Athlete("p"+i,a.Bib,"Runner "+i,
            "unit"+units.IndexOf(a.Team),a.Division)).ToArray();
        var path=Path.Combine(dir,"team-list");
        var hub=new TimingHub(path,38184,true);
        try
        {
            hub.SaveCompetitionInformation(CompetitionInformation.Empty with
                {Name="Team simulation",SnowboardCross=true,SnowboardMixedTeam=true});
            hub.ImportRoster(roster);
            var e=hub.Engine;
            int approvals=0;
            foreach(var g in roster.GroupBy(a=>(a.Team,Age:a.Division[..2])))
            foreach(var (m,w) in g.Where(a=>a.Division.EndsWith("男子")).Zip(g.Where(a=>a.Division.EndsWith("女子"))).Take(2))
            {
                bool extra=e.Teams.Count(t=>t.Unit==m.Team)>=2;
                if(extra) approvals++;
                hub.ChangeTeam(m.Id,w.Id,approvedExtra:extra);
            }
            check(approvals==4 && e.Teams.Count==12,"12 potential pairs including 4 approved exceptions");
            hub.ChangeTeam(null,null,4);
            e.OnlinePhone="test";
            foreach(string age in new[]{"甲组","乙组","丙组"})
            {
                var teams=e.Teams.Where(t=>t.Age==age).ToArray();
                check(teams.Length==(age=="丙组"?6:3),"team roster "+age+" "+teams.Length);
                MixedResult[] Board()=>MixedRace.Results(teams,e.Heats,e.Runs);
                void FinishAll()
                {
                    while(e.ActiveHeat is {} h)
                    {
                        h.Start=TimyParser.Parse("0001 C0 12:00:00.0000 00","device","wire",1000)!;
                        h.RecordingStopped=true;
                        foreach(var run in e.Members(h))
                        {
                            int n=Array.FindIndex(teams,t=>t.Man==run.Athlete.Id || t.Woman==run.Athlete.Id);
                            if(n<0) throw new Exception("wrong team age");
                            if(h.Mixed!.Final && teams.Length==6 && n==3){run.State=RunState.Dns;continue;}
                            run.Start=h.Start;
                            run.State=RunState.Confirmed;
                            long us=h.Mixed.Women?31_239_000L+n*1000L:30_129_000L;
                            run.Revisions.Add(new ResultRevision(1,Wire.Id(),"confirmed",us,null,null,null,"test",DateTimeOffset.UtcNow));
                        }
                        hub.CloseHeat(h.Id,h.Version);
                    }
                }
                hub.BeginTeam(age,1,new TimingProfile(10000,RoundingMode.Cut,true));
                FinishAll();
                var rows=Board();
                check(rows[0].Qualifying.Total=="61.368000" && rows[1].Qualifying.Total=="61.369000" &&
                    rows.Select(r=>r.Entry.Man).SequenceEqual(teams.Select(t=>t.Man)) &&
                    rows.All(r=>!r.Tie),"millisecond separation "+age);
                hub.ConfirmTeamFinal(age,teams.Take(4).Select(t=>t.Man).ToArray());
                teams=e.Teams.Where(t=>t.Age==age).ToArray();
                FinishAll();
                check(Board().Select(r=>r.Overall).SequenceEqual(Enumerable.Range(1,teams.Length).Cast<int?>()),"team standings "+age);
            }
        }
        finally{hub.DisposeAsync().AsTask().GetAwaiter().GetResult();}
        var restored=new TimingHub(path,38184,true);
        try
        {
            var e=restored.Engine;
            var rows=MixedRace.Results(e.Teams.Where(t=>t.Age=="丙组").ToArray(),e.Heats,e.Runs);
            check(rows[3].Final is {Total:"DNS",TotalUs:null} && rows[3].Overall==4 && rows[4].Overall==5 &&
                rows[4].Final==null && e.Teams.Count==12,"six-team DNS and approved pairs survive restart");
        }
        finally{restored.DisposeAsync().AsTask().GetAwaiter().GetResult();}
    }

    // Optional local fixture: never persist names or birth dates from the entry lists.
    private static void RunEntryList(string dir,Athlete[] imported,bool snowboard,Action<bool,string> check)
    {
        var roster=imported.Select((a,i)=>new Athlete("r"+i,a.Bib,"Runner "+i,"Test",a.Division)).ToArray();
        var random=new Random(202701);
        var path=Path.Combine(dir,snowboard?"SBX":"SX");
        var timer=new TimingHub(path,38031,true);
        int starts=0,heats=0,ranked=0;
        try
        {
            timer.SaveCompetitionInformation(CompetitionInformation.Empty with
                {Name="Roster simulation",SnowboardCross=snowboard,SkiCross=!snowboard,Quota=16});
            timer.ImportRoster(roster);
            var draw=roster.GroupBy(a=>a.Division).SelectMany(g=>
            {
                var ids=g.Select(a=>a.Id).ToArray();
                random.Shuffle(ids);
                return ids;
            }).ToArray();
            timer.SaveDraw(draw);
            var engine=timer.Engine;
            engine.TimyOnline=true;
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
                    int seconds=20+(second?n-1-position:position);
                    scores[id]=Math.Min(scores.GetValueOrDefault(id,int.MaxValue),seconds);
                    string clock=$"{10+starts/60:00}:{starts%60:00}";
                    engine.OnImpulse(TimyParser.Parse($"{starts+1:0000} C0 {clock}:00.0000 00","device","wire",starts*60000000L+1)!);
                    engine.OnImpulse(TimyParser.Parse($"{starts+1:0000} C1 {clock}:{seconds:00}.0000 00","device","wire",starts*60000000L+seconds*1000000L+1)!);
                    engine.AutoFinish();
                    if(starts==0)
                    {
                        var next=engine.ActiveHeat;
                        engine.OnImpulse(TimyParser.Parse($"0001 C1 {clock}:{seconds:00}.0000 00","device","wire",seconds*1000000L+1)!);
                        engine.AutoFinish();
                        check(next!=null && engine.ActiveHeat==next && next.Start==null,"duplicate STOP cannot advance next starter");
                    }
                    starts++;
                }
                var table=QualificationPlace.Calculate(engine.Heats.Where(h=>d.Qualifiers.Contains(h.Id)),engine.Runs,d.Quota,d);
                check(engine.ActiveHeat==null && table.Length==n && table.All(p=>p.Run.ElapsedUs==scores[p.Run.Athlete.Id]*1000000L) &&
                    table.Select(p=>p.Run.ElapsedUs).SequenceEqual(table.Select(p=>p.Run.ElapsedUs).Order()),"timed ranking "+d.Name);
                int size=n switch {3=>4,5 or 6 or 11=>n,7 or 8=>8,12 or 14 or 20=>16,_=>throw new Exception("unexpected roster size")};
                var seeds=table.Take(size).Select(p=>p.Run.Athlete.Id).ToArray();
                engine.OnlinePhone="test";
                timer.SeedDivision(d.Name,seeds,table.Select(p=>p.Fingerprint).ToArray());
                check(d.Matches[0].Size==size && d.Matches.SelectMany(m=>m.Ids).Order().SequenceEqual(seeds.Skip(Division.UsesQhr(size)?Division.Direct(size):0).Order()),"seed field "+d.Name);
                int played=0;
                while(d.Next is {} match)
                {
                    var heat=engine.ActiveHeat!;
                    heat.RecordingStopped=true;
                    var order=heat.RunIds.ToArray();
                    random.Shuffle(order);
                    engine.ConfirmOrder(heat.Id,heat.Version,"test-recording",order);
                    if(!match.Order.SequenceEqual(order.Select(r=>engine.Get(r).Athlete.Id)))throw new Exception("wrong finish order");
                    played++;
                }
                var final=d.Standings(table,engine.Runs);
                check(engine.ActiveHeat==null && played==Division.MainSize(size)/2-1+Division.QhrGroups(size) && final.Length==n &&
                    final.Select(p=>p.Rank).SequenceEqual(Enumerable.Range(1,n).Cast<int?>()) &&
                    final.Select(p=>p.AthleteId).Order().SequenceEqual(ids.Order()) &&
                    final.Take(4).Select(p=>p.AthleteId).SequenceEqual(d.Matches.Last().Order) &&
                    final.Skip(size).Select(p=>p.AthleteId).SequenceEqual(table.Skip(size).Select(p=>p.Run.Athlete.Id)),
                    $"roster {(snowboard?"SBX":"SX")} {d.Name}: athletes={n} seeds={seeds.Length} heats={played} ranks={final.Length}");
                ranked+=final.Length;
                heats+=played;
            }
            // Without small finals: bracket counts in 甲男、甲女、乙男、乙女、丙男、丙女 order.
            int expectedHeats=engine.Divisions.Sum(x=>x.OriginalStarts.Length switch
                { <3=>0, <=4=>1, <=6=>2, <=8=>3, <=10=>4, 11=>5, _=>7 });
            check(starts==roster.Length*(snowboard?2:1) && ranked==roster.Length && heats==expectedHeats,
                $"roster totals starts={starts} heats={heats} ranks={ranked}");
        }
        finally{timer.DisposeAsync().AsTask().GetAwaiter().GetResult();}
    }

    public static void Run(Action<bool,string> check,Action<Action,string> reject)
    {
        var dir=Directory.CreateTempSubdirectory("competition-flow-").FullName;
        foreach(bool sbxRotation in new[]{false,true})
        {
            var rotate=new TimingHub(Path.Combine(dir,"rotate"+sbxRotation),38038,true);
            try
            {
                rotate.SaveCompetitionInformation(CompetitionInformation.Empty with {Name="五人轮转",SnowboardCross=sbxRotation,SkiCross=!sbxRotation});
                var e=rotate.Engine;
                e.TimyOnline=true;
                var roster=Enumerable.Range(1,5).Select(i=>rotate.AddAthlete(i.ToString(),"人"+i,"")).ToArray();
                var profile=new TimingProfile(10000,RoundingMode.Cut,true);
                for(int i=0;i<4;i++)
                {
                    var h=e.PrepareHeat([roster[i].Id],"",profile,phase:HeatPhase.Qualification);
                    reject(()=>rotate.RotationPlan(),"no adoption while timing");
                    e.EnterTime(h.Id,h.Version,h.RunIds.Single(),0,12000000,"已完成");
                    e.CloseHeat(h.Id,h.Version);
                }
                var plan=rotate.RotationPlan();
                rotate.EnableRotation(plan);
                var flight=e.Divisions.Single();
                check(flight.Qualifiers.Count==4 && flight.Starts.Length==(sbxRotation?10:5),"preserve 4 starts, complete schedule");
                rotate.StartFlight(flight.Name,profile);
                for(int i=4;i<flight.Starts.Length;i++)
                {
                    check(e.ActiveHeat!=null && e.Members(e.ActiveHeat).Single().Athlete.Id==roster[i%5].Id,"rotation from manual prefix "+i);
                    e.OnImpulse(TimyParser.Parse($"0001 C0 12:{i:00}:00.0000 00","device","wire",i*1000000+1)!);
                    e.OnImpulse(TimyParser.Parse($"0001 C1 12:{i:00}:10.0000 00","device","wire",i*1000000+100)!);
                    e.AutoFinish();
                }
                check(e.ActiveHeat==null && QualificationPlace.Calculate(e.Heats,e.Runs,16,flight).Length==5,"auto complete and rank five");
            }
            finally{rotate.DisposeAsync().AsTask().GetAwaiter().GetResult();}
        }
        var ops=new TimingHub(Path.Combine(dir,"operations"),38039,true);
        try
        {
            var people=Enumerable.Range(1,4).Select(i=>new Athlete("p"+i,i.ToString(),"选手"+i,"队",i<3?"甲组男子":"甲组女子")).ToArray();
            ops.SaveCompetitionInformation(CompetitionInformation.Empty with {Name="操作测试",SkiCross=true,CourseName="雪道",LengthMetres=600});
            ops.ImportRoster(people);
            ops.UpdatePerson(people[0],people[0] with {Name="新姓名"});
            reject(()=>ops.UpdatePerson(people[1],people[1] with {Bib="1"}),"edit rejects duplicate bib");
            reject(()=>ops.SaveDraw(["p1"],true),"scoped draw requires full division");
            ops.SaveDraw(["p2","p1"],true);
            ops.SaveDraw(["p4","p3"],true);
            var engine=ops.Engine;
            check(engine.Divisions.Count==2 && engine.Divisions[0].Starts[0]=="p2" && ops.ReadCompetitionInformation().CourseName=="雪道","independent draws and course metadata");
            engine.TimyOnline=true;
            var profile=new TimingProfile(10000,RoundingMode.Cut,true);
            var div=engine.Divisions[0];
            var heat=engine.BeginDivision(div,profile);
            var run=engine.Members(heat).Single();
            engine.EnterTime(heat.Id,heat.Version,run.Id,0,12345678,"计时故障");
            reject(()=>engine.EnterTime(heat.Id,heat.Version,run.Id,1,12000000," "),"reason required");
            engine.EnterTime(heat.Id,heat.Version,run.Id,1,12300000,"更正");
            check(run.Revision==2 && run.Revisions[0].ElapsedUs==12345678 && QualificationPlace.Display(run)=="12.30" && div.Qualifiers.Count==2,"manual revision and advance");
            engine.OnlinePhone="phone";
            var next=engine.ActiveHeat!;
            engine.EnterTime(next.Id,next.Version,next.RunIds.Single(),0,13000000,"补录");
            engine.Teams.Add(new MixedEntry("队","甲组","p1","p3",1));
            foreach(var time in new long[]{11111111,22222222})
            {
                var leg=engine.StartMixed("甲组",profile);
                engine.DeclareRecordingLost(leg.Id,leg.Version,"故障");
                engine.EnterTime(leg.Id,leg.Version,leg.RunIds.Single(),0,time,"人工计时");
                engine.CloseHeat(leg.Id,leg.Version);
            }
            check(MixedRace.Results(engine.Teams.ToArray(),engine.Heats,engine.Runs).Single().Qualifying.TotalUs==33333333,"manual mixed full precision");
        }
        finally {ops.DisposeAsync().AsTask().GetAwaiter().GetResult();}
        var sheet=Path.Combine(dir,"名单.xlsx");
        using (var zip=ZipFile.Open(sheet,ZipArchiveMode.Create))
        {
            void Part(string name,string content)
            {
                using var w=new StreamWriter(zip.CreateEntry(name).Open());
                w.Write(content);
            }
            const string ns="http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            Part("xl/workbook.xml",$"<workbook xmlns='{ns}'><sheets><sheet id='r1'/></sheets></workbook>");
            Part("xl/_rels/workbook.xml.rels","<Relationships><Relationship Id='r1' Target='worksheets/sheet1.xml'/></Relationships>");
            string Row(params string[] fields)=>"<row>"+string.Concat(fields.Select((x,i)=>$"<c r='{(char)('A'+i)}1' t='inlineStr'><is><t>{x}</t></is></c>"))+"</row>";
            Part("xl/worksheets/sheet1.xml",$"<worksheet xmlns='{ns}'><sheetData>"+Row("姓名","性别","出生日期","号码")+
                string.Concat(new[]{"男","女"}.SelectMany(s=>new[]{2009,2011,2013}.Select(y=>Row(s+y,s,y+"-01-01",""))))+"</sheetData></worksheet>");
        }
        var athletes=RosterImport.Read(sheet,[],2026);
        check(athletes.Select(a=>a.Division).Distinct().Count()==6 && athletes.Select(a=>a.Bib).SequenceEqual(["1","2","3","1","2","3"]),"Excel six classes number men and women independently");
        if(Environment.GetEnvironmentVariable("TEST_PUBLIC_LISTS") is string folder)
        foreach(bool publicSbx in new[]{true,false})
        {
            var warnings=new List<int>();
            var file=Directory.GetFiles(folder,publicSbx?"*单板滑雪障碍追逐*公示表(1).xlsx":"*自由式滑雪障碍追逐*公示表(1).xlsx").Single();
            var reviews=new List<RosterImport.DivisionReview>();
            var imported=RosterImport.Read(file,[],2026,warnings,reviews);
            check(reviews.Select(r=>r.Row).SequenceEqual(warnings) &&
                reviews.All(r=>imported.Any(a=>a.Name==r.Name && a.Division==r.Listed)),
                "review lists actual names and keeps the published division");
            check(RosterImport.EmptyDivisions(imported).SequenceEqual(publicSbx?Array.Empty<string>():["乙组女子"]),
                "empty divisions stay out of the draw");
            RunEntryList(dir,imported,publicSbx,check);
            if(publicSbx) RunTeamList(dir,imported,check);
            var counts=new[]{"甲组男子","甲组女子","乙组男子","乙组女子","丙组男子","丙组女子"}
                .Select(key=>imported.Count(a=>a.Division==key)).ToArray();
            check(counts.SequenceEqual(publicSbx?new[]{8,6,3,3,7,12}:new[]{11,5,3,0,20,14}) &&
                warnings.Count==(publicSbx?9:7) && imported.All(a=>a.BirthYear!=null) &&
                imported.Select(a=>(a.Division[^2..],a.Bib)).Distinct().Count()==imported.Length,
                $"public roster {imported.Length} athletes, {warnings.Count} age warnings, divisions "+string.Join(",",counts));
        }
        var csv=Path.Combine(dir,"bad.csv");
        File.WriteAllText(csv,"号码,姓名,组别,性别\n1,甲,甲,男\n1,乙,乙,女");
        var pair=RosterImport.Read(csv,[],2026);
        check(pair.Length==2 && pair.All(a=>a.Bib=="1"),"CSV accepts matching male and female bibs");
        File.AppendAllText(csv,"\n1,丙,乙,男");
        reject(()=>RosterImport.Read(csv,[],2026),"reject duplicate bib within same sex across ages");
        var numbering=new TimingHub(Path.Combine(dir,"numbering"),38179,true);
        try
        {
            numbering.ImportRoster(pair);
            var man=numbering.AddAthlete("2","男子","队","甲组男子");
            var woman=numbering.AddAthlete("2","女子","队","乙组女子");
            reject(()=>numbering.UpdatePerson(woman,woman with{Division="甲组男子"}),"division edit cannot duplicate male bib");
            numbering.UpdatePerson(woman,woman with{Bib="3"});
            numbering.UpdatePerson(man,man with{Bib="3"});
            numbering.SaveDraw(numbering.Engine.Athletes.Select(a=>a.Id).ToArray());
            var board=numbering.CheckinRoster();
            check(board.Rows.Length==4 && board.Rows.Select(r=>r.Id).Distinct().Count()==4,"same bib check-in retains distinct athletes");
        }
        finally{numbering.DisposeAsync().AsTask().GetAwaiter().GetResult();}
        var hub=new TimingHub(Path.Combine(dir,"team"),38027,true);
        try
        {
            hub.SaveCompetitionInformation(CompetitionInformation.Empty with {Name="测试赛事",SnowboardCross=true,SnowboardMixedTeam=true});
            hub.ImportRoster(athletes.Select(a=>a with {Team="吉林"}).ToArray());
            hub.ChangeTeam(athletes[0].Id,athletes[3].Id);
            reject(()=>hub.ChangeTeam(athletes[0].Id,athletes[3].Id),"duplicate mixed entry rejected");
            reject(()=>hub.ChangeTeam(athletes[1].Id,athletes[5].Id),"age mismatch rejected");
            hub.ChangeTeam(athletes[1].Id,athletes[4].Id);
            reject(()=>hub.ChangeTeam(athletes[2].Id,athletes[5].Id),"mixed unit limited to two teams");
            reject(()=>hub.ChangeTeam(athletes[1].Id,athletes[5].Id,approvedExtra:true),"extra approval cannot bypass eligibility");
            hub.ChangeTeam(athletes[2].Id,athletes[5].Id,approvedExtra:true);
            check(hub.Engine.Teams.Count==3,"approved third team across age groups");
            hub.ChangeTeam(null,null,4);
            check(hub.Engine.Teams.All(t=>t.Group==1),"mixed draws are per class");
            hub.Engine.OnlinePhone="phone";
            var timing=new TimingProfile(10000,RoundingMode.Cut,true);
            reject(()=>hub.BeginTeam("甲组",1,timing),"single team requires organizer approval");
            reject(()=>hub.BeginTeam("甲组",1,timing,hub.Engine.Teams.Single(t=>t.Age=="乙组")),"another age cannot authorize a single team");
            check(hub.Engine.ActiveHeat==null,"no heat while approval is pending");
            string id=hub.BeginTeam("甲组",1,timing,hub.Engine.Teams.Single(t=>t.Age=="甲组"));
            check(hub.Engine.GetHeat(id).RunIds.Count==1 && hub.Engine.Members(hub.Engine.GetHeat(id)).Single().Athlete.Id==athletes[0].Id,"mixed starts with men only");
        }
        finally { hub.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        var teamDir=Path.Combine(dir,"mixed-eight");
        var mixed=new TimingHub(teamDir,38028,true);
        try
        {
            mixed.SaveCompetitionInformation(CompetitionInformation.Empty with {Name="接力测试",SnowboardCross=true,SnowboardMixedTeam=true});
            var roster=Enumerable.Range(0,8).SelectMany(i=>new[]{
                new Athlete("m"+i,(10+i).ToString(),"男"+i,"队"+i,"甲组男子"),
                new Athlete("w"+i,(20+i).ToString(),"女"+i,"队"+i,"甲组女子")}).ToArray();
            mixed.ImportRoster(roster);
            for(int i=0;i<8;i++)mixed.ChangeTeam("m"+i,"w"+i);
            mixed.ChangeTeam(null,null,4);
            mixed.Engine.OnlinePhone="test";
            mixed.BeginTeam("甲组",1,new TimingProfile(10000,RoundingMode.Cut,true));
            MixedResult[] Board()=>MixedRace.Results(mixed.Engine.Teams.ToArray(),mixed.Engine.Heats,mixed.Engine.Runs);
            void Finish(bool final,bool women,int group)
            {
                var h=mixed.Engine.ActiveHeat!;
                check(h.Mixed==new MixedSlot("甲组",group,women,final) && h.RunIds.Count==4,"correct mixed stage "+h.Name);
                h.Start=TimyParser.Parse("0001 C0 12:00:00.0000 00","device","wire",1000)!;
                h.RecordingStopped=true;
                foreach(var r in mixed.Engine.Members(h))
                {
                    int n=int.Parse(r.Athlete.Id[1..]);
                    check(r.Athlete.Id==(women?"w":"m")+n && (final || mixed.Engine.Teams.Single(t=>t.Man=="m"+n).Group==group),"same draw for both legs");
                    r.Start=h.Start;
                    if(final && n==0 && women){r.State=RunState.Dns;continue;}
                    if(n==7 && women){r.State=RunState.Dnf;continue;}
                    r.State=RunState.Confirmed;
                    long us=30_009_000L+(women?0:final?8-n:n==4?3:n)*1_000_000L;
                    r.Revisions.Add(new ResultRevision(1,Wire.Id(),"confirmed",us,null,null,null,"test",DateTimeOffset.UtcNow));
                }
                mixed.CloseHeat(h.Id,h.Version);
            }
            Finish(false,false,1);
            Finish(false,false,2);
            Finish(false,true,1);
            check(Board().All(r=>r.Rank==null),"wait for all heats before ranking");
            Finish(false,true,2);
            check(mixed.Engine.ActiveHeat==null && Board()[0].Qualifying.Total=="60.018000" && Board().Count(r=>r.Rank==4 && r.Tie)==2 &&
                Board().Single(r=>r.Entry.Man=="m7").Qualifying.TotalUs==null,"raw times summed, tie and DNF retained");
            reject(()=>mixed.ConfirmTeamFinal("甲组",["m0","m1","m2","m5"]),"cannot bypass faster team");
            mixed.ConfirmTeamFinal("甲组",["m0","m1","m2","m4"]);
            var qualifier=mixed.Engine.Heats.First();
            reject(()=>mixed.ReopenHeat(qualifier.Id,qualifier.Version,"test"),"locked preliminary after advancement");
            reject(()=>mixed.RepeatMixed(qualifier.Id,qualifier.Version),"locked preliminary cannot be rerun");
            var oldHeat=mixed.Engine.ActiveHeat!;
            reject(()=>mixed.RepeatMixed(oldHeat.Id,oldHeat.Version),"reject empty pre-start retry");
            oldHeat=mixed.Engine.ActiveHeat!;
            oldHeat.RecordingStopped=true;
            oldHeat.RecordingSaveConfirmed=true;
            var retryId=mixed.RepeatMixed(oldHeat.Id,oldHeat.Version);
            check(mixed.Engine.ActiveHeat?.Id==retryId && mixed.Engine.GetHeat(oldHeat.Id).ReplacedByHeatId==retryId &&
                !mixed.Engine.ActiveHeat.RecordingStopped,"saved pre-start clip retained with fresh active heat");
            oldHeat=mixed.Engine.ActiveHeat!;
            oldHeat.Start=TimyParser.Parse("0001 C0 12:00:00.0000 00","device","wire",1000)!;
            oldHeat.State=HeatState.Running;
            oldHeat.RecordingLive=true;
            oldHeat.RecordingId="original-clip";
            oldHeat.Finishes.Add(new FinishEvent{Impulse=TimyParser.Parse("0001 C1M 12:00:03.2100 00","device","wire",3211000)!});
            var retained=mixed.Engine.Members(oldHeat).First();
            retained.Start=oldHeat.Start;
            retained.State=RunState.Confirmed;
            retained.Revisions.Add(new ResultRevision(1,Wire.Id(),"confirmed",3210000L,null,null,"original-clip","test",DateTimeOffset.UtcNow));
            reject(()=>mixed.RepeatMixed(oldHeat.Id,oldHeat.Version),"keep recording safe during rerun");
            oldHeat=mixed.Engine.ActiveHeat!;
            oldHeat.RecordingLive=false;
            oldHeat.RecordingStopped=true;
            var before=oldHeat.Version;
            reject(()=>mixed.RepeatMixed(oldHeat.Id,before+1),"reject stale rerun");
            var replacement=mixed.RepeatMixed(oldHeat.Id,before);
            var fresh=mixed.Engine.GetHeat(replacement);
            check(fresh.ReplacesHeatId==oldHeat.Id && fresh.Start==null && fresh.Finishes.Count==0 &&
                fresh.Profile==oldHeat.Profile && fresh.RecordingId=="" &&
                mixed.Engine.Members(fresh).Select(r=>r.Athlete.Id).SequenceEqual(mixed.Engine.Members(oldHeat).Select(r=>r.Athlete.Id)) &&
                mixed.Engine.Members(fresh).All(r=>r.ElapsedUs==null && !oldHeat.RunIds.Contains(r.Id)),
                "fresh mixed rerun keeps order and profile only");
            reject(()=>mixed.RepeatMixed(oldHeat.Id,before),"reject duplicate rerun");
            var liveRepeat=ObstacleTimer.Live.Scoreboard.Project("test","test",mixed.Engine.Athletes,mixed.Engine.Heats,mixed.Engine.Runs,[],mixed.Engine.Teams.ToArray()).Flights.Single();
            check(liveRepeat.Stage.Contains("重跑") && liveRepeat.Done==4 && liveRepeat.Total==6 &&
                liveRepeat.Results.First().Rows.All(row=>row[2]=="待确认"),"live ignores superseded time and counts slot once");
            Finish(true,false,1);
            check(Board().All(r=>r.Overall==null),"no overall before women final");
            Finish(true,true,1);
            check(Board().Take(7).Select(r=>r.Entry.Man).SequenceEqual(new[]{"m4","m2","m1","m0","m3","m5","m6"}) &&
                Board()[0].Final?.Total=="64.018000" && Board()[3].Overall==4 && Board()[3].Final is {Total:"DNS", TotalUs:null} && Board()[4].Overall==5 && Board()[7].Overall==null,"final resets time and non-finalists keep qualifying order");
        }
        finally{mixed.DisposeAsync().AsTask().GetAwaiter().GetResult();}
        var loaded=new TimingHub(teamDir,38028,true);
        try
        {
            var engine=loaded.Engine;
            var archive=engine.Heats.Single(h=>h.ReplacedByHeatId!=null && h.RecordingId=="original-clip");
            check(archive.RecordingId=="original-clip" && archive.Finishes.Count==1 &&
                engine.GetHeat(archive.ReplacedByHeatId!).ReplacesHeatId==archive.Id &&
                engine.Members(archive).First().ElapsedUs==3210000L,"original score, STOP and recording survive restart");
            reject(()=>loaded.ReopenHeat(archive.Id,archive.Version,"test"),"archived group stays read-only");
            check(engine.Heats.Count(h=>h.Mixed!=null)==8 && MixedRace.Results(engine.Teams.ToArray(),engine.Heats,engine.Runs)[0].Entry.Man=="m4","mixed ranking survives restart");
        }
        finally{loaded.DisposeAsync().AsTask().GetAwaiter().GetResult();}
        check(ScoreDisplay.Seconds(19768999)=="19.76" && ScoreDisplay.Team("19.700001")=="19.70" && ScoreDisplay.Team("DNS")=="DNS","display hundredths only");
        var reverse=new TimingHub(Path.Combine(dir,"reverse-all"),38029,true);
        try
        {
            reverse.SaveCompetitionInformation(CompetitionInformation.Empty with {Name="全组逆序",SnowboardCross=true,ReverseSecondRun=true});
            var entries=Enumerable.Range(1,6).Select(i=>new Athlete("a"+i,i.ToString(),"运动员"+i,"队","乙组男子")).ToArray();
            reverse.ImportRoster(entries);
            reverse.SaveDraw(entries.Select(a=>a.Id).ToArray());
            check(reverse.Engine.Divisions.Single().Starts.SequenceEqual(entries.Concat(entries.Reverse()).Select(a=>a.Id)),"reverse all second run");
        }
        finally { reverse.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        var sbx=new TimingHub(Path.Combine(dir,"two-runs"),38029,true);
        try
        {
            sbx.SaveCompetitionInformation(CompetitionInformation.Empty with {Name="两轮",SnowboardCross=true,FirstSeedCount=2});
            var entries=Enumerable.Range(1,6).Select(i=>new Athlete("a"+i,i.ToString(),"运动员"+i,"队","乙组男子")).ToArray();
            sbx.ImportRoster(entries);
            sbx.SaveDraw(entries.Select(a=>a.Id).ToArray());
            var d=sbx.Engine.Divisions.Single();
            check(d.Starts.Skip(6).SequenceEqual(new[]{"a2","a1","a3","a4","a5","a6"}),"reverse first two seeds only");
            var e=sbx.Engine;
            e.TimyOnline=true;
            e.BeginDivision(d,new TimingProfile(10000,RoundingMode.Cut,true));
            int[] secs=[20,21,20,20,20,20,20,22,21,21,21,21];
            QualificationPlace[] Board()=>QualificationPlace.Calculate(e.Heats,e.Runs,3,d);
            for(int i=0;i<secs.Length;i++)
            {
                e.OnImpulse(TimyParser.Parse($"0001 C0 12:{i:00}:00.0000 00","device","wire",i*1000000+1)!);
                e.OnImpulse(TimyParser.Parse($"0001 C1 12:{i:00}:{secs[i]:00}.0000 00","device","wire",i*1000000+100)!);
                e.AutoFinish();
                if(i==5) check(Board().Count(p=>p.Rank==1)==5,"round one provisional ties retained");
            }
            RaceRun Leg(int i)=>e.Members(e.GetHeat(d.Qualifiers[i])).Single();
            Leg(10).State=RunState.Dnf;
            Leg(11).State=RunState.Dns;
            check(Board().Select(p=>p.Run.Athlete.Id).SequenceEqual(new[]{"a4","a3","a2","a1","a5","a6"}),"two runs tie by combined time, later starter and DNF before DNS");
            Leg(1).State=RunState.Dnf;
            Leg(5).State=RunState.Dns;
            check(Board().Length==5 && Board().Single(p=>p.Run.Athlete.Id=="a2").Run==Leg(6),"valid second run counts after DNF and no finishers excluded");
            Leg(4).State=RunState.Dnf;
            check(Board().Last().Run.State==RunState.Dnf && Board().Length==5,"two DNF retained once");
            Leg(0).State=RunState.Dsq;
            check(Board().All(p=>p.Run.Athlete.Id!="a1"),"DSQ excluded even with other valid leg");
        }
        finally { sbx.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        foreach(int limit in new[]{16,32})
        foreach(int n in Enumerable.Range(0,35))
        foreach(bool consolation in new[]{true,false})
        {
            var d=new Division{Quota=limit,SmallFinal=consolation};
            int[] choices=d.Options(n);
            int count=Math.Min(n,limit);
            int expected=count switch {<3=>0,<=4=>4,<=6=>count,<=8=>8,<=11=>count,<=16=>16,<=23=>count,_=>32};
            check(choices.SequenceEqual(expected==0?Array.Empty<int>():[expected]) &&
                d.Places(n)==(count<3?0:count),$"custom draw {limit}/{n}");
            foreach(int format in choices)
            {
                var division=new Division{Quota=limit,SmallFinal=consolation};
                var table=Enumerable.Range(1,n).Select(i=>new QualificationPlace(new RaceRun{
                    Athlete=new Athlete("id"+i,i.ToString(),"选手"+i,"单位")},i,QualificationStatus.Qualified)).ToArray();
                var selected=table.Take(format).Select(p=>p.Run.Athlete.Id).ToArray();
                division.Seed(selected,table,format);
                if(Division.UsesQhr(format))
                {
                    int main=count<=6?4:count<=11?8:16;
                    int groups=(count-main+1)/2;
                    check(division.Matches.Count==groups && division.Matches.SelectMany(m=>m.Ids).Order()
                        .SequenceEqual(selected.Skip(main-2*groups).Order()),"QHR coverage "+n);
                    if(count==11) check(division.Matches[0].Ids.SequenceEqual(["id5","id8","id9"]) &&
                        division.Matches[1].Ids.SequenceEqual(["id6","id7","id10","id11"]),"11 QHR vests");
                    foreach(var heat in division.Matches.ToArray()) division.Advance(heat.Ids.Reverse().ToArray());
                    var field=selected.Where(id=>!division.Matches.Take(groups).Any(m=>m.Order.Skip(2).Contains(id))).ToArray();
                    check(division.Matches.Skip(groups).SelectMany(m=>m.Ids).SequenceEqual(
                        Division.Bracket(main).SelectMany(row=>row.Select(pos=>field[pos-1]))),"QHR reseed "+n);
                }
                while(division.Next is {} m)
                {
                    if(m.Ids.Length is <2 or >4) throw new Exception("wrong heat size");
                    division.Advance(m.Ids.Reverse().ToArray());
                }
                var ranks=division.Standings(table,[]);
                check(ranks.Length==n && ranks.Select(p=>p.AthleteId).Distinct().Count()==n &&
                    ranks.Select(p=>p.Rank).SequenceEqual(Enumerable.Range(1,n).Cast<int?>()) &&
                    ranks.Skip(selected.Length).Select(p=>p.AthleteId).SequenceEqual(table.Skip(selected.Length).Select(p=>p.Run.Athlete.Id)),
                    $"all ranks including eliminated athletes {n}/{format}/{consolation}");
            }
        }
        foreach(int count in new[]{5,6})
        {
            var engine=new RaceEngine("qhr"){TimyOnline=true};
            for(int i=0;i<count;i++) engine.Athletes.Add(new Athlete("q"+i,i.ToString(),"Q"+i,"队","甲组男子"));
            var ids=engine.Athletes.Select(a=>a.Id).ToArray();
            var d=new Division{Name="甲组男子",Quota=count==5?16:32,SmallFinal=true,OriginalStarts=ids,
                Starts=count==5?ids:ids.Concat(ids.Reverse()).ToArray(),TwoRuns=count==6};
            engine.Divisions.Add(d);
            engine.BeginDivision(d,new TimingProfile(10000,RoundingMode.Cut,true));
            for(int i=0;i<d.Starts.Length;i++)
            {
                engine.OnImpulse(TimyParser.Parse($"0001 C0 12:{i:00}:00.0000 00","device","wire",i*1000000+1)!);
                engine.OnImpulse(TimyParser.Parse($"0001 C1 12:{i:00}:{i+10:00}.0000 00","device","wire",i*1000000+100)!);
                engine.AutoFinish();
            }
            var table=QualificationPlace.Calculate(engine.Heats,engine.Runs,d.Quota,d);
            if(count==5)
            {
                var runs=d.Qualifiers.Select(id=>engine.Members(engine.GetHeat(id)).Single()).ToArray();
                runs[0].State=RunState.Dnf; runs[1].State=RunState.Dns; runs[2].State=RunState.Dsq;
                var eligible=QualificationPlace.Calculate(engine.Heats,engine.Runs,d.Quota,d);
                check(eligible.Select(p=>p.Run.Athlete.Id).SequenceEqual(["q3","q4","q0"]),"retain DNF after times, exclude DNS and DSQ");
                foreach(var r in runs) r.State=RunState.Confirmed;
            }
            reject(()=>d.Seed(ids[..^1],table,5),"cannot omit a QHR athlete");
            if(count==5) d.Seed(ids,table,5);
            else { d.Seeds=ids; d.Matches=[new Match(6,1,ids[2..])]; } // Legacy saved six-person QHR.
            check(d.Next!.Ids.SequenceEqual(ids.Skip(2)) && d.Matches.Count==1,"QHR excludes top two "+count);
            engine.OnlinePhone="phone";
            var heat=engine.BeginDivision(d,new());
            heat.RecordingStopped=true;
            var order=heat.RunIds.AsEnumerable().Reverse().ToArray();
            reject(()=>engine.ConfirmOrder(heat.Id,heat.Version,"clip",order[..^1]),"incomplete QHR blocked");
            engine.ConfirmOrder(heat.Id,heat.Version,"clip",order);
            var final=engine.ActiveHeat!;
            check(d.Next!.Ids.SequenceEqual(new[]{ids[0],ids[1],ids[^2],ids[^1]}) && d.Matches.Count==2 &&
                d.Standings(table,engine.Runs).Length==0,"QHR top two join direct seeds in seed order");
            final.RecordingStopped=true;
            engine.ConfirmOrder(final.Id,final.Version,"final",final.RunIds.ToArray());
            var ranks=d.Standings(table,engine.Runs);
            check(ranks.Select(r=>r.AthleteId).SequenceEqual(d.Matches.Last().Order.Concat(ids.Skip(2).Reverse().Skip(2))) &&
                ranks.Select(r=>r.Rank).SequenceEqual(Enumerable.Range(1,count).Cast<int?>()) && engine.ActiveHeat==null,"QHR final ranks and no consolation "+count);
        }
        foreach (bool small in new[]{false,true})
        foreach (int quota in new[]{16,32})
        {
            var engine=new RaceEngine("event"){TimyOnline=true};
            for(int i=0;i<quota;i++)engine.Athletes.Add(new Athlete(Wire.Id(),(i+1).ToString(),"A"+i,"队","甲组男子"));
            var d=new Division{Name="甲组男子",Quota=quota,SmallFinal=small,Starts=engine.Athletes.Select(a=>a.Id).ToArray()};
            engine.Divisions.Add(d);
            engine.BeginDivision(d,new TimingProfile(10000,RoundingMode.Cut,true));
            for(int i=0;i<quota;i++)
            {
                var start=TimyParser.Parse($"0001 C0 12:{i:00}:00.0000 00","device","wire",i*1000000+1)!;
                var stop=TimyParser.Parse($"0001 C1 12:{i:00}:{i+10:00}.0000 00","device","wire",i*1000000+100)!;
                engine.OnImpulse(start);
                engine.OnImpulse(stop);
                d.Paused=i==0;
                engine.AutoFinish();
                if(i==0)check(engine.ActiveHeat?.State==HeatState.Running,"pause retains STOP");
                d.Paused=false;engine.AutoFinish();
                engine.OnImpulse(stop); engine.AutoFinish();
            }
            var table=QualificationPlace.Calculate(engine.Heats,engine.Runs,quota);
            check(engine.ActiveHeat==null && table.Length==quota && table.Select(p=>p.Run.Athlete.Id).SequenceEqual(d.Starts),"rotated "+quota+" starts and ranked");
            if(quota==32)
            {
                var original=table.Skip(15).Select(p=>p.Run).ToArray();
                foreach(var r in original) r.State=RunState.Dnf;
                var tied=QualificationPlace.Calculate(engine.Heats,engine.Runs,16,d);
                check(tied.Length==32 && tied.Skip(15).All(p=>p.Status==QualificationStatus.CutoffTie && p.Rank==16),
                    "DNF cutoff waits for jury order");
                var draw=new Division{Quota=16};
                var chosen=d.Starts.Take(15).Append(d.Starts.Last()).ToArray();
                draw.Seed(chosen,tied);
                check(draw.Seeds.SequenceEqual(chosen) && draw.Matches.Count==4,"DNF tie can fill last seat");
                foreach(var r in original) r.State=RunState.Confirmed;
            }
            d.Seed(d.Starts,table);
            check(d.Matches.SelectMany(m=>m.Ids).ToHashSet().SetEquals(d.Starts),"each qualified athlete appears once");
            engine.OnlinePhone="phone";
            engine.BeginDivision(d,new());
            while(d.Next is {} match)
            {
                check(d.Standings(table,engine.Runs).Length==0,"no final ranking before big final");
                var h=engine.ActiveHeat!;
                h.RecordingStopped=true;
                var order=h.RunIds.AsEnumerable().Reverse().ToArray();
                reject(()=>engine.ConfirmOrder(h.Id,h.Version,"clip",[order[0],order[0],order[2],order[3]]),"reject duplicate PK selection");
                if(match.IsSmallFinal)
                {
                    reject(()=>engine.EnterOrder(h.Id,h.Version,order," "),"PK manual requires reason");
                    reject(()=>engine.EnterTime(h.Id,h.Version,order[0],0,12345,"错误"),"PK rejects elapsed time");
                    engine.EnterOrder(h.Id,h.Version,order,"录像缺失");
                    check(engine.Get(order[0]).Revisions.Last().Note.Contains("录像缺失"),"PK manual order stores reason");
                }
                else engine.ConfirmOrder(h.Id,h.Version,"clip",order);
                check(engine.Get(order[0]).ElapsedUs==null && RaceEngine.RankOf(engine.Get(order[0]),engine.Runs)==(match.IsSmallFinal?5:1) &&
                    match.Order[0]==engine.Get(order[0]).Athlete.Id,"click order saved without time");
            }
            check(d.Matches.Count==quota/2-(small?0:1) && engine.ActiveHeat==null,"final closes "+quota+" bracket");
            if (small)
            {
                var semis=d.Matches.Where(m=>m.Size==8).ToArray();
                check(d.Matches[^2].IsSmallFinal && !d.Matches[^1].IsSmallFinal &&
                    d.Matches[^2].Ids.ToHashSet().SetEquals(semis.SelectMany(m=>m.Order.Skip(2))) &&
                    d.Matches[^1].Ids.ToHashSet().SetEquals(semis.SelectMany(m=>m.Order.Take(2))),"small final precedes big final with correct entrants");
                check(engine.Runs.Where(r=>r.HeatId==d.Matches[^2].HeatId).Select(r=>r.Placement).Order().SequenceEqual(new int?[]{5,6,7,8}),"small final assigns places 5–8");
            }
            var ranked=d.Standings(table,engine.Runs);
            check(ranked.Select(x=>x.Rank).SequenceEqual(Enumerable.Range(1,quota).Select(i=>(int?)i)) &&
                ranked.Select(x=>x.AthleteId).ToHashSet().SetEquals(d.Seeds),"all final ranks unique");
            check(ranked.Take(4).Select(x=>x.AthleteId).SequenceEqual(d.Matches.Last().Order),"championship podium");
            if (small) check(ranked.Skip(4).Take(4).Select(x=>x.AthleteId).SequenceEqual(d.Matches[^2].Order),"small final overrides qualification");
            for(int size=small?16:8;size<=quota;size*=2)
            {
                var losers=ranked.Skip(size/2).Take(size/2).Select(x=>x.AthleteId);
                var heats=d.Matches.Where(m=>m.Size==size);
                var expected=heats.Select(m=>m.Order[2]).OrderBy(id=>Array.IndexOf(d.Seeds,id))
                    .Concat(heats.Select(m=>m.Order[3]).OrderBy(id=>Array.IndexOf(d.Seeds,id)));
                check(losers.SequenceEqual(expected),"thirds before fourths in round "+size);
            }
            using var store=new Store(Path.Combine(dir,quota.ToString()+small));
            store.Save(engine,"flowTest",new{});
            var restored=new RaceEngine("restored");
            store.Load(restored);
            check(restored.Divisions.Single().Standings(QualificationPlace.Calculate(restored.Heats,restored.Runs,quota),restored.Runs).SequenceEqual(ranked),"final ranks survive restart");
            check(restored.Divisions.Single().SmallFinal==small &&
                (!small || restored.Divisions.Single().Matches[^2].IsSmallFinal && restored.Divisions.Single().Matches[^2].Order.SequenceEqual(d.Matches[^2].Order)) &&
                restored.Divisions.Single().Matches.Last().Order.SequenceEqual(d.Matches.Last().Order),"saved bracket survives restart");
        }
    }
}
