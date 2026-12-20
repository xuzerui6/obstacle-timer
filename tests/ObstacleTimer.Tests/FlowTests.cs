using ObstacleTimer.Core;
using ObstacleTimer.Desktop;
using System.IO.Compression;

internal static class FlowTests
{
    public static void Run(Action<bool,string> check,Action<Action,string> reject)
    {
        var dir=Directory.CreateTempSubdirectory("competition-flow-").FullName;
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
        check(athletes.Select(a=>a.Division).Distinct().Count()==6 && athletes.Select(a=>a.Bib).Distinct().Count()==6,"Excel six classes and unique assigned bibs");
        var csv=Path.Combine(dir,"bad.csv");
        File.WriteAllText(csv,"号码,姓名,组别,性别\n1,甲,甲,男\n1,乙,乙,女");
        reject(()=>RosterImport.Read(csv,[],2026),"reject duplicate bib");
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
            hub.ChangeTeam(null,null,4);
            check(hub.Engine.Teams.All(t=>t.Group==1),"mixed draws are per class");
            hub.Engine.OnlinePhone="phone";
            string id=hub.BeginTeam("甲组",1,new TimingProfile(10000,RoundingMode.Cut,true));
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
            check(mixed.Engine.ActiveHeat==null && Board()[0].Qualifying.Total=="60.00" && Board().Count(r=>r.Rank==4 && r.Tie)==2 &&
                Board().Single(r=>r.Entry.Man=="m7").Qualifying.TotalUs==null,"published times summed, tie and DNF retained");
            reject(()=>mixed.ConfirmTeamFinal("甲组",["m0","m1","m2","m5"]),"cannot bypass faster team");
            mixed.ConfirmTeamFinal("甲组",["m0","m1","m2","m4"]);
            var qualifier=mixed.Engine.Heats.First();
            reject(()=>mixed.ReopenHeat(qualifier.Id,qualifier.Version,"test"),"locked preliminary after advancement");
            Finish(true,false,1);
            check(Board().All(r=>r.Overall==null),"no overall before women final");
            Finish(true,true,1);
            check(Board().Take(7).Select(r=>r.Entry.Man).SequenceEqual(new[]{"m4","m2","m1","m0","m3","m5","m6"}) &&
                Board()[0].Final?.Total=="64.00" && Board()[4].Overall==5 && Board()[7].Overall==null,"final resets time and non-finalists keep qualifying order");
        }
        finally{mixed.DisposeAsync().AsTask().GetAwaiter().GetResult();}
        var loaded=new TimingHub(teamDir,38028,true);
        try
        {
            var engine=loaded.Engine;
            check(engine.Heats.Count(h=>h.Mixed!=null)==6 && MixedRace.Results(engine.Teams.ToArray(),engine.Heats,engine.Runs)[0].Entry.Man=="m4","mixed ranking survives restart");
        }
        finally{loaded.DisposeAsync().AsTask().GetAwaiter().GetResult();}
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
                engine.ConfirmOrder(h.Id,h.Version,"clip",order);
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
