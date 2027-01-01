using System.Globalization;
using System.Net;
using System.Text;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

// The printed order comes from the same snapshot as the ranking and bracket views.
public sealed partial class CompetitionPrint(CompetitionInformation info)
{
    private readonly List<string> pages=[];
    private readonly DateTime created=DateTime.Now;
    private static string H(string? value)=>WebUtility.HtmlEncode(value??"");
    private static string Time(string seconds)
    {
        if(!decimal.TryParse(seconds,NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var t) || t<60)return seconds;
        int digits=seconds.Contains('.')?seconds.Length-seconds.IndexOf('.')-1:0;
        return (int)(t/60)+":"+(t%60).ToString("00"+(digits==0?"":"."+new string('0',digits)),CultureInfo.InvariantCulture);
    }

    private const string Style="""
    <!doctype html><html lang="zh-CN"><meta charset="utf-8"><style>
    @page{size:A4 portrait;margin:0}
    *{box-sizing:border-box}body{margin:0;background:#e1e6ec;font:9pt Arial,"Microsoft YaHei",sans-serif;color:#111}
    section{background:white;width:210mm;height:296mm;padding:10mm 9mm;margin:10px auto;display:flex;flex-direction:column}
    header{text-align:center;border-top:1.4pt solid;border-bottom:1pt solid;padding:2mm;font-weight:bold;font-size:11pt}
    header div{font-size:14pt;margin-bottom:1mm}
    .head{display:grid;grid-template-columns:1fr 2fr 1fr;align-items:center;text-align:center;border-bottom:1pt solid;padding:2mm 0}
    .head b{font-size:18pt;text-align:left}.head aside{text-align:right}.head strong{font-size:12pt}
    small{display:block;letter-spacing:1px;font-size:8pt}.meta,footer{display:flex;justify-content:space-between;padding:2mm 0;font-size:8pt}
    footer{border-top:1pt solid;margin-top:auto}
    table{width:100%;table-layout:fixed;border-collapse:collapse;font-size:8.4pt}
    thead{border:1pt solid}td,th{height:5.6mm;text-align:center;padding:0 .6mm;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
    th{height:8mm;font-size:8pt}td:first-child,td:nth-child(3){font-weight:bold}
    table:not(.mixed) :is(td,th):is(:nth-child(3),:nth-child(4)){text-align:left}
    .mixed :is(td,th):nth-child(2),.mixed :is(td,th):nth-child(3),.paired :is(td,th):nth-child(4){text-align:left}
    .mixed td:nth-child(2),.paired td:nth-child(4),.paired td:last-child{font-weight:bold}
    .group td{text-align:left;border-top:.6pt solid;height:6.2mm;font-size:9pt}
    .sub td{text-align:left;padding-left:3mm;font-weight:normal;font-size:8pt}
    .sb td{height:4.75mm}.sb .group td{height:5.2mm}
    .wrap{white-space:normal;overflow-wrap:anywhere;line-height:1.05}
    .detail{margin-top:4mm;font-size:8pt;border:1px solid;line-height:1.65;break-inside:avoid}
    .pair{display:grid;grid-template-columns:1fr 1fr}.pair div+div{border-left:1px solid}
    .detail div{padding:1mm 2mm;overflow-wrap:anywhere}.detail>div+div{border-top:1px solid}
    .sign{display:flex;justify-content:space-around;margin:5mm 0}.sign span{width:39%;border:1px solid;height:18mm;text-align:center;padding:1mm}
    @media print{body{background:white}section{margin:0;break-after:page}section:last-child{break-after:auto}}
    </style><body>
    """;

    public string Html()=>Style+string.Concat(pages)+"</body></html>";
    public int Count=>pages.Count;

