using System.Windows;
using System.Windows.Controls;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public partial class MainWindow
{
    private record SheetRow(string Division,string Round,string Position,string Bib,string Person,string Unit,string Rank,string Score,string AthleteId="",CompetitionPrint.TeamRow? Mixed=null);
    private bool loadingSheet;

    private IEnumerable<SheetRow> CollectSheet(bool results)
    {
        var people=picks.ToDictionary(p=>p.Athlete.Id,p=>p.Athlete);
        var byHeat=runs.Where(r=>r.HeatId!=null).ToLookup(r=>r.HeatId);
        foreach(var d in flights)
        {
            SheetRow Row(string id,string round,int? pos,string rank="",string score="")
            {
                var a=people[id];
                return new(d.Name,round,pos?.ToString()??"",a.Bib,a.Name,a.Team,rank,score,a.Id);
            }
            int n=d.TwoRuns?d.OriginalStarts.Length:d.Starts.Length;
            for(int i=0;i<d.Starts.Length;i++)
            {
                var run=i<d.Qualifiers.Count?byHeat[d.Qualifiers[i]].FirstOrDefault():null;
                yield return Row(d.Starts[i],$"资格赛第 {i/n+1} 轮",i%n+1,"",results?QualificationPlace.Display(run):"");
            }
            var table=Table(d);
            if(results)
                foreach(var p in table)
                    yield return Row(p.Run.Athlete.Id,"资格赛排名",null,p.Rank.ToString(),QualificationPlace.Display(p.Run));
            for(int i=0;i<d.Seeds.Length;i++)
                yield return Row(d.Seeds[i],"晋级名单",i+1);
            foreach(var match in d.Matches)
            {
                var ids=results && match.Order.Length>0?match.Order:match.Ids;
                foreach(var id in ids)
                {
                    var r=byHeat[match.HeatId].FirstOrDefault(r=>r.Athlete.Id==id);
                    yield return Row(id,match.Label,Array.IndexOf(match.Ids,id)+1,
                        results?r?.Placement?.ToString()??"":"",
                        results && r is {IsTerminal:true,Placement:null}?r.State.ToString().ToUpperInvariant():"");
                }
            }
            if(results)
                foreach(var place in d.Standings(table,runs))
                    yield return Row(place.AthleteId,"最终排名",null,place.Label,place.Basis);
        }
        foreach(var age in mixedEntries.Where(t=>t.Group>0).GroupBy(t=>t.Age))
        {
            string division=age.Key+"混合团体";
            var teams=MixedRace.Results(age.ToArray(),heats,runs);
            foreach(bool final in new[]{false,true})
            {
                var stage=age.Select(entry=>teams.Single(t=>t.Entry==entry)).Where(t=>!final || t.Entry.FinalSeed>0).OrderBy(t=>final?t.Entry.FinalSeed:t.Entry.Group).ToArray();
                if(final)
                    foreach(var t in stage)
                    {
                        var man=people[t.Entry.Man]; var woman=people[t.Entry.Woman];
                        yield return new(division,"决赛晋级名单",t.Entry.FinalSeed.ToString(),man.Bib+"/"+woman.Bib,
                            man.Name+" / "+woman.Name,t.Entry.Unit,"",results?ScoreDisplay.Team(t.Qualifying.Total):"",
                            Mixed:new("决赛晋级名单",t.Entry.FinalSeed.ToString(),t.Entry.Unit,man,woman,null,t.Qualifying));
                    }
                foreach(bool women in new[]{false,true})
                {
                    foreach(var group in stage.GroupBy(t=>final?1:t.Entry.Group))
                    {
                        int pos=0;
                        foreach(var t in group)
                        {
                            var a=people[women?t.Entry.Woman:t.Entry.Man];
                            var leg=final?t.Final!:t.Qualifying;
                            string round=(women?"女子":"男子")+(final?"决赛":$"预赛第 {group.Key} 组");
                            yield return new(division,round,
                                (++pos).ToString(),a.Bib,a.Name,t.Entry.Unit,"",results?ScoreDisplay.Team(women?leg.Woman:leg.Man):"",a.Id,
                                new(round,pos.ToString(),t.Entry.Unit,people[t.Entry.Man],people[t.Entry.Woman],women,leg));
                        }
                    }
                }
                if(results)
                    foreach(var t in teams.OrderBy(t=>(final?t.Overall:t.Rank)??int.MaxValue))
                    {
                        if(final && stage.Length==0) break;
                        var a=people[t.Entry.Man]; var b=people[t.Entry.Woman];
                        string round=final?"团体最终排名":"团体预赛排名";
                        string rank=((final?t.Overall:t.Rank)?.ToString()??"—")+((final?t.FinalTie:t.Tie)?" 并列":"");
                        var time=final?t.Final??t.Qualifying:t.Qualifying;
                        yield return new(division,round,"",a.Bib+"/"+b.Bib,a.Name+" / "+b.Name,t.Entry.Unit,
                            rank,ScoreDisplay.Team(time.Total),Mixed:new(round,"",t.Entry.Unit,a,b,null,time,rank,final&&t.Final==null));
                    }
            }
        }
    }

    private void ViewRounds(object sender,RoutedEventArgs e)
    {
        WorkspaceTabs.SelectedItem=PrintTab;
        SheetType.SelectedIndex=0;
        var name=Current?.Mixed is {} slot?slot.Age+"混合团体":Flight?.Name;
        SheetDivision.SelectedIndex=name==null?0:Math.Max(0,SheetDivision.Items.IndexOf(name));
        SheetRound.SelectedIndex=0;
    }
    private void ReloadSheet(object sender,RoutedEventArgs e)=>LoadSheet();
    private void ChangeSheet(object sender,SelectionChangedEventArgs e)
    {
        if(loadingSheet)return;
        if(sender!=SheetRound && SheetRound.SelectedIndex>0)SheetRound.SelectedIndex=0;
        LoadSheet();
    }
    private void LoadSheet()
    {
        if(loadingSheet)return;
        loadingSheet=true;
        try
        {
            if(SheetType.Items.Count==0){SheetType.ItemsSource=new[]{"出发顺序","分轮成绩单","资格赛成绩","PK 晋级对阵图","最终成绩单"};SheetType.SelectedIndex=0;}
            bool results=SheetType.SelectedIndex!=0;
            var rows=CollectSheet(results).ToArray();
            bool report=SheetType.SelectedIndex>=2;
            SheetRound.Visibility=report?Visibility.Collapsed:Visibility.Visible;
            if(report)
            {
                var finishedTeams=rows.Where(r=>r.Round=="团体最终排名" && r.Rank!="—").Select(r=>r.Division).ToHashSet();
                var ranked=rows.Where(r=>r.Round=="资格赛排名").Select(r=>r.Division).ToHashSet();
                rows=rows.Where(r=>SheetType.SelectedIndex switch
                {
                    2=>r.Round=="资格赛排名" || r.Round.StartsWith("资格赛第") && !ranked.Contains(r.Division),
                    3=>flights.Any(d=>d.Name==r.Division && d.Matches.Any(m=>m.Label==r.Round)),
                    _=>r.Round=="最终排名" || r.Round=="团体最终排名" && finishedTeams.Contains(r.Division)
                }).ToArray();
            }
            Choices(SheetDivision,"全部小项",rows.Select(r=>r.Division));
            rows=rows.Where(r=>MatchesFilter(SheetDivision,r.Division)).ToArray();
            Choices(SheetRound,"全部轮次",rows.Select(r=>r.Round));
            rows=rows.Where(r=>MatchesFilter(SheetRound,r.Round)).ToArray();
            if(!SheetGrid.Items.Cast<SheetRow>().SequenceEqual(rows)) SheetGrid.ItemsSource=rows;
            bool mixed=rows.Length>0 && rows.All(r=>r.Mixed!=null);
            SheetGrid.Columns[5].DisplayIndex=mixed?3:5;
            SheetGrid.Columns[4].Header=mixed?"运动员（男 / 女）":"姓名";
            SheetGrid.Columns[6].Visibility=SheetGrid.Columns[7].Visibility=results?Visibility.Visible:Visibility.Collapsed;
            SheetCaption.Text=rows.Length==0?"暂无名单，请先确认抽签或晋级":$"{reportInfo.Name}　{SheetType.SelectedItem} · {rows.Length} 条";
        }
        finally {loadingSheet=false;}
    }

    private void PrintSheet(object sender,RoutedEventArgs e)
    {
        var rows=SheetGrid.Items.Cast<SheetRow>().ToArray();
        if(rows.Length==0)return;
        string sheetName=SheetType.Text;
        int kind=SheetType.SelectedIndex;
        if(kind>=2 || rows.All(r=>r.Round=="最终排名") || rows.All(r=>r.Round=="资格赛排名"))
        {
            if(kind<2)kind=rows[0].Round=="最终排名"?4:2;
            ShowCompetitionReport(kind,flights.Where(d=>rows.Any(r=>r.Mixed==null && r.Division==d.Name)),mixed:rows.Where(r=>r.Mixed!=null));
            return;
        }
        ShowLists(rows,kind==1,sheetName);
    }

    private void ShowLists(IEnumerable<SheetRow> rows,bool results,string title)
    {
        var report=new CompetitionPrint(reportInfo);
        var byId=picks.ToDictionary(p=>p.Athlete.Id,p=>p.Athlete);
        foreach(var group in rows.GroupBy(r=>(r.Division,Stage:PrintStage(r.Round),Team:r.Mixed!=null)))
        {
            if(group.Key.Team)
            {
                report.MixedList(group.Key.Division,title,group.Select(r=>r.Mixed!),results);
                continue;
            }
            var entries=group.Select(r=>new CompetitionPrint.Entry(
                byId.GetValueOrDefault(r.AthleteId)??new Athlete(r.Division+"/"+r.Bib,r.Bib,r.Person,r.Unit),
                r.Round,r.Position,r.Rank,r.Score));
            report.List(group.Key.Division,title,entries,results);
        }
        if(report.Count>0)new QualificationPreview(title,report.Html()){Owner=this}.ShowDialog();
    }

    private static string PrintStage(string round)
    {
        int split=round.LastIndexOf(" 第",StringComparison.Ordinal);
        return split>0 && round.EndsWith("组")?round[..split]:round;
    }
}
