using System.Windows;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public partial class MainWindow
{
    private void ShowCompetitionReport(int kind,IEnumerable<Division> divisions,Window? owner=null,IEnumerable<SheetRow>? mixed=null)
    {
        var report=new CompetitionPrint(reportInfo);
        var people=picks.ToDictionary(p=>p.Athlete.Id,p=>p.Athlete);
        string title=kind switch{2=>"资格赛成绩",3=>"晋级对阵图",_=>"最终成绩"};
        foreach(var d in divisions)
        {
            var table=Table(d);
            if(kind==4)report.Final(d,table,runs,people);
            else if(kind==3)report.Bracket(d,table,runs,people);
            else
            {
                var lines=new List<CompetitionPrint.Qualifier>();
                long Score(RaceRun r)=>r.Profile!.Round(r.ElapsedUs!.Value);
                foreach(var q in table.OrderBy(q=>d.Seeds.Length>0 && !d.Seeds.Contains(q.Run.Athlete.Id)))
                {
                    var r=q.Run;
                    string group=d.Seeds.Length>0?d.Seeds.Contains(r.Athlete.Id)?"晋级":"未晋级":
                        !RoundsClosed(d)?"暂列":q.Status==QualificationStatus.CutoffTie?"待裁定":"待确认";
                    long gap=r.State==RunState.Dnf?0:Score(r)-Score(table[0].Run);
                    lines.Add(new(people[r.Athlete.Id],group,q.Rank.ToString(),
                        QualificationPlace.Display(q.First),QualificationPlace.Display(q.Second),QualificationPlace.Display(r),
                        gap==0?"—":"+"+r.Profile!.Display(gap),table.Count(p=>p.Rank==q.Rank)>1?"*":""));
                }
                var byHeat=runs.Where(r=>!r.HeatDeleted && r.HeatId!=null && d.Qualifiers.Contains(r.HeatId)).ToDictionary(r=>r.HeatId!);
                foreach(var id in d.Starts.Distinct().Except(table.Select(q=>q.Run.Athlete.Id)))
                {
                    var legs=d.Qualifiers.Select(h=>byHeat.GetValueOrDefault(h)).Where(r=>r?.Athlete.Id==id).ToArray();
                    if(legs.Length==0)continue;
                    lines.Add(new(people[id],"暂无有效成绩","—",QualificationPlace.Display(legs.First()),
                        QualificationPlace.Display(legs.ElementAtOrDefault(1)),QualificationPlace.Display(legs.Last()),""));
                }
                report.Qualification(d.Name,title,d.TwoRuns,lines);
            }
        }
        if(kind==4 && mixed!=null)
            foreach(var group in mixed.GroupBy(r=>r.Division))
                report.MixedList(group.Key,title,group.Select(r=>r.Mixed!),true);
        if(report.Count==0){MessageBox.Show(owner??this,"尚无可打印的"+title+"，请先确认相应成绩。",title);return;}
        new QualificationPreview(title,report.Html()){Owner=owner??this}.ShowDialog();
    }
}