    private void Append(string division,string title,string en,IEnumerable<Athlete> participants,List<string> bodies)
    {
        var people=participants.DistinctBy(a=>a.Id).ToArray();
        int teams=people.Select(a=>a.Team.Trim()).Where(t=>t!="").Distinct().Count();
        var sport=info.SnowboardCross?"SBX":info.SkiCross?"SX":"";
        for(int i=0;i<bodies.Count;i++)
        {
            pages.Add($"""
            <section><header><div>{H(info.Name)}</div>{H(info.Venue)}</header>
            <div class=head><b>{sport}</b><div>{H(division)} · {(sport=="SX"?"自由式滑雪":sport=="SBX"?"单板滑雪":"")}障碍追逐<br>
            <strong>{H(title)}</strong><small>{en}</small></div>
            <aside>{info.Date:yyyy-MM-dd}<br>{(info.StartTime is {} start?"开始时间 "+start.ToString("HH:mm"):"")}</aside></div>
            <div class=meta><b>参赛人数　{people.Length}　　参赛单位　{teams}</b></div>
            {bodies[i]}
            <footer><span>{H(division)}　·　{H(title)}</span><span>Obstacle Timer　{created:yyyy-MM-dd HH:mm}</span><span>第 {i+1} / {bodies.Count} 页</span></footer></section>
            """);
        }
    }

    private string Technical()
    {
        static string M(decimal? v)=>v.HasValue?v+" m":"—";
        static string C(decimal? v)=>v.HasValue?v+" ℃":"—";
        return $"""
        <div class=detail><div class=pair><div><b>裁判委员会　Jury</b><br>技术代表　{H(info.TechnicalDelegate)}<br>竞赛长　{H(info.ChiefOfCompetition)}<br>裁判长　{H(info.Referee)}</div>
        <div><b>赛道数据　Technical Data</b><br>赛道　{H(info.CourseName)}　　旗门数　{info.GateCount}<br>起点 / 终点　{M(info.StartAltitude)} / {M(info.FinishAltitude)}<br>落差 / 长度　{M(info.StartAltitude-info.FinishAltitude)} / {M(info.LengthMetres)}</div></div>
        <div><b>场地条件</b>　天气　{H(info.Weather)}　雪况　{H(info.SnowCondition)}　气温　{C(info.AirTemperature)}　雪温　{C(info.SnowTemperature)}</div>
        <div>{(info.SkiCross?"EF 八分之一决赛　QF 四分之一决赛　SF 半决赛　组号后为组内名次　* 并列<br>":"")}DNS 未出发　　DNF 未完赛　　DSQ 取消资格　　— 未提供或不适用</div></div>
        <div class=sign><span>技术代表签字</span><span>成绩负责人签字</span></div>
        """;
    }

    private record Line(Athlete Person,string Group,string Sub,string[] Values,Athlete? Partner=null);
    private void Table(string division,string title,string en,string[] fields,int[] widths,List<Line> rows,string layout="")
    {
        if(rows.Count==0)return;
        bool compact=info.SnowboardCross;
        int capacity=compact?40:35;
        int lastCapacity=compact?26:22;
        string heading=$"<table class='{(compact?"sb ":"")}{layout}'>"+"<thead><tr>"+string.Concat(fields.Select((x,i)=>$"<th style='width:{widths[i]}%'>{x}</th>"))+"</tr></thead><tbody>";
        var bodies=new List<string>();
        var page=new StringBuilder(heading);
        int used=0;
        string? group=null,sub=null;
        void Finish(bool last)
        {
            bodies.Add((used==0?"":page+"</tbody></table>")+(last?Technical():""));
            page=new StringBuilder(heading);
            used=0;
        }
        for(int i=0;i<rows.Count;i++)
        {
            var row=rows[i];
            bool start=group!=row.Group;
            bool subtitle=row.Sub!="" && (start || sub!=row.Sub);
            int rowUnits=row.Values.Select((s,c)=>
            {
                int glyphs=s.Sum(ch=>ch>127?10:6);
                int lines=(int)Math.Ceiling(glyphs*6.0/(widths[c]*54-32));
                return Math.Max(1,(lines+1)/2);
            }).Max();
            int needed=rowUnits+(start?1:0)+(subtitle?1:0);
            // Keep the last few athletes with the technical data and signature area.
            if(used>0 && (used+needed>capacity || (rows.Count-i<=9 && used+needed>lastCapacity)))Finish(false);
            if(start || used==0)
            {
                page.Append($"<tr class=group><td colspan={fields.Length}>{H(row.Group)}{(start?"":"（续）")}</td></tr>");
                if(used==0 && row.Sub!="")subtitle=true;
                used++;
            }
            if(subtitle){page.Append($"<tr class=sub><td colspan={fields.Length}>{H(row.Sub)}</td></tr>");used++;}
            group=row.Group;sub=row.Sub;
            page.Append("<tr>");
            for(int c=0;c<row.Values.Length;c++)
            {
                var value=row.Values[c];
                int units=value.Sum(ch=>ch>127?10:6);
                int font=Math.Clamp((widths[c]*54-32)/Math.Max(1,units),6,8);
                page.Append($"<td class='wrap' style='font-size:{font}pt'>{H(value)}</td>");
            }
            page.Append("</tr>");
            used+=rowUnits;
        }
        if(used>lastCapacity)Finish(false);
        Finish(true);
        Append(division,title,en,rows.SelectMany(r=>r.Partner is {} partner?new[]{r.Person,partner}:new[]{r.Person}),bodies);
    }

