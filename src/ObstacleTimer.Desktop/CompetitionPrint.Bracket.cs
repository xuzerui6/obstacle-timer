using System.Text;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public sealed partial class CompetitionPrint
{
    public void Bracket(Division d,QualificationPlace[] qualifying,IEnumerable<RaceRun> runs,IReadOnlyDictionary<string,Athlete> people)
    {
        if(d.Matches.Count==0)return;
        var ranks=qualifying.ToDictionary(p=>p.Run.Athlete.Id,p=>p.Rank);
        int format=d.Matches[0].Size;
        int size=Division.MainSize(format);
        bool qhr=Division.UsesQhr(format);
        int columns=(size switch{32=>4,16=>3,_=>2})+(qhr && size>4?1:0);
        int width=1200/columns,box=width-26;
        const int height=1260;
        var svg=new StringBuilder("<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 1200 1470' style='width:100%;height:224mm;font:17px Arial,Microsoft YaHei'>");
        void Text(int x,int y,string text,int max,bool bold=false)
        {
            int length=text.Sum(c=>c>127?17:10);
            string fit=length>max?$" textLength='{max}' lengthAdjust='spacingAndGlyphs'":"";
            svg.Append($"<text x='{x}' y='{y}'{fit} font-weight='{(bold?700:400)}'>{H(text)}</text>");
        }
        void Line(int x,int y,int right,int bottom)=>svg.Append($"<path d='M{x} {y} H{x+12} V{bottom} H{right}' fill='none' stroke='#111' stroke-width='1.6'/>");
        void Card(int col,int center,string title,Match? match,string[]? direct=null)
        {
            int x=col*width+3,y=center-52;
            Text(x,y-8,title,box-36,true);
            Text(x+box-29,y-8,"名次",29);
            svg.Append($"<rect x='{x}' y='{y}' width='{box}' height='104' fill='white' stroke='black' stroke-width='1.6'/>");
            var ids=direct??match?.Ids??[];
            for(int i=0;i<ids.Length;i++)
            {
                string id=ids[i];
                var a=people[id];
                int baseline=y+21+i*25;
                string number=ranks.GetValueOrDefault(id) is >0?ranks[id].ToString():"";
                if(direct!=null) Text(x+5,baseline,number,40,true);
                else
                {
                    string ink=i==3?"#102E50":"white";
                    svg.Append($"<rect x='{x+6}' y='{baseline-17}' width='40' height='21' rx='3' fill='{BracketWindow.VestColors[i]}'/>");
                    svg.Append($"<text x='{x+26}' y='{baseline}' text-anchor='middle' font-weight='700' fill='{ink}'>{number}</text>");
                }
                Text(x+57,baseline,a.Name,box*46/100,true);
                Text(x+60+box*46/100,baseline,a.Team,box-(60+box*46/100)-44);
                int pos=match==null?-1:Array.IndexOf(match.Order,id);
                if(pos>=0)
                {
                    var r=runs.FirstOrDefault(r=>r.HeatId==match!.HeatId && r.Athlete.Id==id);
                    Text(x+box-37,baseline,r is {Placement:null,IsTerminal:true}?r.State.ToString().ToUpperInvariant():match!.Place(pos+1).ToString(),34);
                }
            }
        }
        if(qhr && size==4)
        {
            Card(0,360,"资格赛直通",null,d.Seeds.Take(2).ToArray());
            Card(0,800,"QHR 资格淘汰轮",d.Matches[0]);
            foreach(int y in new[]{360,800})Line(3+box,y,width+3,580);
            Card(1,580,"决赛",d.Matches.FirstOrDefault(m=>m.Size==4));
        }
        else
        {
            if(qhr)
            {
                Text(3,22,"QHR · 前 "+Division.Direct(format)+" 名直通",box,true);
                foreach(var m in d.Matches.Where(m=>m.Size==format))
                    Card(0,56+height*(2*m.Number-1)/(2*Division.QhrGroups(format)),m.Label,m);
            }
            for(int level=qhr?1:0,n=size;n>=4;n/=2,level++)
            {
                int count=n/4;
                int x=level*width+3;
                string title=n switch{32=>"八分之一决赛",16=>"四分之一决赛",8=>"半决赛",_=>"决赛"};
                Text(x,22,title,box,true);
                var matches=d.Matches.Where(m=>m.Size==n).ToArray();
                bool split=n==4 && size>=8 && d.SmallFinal;
                for(int i=0;i<(split?2:count);i++)
                {
                    int center=56+height*(2*i+1)/(count*2);
                    if(split)center=56+height/2+(i==0?-115:115);
                    string label=n==4?split?i==0?"小决赛":"大决赛":"决赛":$"第 {i+1} 组";
                    Card(level,center,label,matches.ElementAtOrDefault(i));
                    if(n>4)
                    {
                        int next=56+height*(2*(i/2)+1)/count;
                        if(n==8 && d.SmallFinal)next+=115;
                        Line(x+box,center,x+width,next);
                    }
                }
            }
        }
        int left=(columns-1)*width+3;
        Text(left,985,"最终排名　Final Standings",box,true);
        int offset=0;
        foreach(var p in d.Standings(qualifying,runs).Take(8))
        {
            var a=people[p.AthleteId];
            int y=1020+offset++*29;
            Text(left,y,p.Label,40);
            Text(left+44,y,a.Name,box/2);
            Text(left+50+box/2,y,a.Team,box/2-54);
        }
        Text(3,1380,"色块数字为资格赛名次，颜色表示背心，右侧为本组名次。"+(d.SmallFinal && size>=8?"小决赛显示总名次。":""),1180);
        Text(3,1420,"技术代表签字　____________________",600);
        svg.Append("</svg>");
        Append(d.Name,"晋级对阵图","BRACKETS",d.Seeds.Select(id=>people[id]),[svg.ToString()]);
    }
}