    public record Entry(Athlete Person,string Round,string Position,string Rank="",string Score="");
    public void List(string division,string title,IEnumerable<Entry> source,bool results)
    {
        string[] common=["出发位","号码","姓名","单位","出生年"];
        var rows=new List<Line>();
        foreach(var entry in source)
        {
            var a=entry.Person;
            List<string> values=[entry.Position,a.Bib,a.Name,a.Team,a.BirthYear?.ToString()??""];
            if(results)values.AddRange([entry.Rank,entry.Score]);
            else values.Add("");
            rows.Add(new(a,entry.Round,"",values.ToArray()));
        }
        Table(division,title,results?"RESULTS":"START LIST",
            results?[..common,"名次","成绩 / 状态"]:[..common,"备注"],
            results?[8,10,21,23,8,10,20]:[8,10,26,29,9,18],rows);
    }

    public record TeamRow(string Round,string Position,string Unit,Athlete Man,Athlete Woman,
        bool? Women,TeamTime Time,string Rank="",bool FromQualifying=false);

    public void MixedList(string division,string title,IEnumerable<TeamRow> source,bool results)
    {
        var entries=source.ToArray();
        if(entries.Length==0)return;
        bool? women=entries[0].Women;
        bool ranking=entries[0].Rank!="";
        string AthleteLabel(Athlete a)=>string.IsNullOrWhiteSpace(a.Bib)?a.Name:a.Bib+" · "+a.Name;
        var rows=new List<Line>();
        foreach(var entry in entries)
        {
            var leg=entry.Time;
            string group=entry.Round+(entry.FromQualifying?"（未进决赛，采用预赛成绩）":"");
            if(women is bool female)
            {
                var person=female?entry.Woman:entry.Man;
                rows.Add(new(person,group,"",[entry.Position,entry.Unit,AthleteLabel(person),
                    results?ScoreDisplay.Team(female?leg.Woman:leg.Man):""]));
            }
            else
            {
                List<string> values=[ranking?entry.Rank:entry.Position,entry.Unit,AthleteLabel(entry.Man),AthleteLabel(entry.Woman)];
                if(results)values.AddRange([ScoreDisplay.Team(leg.Man),ScoreDisplay.Team(leg.Woman),ScoreDisplay.Team(leg.Total)]);
                else values.Add("");
                rows.Add(new(entry.Man,group,"",values.ToArray(),entry.Woman));
            }
        }
        string en=results?"MIXED TEAM RESULTS":"MIXED TEAM START LIST";
        if(women is bool single)
            Table(division,title,en,["出发位","单位",single?"女子运动员":"男子运动员",results?"成绩 / 状态":"备注"],[10,36,31,23],rows,"mixed");
        else
        {
            string[] fields=[ranking?"名次":"出发位","单位","男子运动员","女子运动员"];
            Table(division,title,en,results?[..fields,"男子成绩","女子成绩","累计成绩"]:[..fields,"备注"],
                results?[8,22,18,18,11,11,12]:[9,30,23,23,15],rows,"mixed paired");
        }
    }

    public record Qualifier(Athlete Person,string Group,string Rank,string First,string Second,string Best,string Gap,string Tie="");
    public void Qualification(string name,string title,bool two,IEnumerable<Qualifier> source)
    {
        var rows=new List<Line>();
        foreach(var r in source)
        {
            var a=r.Person;
            List<string> values=[r.Rank,a.Bib,a.Name,a.Team,a.BirthYear?.ToString()??""];
            if(two)values.AddRange([Time(r.First),Time(r.Second)]);
            values.AddRange([Time(r.Best),r.Gap]);
            if(!two)values.Add(r.Tie);
            rows.Add(new(a,r.Group,"",values.ToArray()));
        }
        string[] common=["排名","号码","姓名","单位","出生年"];
        Table(name,title,"RESULTS QUALIFICATION",
            two?[..common,"第一轮","第二轮","最佳","差距"]:[..common,"资格用时","差距","并列"],
            two?[6,7,20,20,8,10,10,10,9]:[6,7,26,25,8,12,10,6],rows);
    }

    private static string Stage(Match m)=>m.Size switch
    {
        4=>m.IsSmallFinal?"小决赛　Small Final":"大决赛　Big Final",
        8=>"半决赛　Semifinals",16=>"四分之一决赛　Quarterfinals",32=>"八分之一决赛　1/8 Finals",_=>"资格淘汰轮　QHR"
    };

    public void Final(Division d,QualificationPlace[] qualifying,IEnumerable<RaceRun> runs,IReadOnlyDictionary<string,Athlete> people)
    {
        bool sx=info.SkiCross && !info.SnowboardCross;
        var ranks=qualifying.ToDictionary(p=>p.Run.Athlete.Id);
        var rows=new List<Line>();
        foreach(var p in d.Standings(qualifying,runs))
        {
            var a=people[p.AthleteId];
            var q=ranks.GetValueOrDefault(a.Id);
            var path=d.Matches.Where(m=>m.Order.Contains(a.Id)).ToArray();
            var last=path.LastOrDefault();
            string group=last==null?q==null?"无有效成绩":"未晋级　Qualification":Stage(last);
            string sub=!sx && last is {Size:>4}?$"组内第 {Array.IndexOf(last.Order,a.Id)+1} 名":"";
            string rank=p.Rank==null?p.Basis.Split('·').Last().Trim():p.Label;
            List<string> values=[rank,a.Bib,a.Name,a.Team,a.BirthYear?.ToString()??""];
            if(sx)
            {
                string Route(Match m)
                {
                    string tag=m.Size switch{32=>"EF",16=>"QF",8=>"SF",4=>m.IsSmallFinal?"小":"大",_=>"QHR"};
                    return $"{tag}{(m.Size==4?"":m.Number.ToString())}-{Array.IndexOf(m.Order,a.Id)+1}";
                }
                values.Add(string.Join(" / ",path.Select(Route)));
                values.Add(last?.Size==4 || q==null?"":Time(QualificationPlace.Display(q.Run)));
                values.Add(p.Tied?"*":"");
            }
            else values.Add(last?.Size==4?"":q?.Rank.ToString()??"");
            values.Add("");
            rows.Add(new(a,group,sub,values.ToArray()));
        }
        string[] common=["名次","号码","姓名","单位","出生年"];
        Table(d.Name,"最终成绩","RESULTS",sx?[..common,"晋级路径","资格用时","并列","积分"]:[..common,"资格赛名次","积分"],
            sx?[6,6,19,18,7,24,10,5,5]:[7,8,28,26,9,13,9],rows);
    }
}
