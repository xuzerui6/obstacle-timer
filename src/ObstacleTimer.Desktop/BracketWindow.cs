using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public partial class MainWindow
{
    private BracketWindow? bracket;

    private void OpenBracket(object sender, RoutedEventArgs args)
    {
        if (bracket == null)
        {
            bracket = new BracketWindow { Owner = this };
            bracket.PrintReport=kind=>
            {
                var selected=flights.FirstOrDefault(d=>d.Name==bracket.DivisionPicker.SelectedItem as string)??Flight;
                if(selected==null || selected.Matches.Count==0)return false;
                ShowCompetitionReport(kind,[selected],bracket);
                return true;
            };
            bracket.DivisionPicker.SelectionChanged+=(_,_)=>UpdateBracket();
            bracket.Closed += (_, _) => bracket = null;
            UpdateBracket();
            bracket.Show();
        }
        else
        {
            UpdateBracket();
            if (bracket.WindowState == WindowState.Minimized) bracket.WindowState = WindowState.Normal;
            bracket.Activate();
        }
    }

    private void UpdateBracket()
    {
        if (bracket == null) return;
        var picker=bracket.DivisionPicker;
        var choices=new[]{"跟随当前小项"}.Concat(flights.Select(d=>d.Name)).ToArray();
        if(!picker.Items.Cast<string>().SequenceEqual(choices))
        {
            var old=picker.SelectedItem as string;
            picker.ItemsSource=choices;
            picker.SelectedIndex=Math.Max(0,Array.IndexOf(choices,old));
        }
        var selected=flights.FirstOrDefault(d=>d.Name==picker.SelectedItem as string)??Flight;
        bracket.Display(CurrentCompetitionLabel.Text, selected ?? new Division { Name = "签表预览", Quota = quota, SmallFinal = smallFinal },
            picks.Select(p => p.Athlete), runs, selected is {} d && d.Seeds.Length>0 ? Table(d) : [], selected is {} flight ? FieldCount(flight) : quota);
    }
}

public sealed class BracketWindow : Window
{
    private const double Card = 284, Gap = 34, Step = 142, Head = 94, Pad = 18;
    private const string Navy = "#102E50", Blue = "#075BB7", Green = "#006849", Muted = "#475F78";
    internal static readonly string[] VestColors = ["#DA3546","#159568","#2863D4","#E2AC0B"];
    private static readonly string[] Vests = ["红","绿","蓝","黄"];
    private readonly Canvas chart = new()
    {
        Background = Brushes.White, HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Top
    };
    private readonly ScrollViewer scroll = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };
    private readonly TextBlock percent = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8,0,8,0) };
    private readonly TextBlock status = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly ScaleTransform scale = new();
    internal ComboBox DivisionPicker { get; } = new(){Width=160,Margin=new Thickness(0,2,10,2),ToolTip="按组别、性别查看对阵，不切换计时组"};
    private readonly Button fullResults;
    private readonly Button locate;
    private Point activeCenter;
    private readonly DataGrid standingsGrid = new()
    {
        AutoGenerateColumns=true, Background=Brushes.White, RowBackground=Brushes.White, Foreground=Brush(Navy),
        HorizontalGridLinesBrush=Brush("#E2EAF2"), IsReadOnly=true, CanUserSortColumns=false, CanUserReorderColumns=false,
        HeadersVisibility=DataGridHeadersVisibility.Column, GridLinesVisibility=DataGridGridLinesVisibility.Horizontal,
        AlternatingRowBackground=Brush("#F5F8FC"), RowHeight=34, ColumnHeaderHeight=36,
        ColumnWidth=new DataGridLength(1,DataGridLengthUnitType.Star), MinColumnWidth=105,
        FontSize=14, Margin=new Thickness(14)
    };
    private string? signature;
    private string? divisionName;
    private bool fitWidth = true;
    private bool fitAll;

    public BracketWindow()
    {
        Title = "PK 晋级对阵树";
        Width = Math.Min(1400,SystemParameters.WorkArea.Width);
        Height = Math.Min(940,SystemParameters.WorkArea.Height);
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Brush("#EEF3F8");
        Foreground = Brush(Navy);
        FontFamily = new FontFamily("Microsoft YaHei UI");
        UseLayoutRounding = true;
        var root = new DockPanel();
        var tools = new WrapPanel { Margin = new Thickness(12,8,12,8) };
        DockPanel.SetDock(tools,Dock.Top);
        root.Children.Add(tools);
        Button Tool(string label, Action action)
        {
            var button = new Button { Content = label, Padding = new Thickness(12,6,12,6),
                Margin = new Thickness(0,2,6,2), Background = Brushes.White, Foreground = Brush(Navy),
                BorderBrush = Brush("#CBDAE8"), BorderThickness = new Thickness(1) };
            button.Click += (_,_) => action();
            tools.Children.Add(button);
            return button;
        }
        tools.Children.Add(DivisionPicker);
        locate=Tool("定位当前组", () =>
        {
            scroll.ScrollToHorizontalOffset(activeCenter.X*scale.ScaleX-scroll.ViewportWidth/2);
            scroll.ScrollToVerticalOffset(activeCenter.Y*scale.ScaleY-scroll.ViewportHeight/2);
        });
        locate.Visibility=Visibility.Collapsed;
        Tool("适应宽度", () => Fit(false));
        Tool("查看全图", () => Fit(true));
        Tool("－", () => Zoom(scale.ScaleX / 1.15));
        tools.Children.Add(percent);
        Tool("＋", () => Zoom(scale.ScaleX * 1.15));
        standingsGrid.AutoGeneratingColumn += (_,e) =>
        {
            if (e.PropertyName=="排名依据") e.Column.Width=new DataGridLength(2,DataGridLengthUnitType.Star);
            if (e.PropertyName=="姓名") e.Column.Width=new DataGridLength(1.6,DataGridLengthUnitType.Star);
        };
        fullResults=Tool("完整排名", () =>
        {
            var dialog = new Window { Owner=this, Title=divisionName+" · 最终排名", Content=standingsGrid,
                Width=Math.Min(1120,SystemParameters.WorkArea.Width), Height=Math.Min(800,SystemParameters.WorkArea.Height),
                WindowStartupLocation=WindowStartupLocation.CenterOwner, Background=Brush("#EEF3F8") };
            dialog.KeyDown += (_,e) => { if (e.Key==Key.Escape) dialog.Close(); };
            dialog.Closed += (_,_) => dialog.Content=null;
            dialog.ShowDialog();
        });
        fullResults.IsEnabled=false;
        Tool("打印 / PDF", Print);
        Tool("打印最终成绩",()=>PrintReport?.Invoke(4));
        Tool("关闭", Close);
        status.Margin = new Thickness(10,0,0,0);
        tools.Children.Add(status);
        chart.LayoutTransform = scale;
        scroll.Content = chart;
        root.Children.Add(scroll);
        Content = root;
        scroll.SizeChanged += (_,_) => ResizeChart();
        KeyDown += (_,e) => { if (e.Key == Key.Escape) Close(); };
    }

    private void Fit(bool all)
    {
        fitWidth = true;
        fitAll = all;
        ResizeChart();
        if (all) scroll.ScrollToHome();
    }

    private void ResizeChart()
    {
        if (!fitWidth || scroll.ActualWidth < 32 || double.IsNaN(chart.Width)) return;
        double factor = (scroll.ActualWidth - 22) / chart.Width;
        if (fitAll) factor = Math.Min(factor, (scroll.ActualHeight - 8) / chart.Height);
        Zoom(factor, true);
    }

    private void Zoom(double factor, bool fit = false)
    {
        fitWidth = fit;
        scale.ScaleX = scale.ScaleY = Math.Clamp(factor,0.15,2.5);
        percent.Text = scale.ScaleX.ToString("P0");
    }

    internal Func<int,bool>? PrintReport {get;set;}
    private void Print()
    {
        if(PrintReport?.Invoke(3)==true)return;
        var dialog = new PrintDialog();
        if (dialog.ShowDialog() != true) return;
        try
        {
            double factor = Math.Min(dialog.PrintableAreaWidth / chart.Width,dialog.PrintableAreaHeight / chart.Height);
            var page = new DrawingVisual();
            using (var dc = page.RenderOpen())
                dc.DrawRectangle(new VisualBrush(chart),null,new Rect(0,0,chart.Width*factor,chart.Height*factor));
            dialog.PrintVisual(page, Title);
        }
        catch (Exception error) { MessageBox.Show(this,error.Message,"打印未完成"); }
    }

    private static SolidColorBrush Brush(string hex) => (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;

    private void Put(UIElement element, double x, double y)
    {
        Canvas.SetLeft(element,x);
        Canvas.SetTop(element,y);
        chart.Children.Add(element);
    }

    private void Box(double x,double y,double w,double h,string fill,string? line = null,double radius = 0)
    {
        Put(new Rectangle { Width=w,Height=h,Fill=Brush(fill),RadiusX=radius,RadiusY=radius,
            Stroke=line == null ? null : Brush(line), StrokeThickness=1 },x,y);
    }

    private void Label(string value,double x,double y,double width,string color = Navy,bool bold = false,double size = 13)
    {
        // The tree uses fixed-height rows. Override the application-wide Wrap
        // style for screen and print, retaining the whole value on hover.
        Put(new TextBlock { Text=value.ReplaceLineEndings(" "),Width=width,FontSize=size,Foreground=Brush(color),
            TextWrapping=TextWrapping.NoWrap,MaxHeight=size*1.45,
            FontWeight=bold ? FontWeights.SemiBold : FontWeights.Normal, ToolTip=value,
            TextTrimming=TextTrimming.CharacterEllipsis },x,y);
    }

    private void VestRank(double x,double y,int vest,string number,Athlete? athlete)
    {
        Box(x,y,36,20,VestColors[vest],null,3);
        string hint=Vests[vest]+"色背心";
        if(number.Length>0) hint+=$" · 资格赛第{number}名";
        if(athlete!=null) hint+=$" · 号码布 {athlete.Bib}";
        Put(new TextBlock { Text=number,Width=36,Height=20,TextAlignment=TextAlignment.Center,
            TextWrapping=TextWrapping.NoWrap,FontSize=13,FontWeight=FontWeights.Bold,
            Foreground=Brush(vest==3?Navy:"#FFFFFF"),ToolTip=hint },x,y);
    }

    private void DrawQhr(string competition, Division d, int count, Dictionary<string,Athlete> people,
        FinalPlace[] standings, ILookup<(string?,string),RaceRun> results, Func<string,string> rankNumber)
    {
        var qhr=d.Matches.FirstOrDefault();
        var final=d.Matches.ElementAtOrDefault(1);
        Title=$"{d.Name} · {count} 人 PK 晋级对阵树";
        status.Text=qhr==null?"签表预览":$"已完成 {d.Matches.Count(m=>m.Order.Length>0)} / 2 场";
        chart.Children.Clear();
        chart.Width=Pad*2+3*Card+2*Gap;
        chart.Height=410;
        Label(competition+"　"+Title,Pad,12,chart.Width-2*Pad,Navy,true,19);
        Label($"色块数字为资格赛名次。前两名直通决赛，其余 {count-2} 人争夺两个席位。决赛排前四，QHR 其余完赛选手按过线顺序排名。",Pad,46,chart.Width-2*Pad,Muted);
        double x1=Pad,x2=Pad+Card+Gap,x3=x2+Card+Gap;
        void Link(double x,double y,double end,bool done)
        {
            double mid=x+Card+Gap/2;
            Put(new Polyline { Stroke=Brush(done?Green:"#A9B9CF"),StrokeThickness=2,
                Points=new PointCollection{new(x+Card,y),new(mid,y),new(mid,end),new(x+Card+Gap,end)} },0,0);
        }
        Link(x1,131,189,true);
        Link(x1,286,267,final!=null);
        Link(x2,228,228,standings.Length>0);
        void Panel(double x,double top,string heading,int rows,bool current=false)
        {
            Box(x,top,Card,46+rows*30,"#F4F7FC",current?Blue:"#CAD5E5",6);
            Box(x,top,Card,33,current?Blue:Navy,null,5);
            Label(heading+(current?"　· 当前组":""),x+10,top+6,Card-18,"#FFFFFF",true,14);
        }
        void Person(double x,double y,string? id,string hint,string mark,bool advance,int vest=-1,int? projected=null)
        {
            Box(x+2,y,Card-4,28,advance?"#E0F5EC":"#FFFFFF");
            if(vest>=0)
                VestRank(x+6,y+4,vest,id==null?projected?.ToString()??"":rankNumber(id),id==null?null:people[id]);
            if(id==null){Label(hint,x+(vest>=0?50:22),y+4,220,Muted);return;}
            var a=people[id];
            string rank=rankNumber(id);
            string prefix=vest<0 && rank.Length>0 ? $"第{rank}名　" : "";
            Label(prefix+a.Name,x+(vest>=0?50:22),y+4,vest>=0?103:132,advance?Green:Navy,true);
            Label(a.Team,x+156,y+4,74,Muted,false,12);
            Label(mark,x+232,y+4,50,advance?Green:Blue,true);
        }
        Panel(x1,78,"资格赛前两名 · 直通决赛",2);
        for(int i=0;i<2;i++)
            Person(x1,117+i*30,d.Seeds.ElementAtOrDefault(i),$"资格赛第 {i+1} 名","直通",true);
        void Race(double x,double top,Match? match,bool deciding)
        {
            int n=deciding?4:count-2;
            bool done=match?.Order.Length>0;
            Panel(x,top,deciding?"最终决赛 · 第 1–4 名":$"QHR 资格淘汰轮 · {n} 进 2",n,match!=null && d.Next==match);
            for(int i=0;i<n;i++)
            {
                string? id=match!=null?(done?match.Order:match.Ids)[i]:deciding && i<2?d.Seeds.ElementAtOrDefault(i):null;
                string hint=deciding?(i<2?$"资格赛第 {i+1} 名":$"QHR 晋级席位 {i-1}"):$"资格赛第 {i+3} 名";
                var run=id==null?null:results[(match?.HeatId,id)].FirstOrDefault();
                string mark=!done?"":run?.State switch {
                    RunState.Dns=>"DNS",RunState.Dnf=>"DNF",RunState.Dsq=>"DSQ",_=>$"第{i+1}名"};
                Person(x,top+39+i*30,id,hint,mark,done && !deciding && i<2,
                    match==null?i:Array.IndexOf(match.Ids,id),deciding?(i<2?i+1:null):i+3);
            }
        }
        Race(x1,204,qhr,false);
        Race(x2,145,final,true);
        Panel(x3,228-(46+count*30)/2,"最终排名",count);
        for(int i=0;i<count;i++)
        {
            var row=standings.ElementAtOrDefault(i);
            Person(x3,267-(46+count*30)/2+i*30,row?.AthleteId,$"第 {i+1} 名 · 待确认",
                row?.Rank is int rank?$"第{rank}名":"待核",i==0 && row?.Rank==1);
        }
        ResizeChart();
    }

    public void Display(string competition,Division d,IEnumerable<Athlete> roster,IEnumerable<RaceRun> runs, QualificationPlace[]? qualification = null,int? previewCount=null)
    {
        var nextSignature = JsonSerializer.Serialize(new { competition,previewCount,d.Name,d.Quota,d.SmallFinal,d.Seeds,d.Matches,
            athletes=roster.Select(a=>new {a.Id,a.Name,a.Team,a.Bib}),
            results=runs.Where(r=>r.HeatId!=null).Select(r=>new {r.HeatId,r.Athlete.Id,r.State,r.Placement}),
            ranks=qualification?.Select(p=>new {p.Run.Athlete.Id,p.Rank}) });
        if (signature == nextSignature) return;
        signature = nextSignature;
        locate.Visibility=Visibility.Collapsed;
        if (divisionName != d.Name) scroll.ScrollToHome();
        divisionName = d.Name;
        var people = roster.ToDictionary(a=>a.Id);
        var results = runs.Where(r=>r.HeatId!=null).ToLookup(r=>(r.HeatId,r.Athlete.Id));
        var standings = d.Standings(qualification ?? [],runs);
        fullResults.IsEnabled=standings.Length>0;
        fullResults.ToolTip=fullResults.IsEnabled ? "查看本小项所有选手的名次和排名依据" : "最终决赛确认后生成";
        var ranks = qualification?.ToDictionary(p=>p.Run.Athlete.Id,p=>p.Rank);
        string RankNumber(string id) => ranks?.GetValueOrDefault(id) is >0 ? ranks[id].ToString() : "";
        string QualificationRank(string id) => ranks?.GetValueOrDefault(id) is >0 ? $"第{ranks[id]}名" : "—";
        standingsGrid.ItemsSource=standings.Select(p=>
        {
            var a=people[p.AthleteId];
            int seed=Array.IndexOf(d.Seeds,a.Id);
            return new { 总名次=p.Label, 号码=a.Bib, 姓名=a.Name, 单位=a.Team,
                资格赛名次=ranks?.GetValueOrDefault(a.Id) is >0 ? ranks[a.Id].ToString() : "—",
                晋级种子=seed>=0 ? (seed+1).ToString() : "—", 排名依据=p.Basis };
        }).ToArray();
        int count=d.Seeds.Length>0?d.Seeds.Length:previewCount??d.Quota;
        int format=d.Format(count);
        if(format==0)
        {
            chart.Children.Clear();
            chart.Width=620;chart.Height=130;
            Title=d.Name+" · 待裁定";
            status.Text="未生成对阵";
            Label(Title,Pad,20,580,Navy,true,18);
            Label(Division.Describe(0,count),Pad,65,580,Muted);
            ResizeChart();
            return;
        }
        if(format is 5 or 6)
        {
            DrawQhr(competition,d,format,people,standings,results,RankNumber);
            return;
        }
        int draw=format;
        int entrants=Math.Min(draw,count);
        int extra=Division.QhrGroups(draw);
        format=Division.MainSize(draw);
        int shift=extra>0?1:0;
        bool smallFinal=d.SmallFinal && format>=8;
        var template = Division.Bracket(format);
        int rounds = format switch {32=>4,16=>3,8=>2,_=>1};
        int total = extra + format / 2 - (smallFinal ? 0 : 1);
        bool preview = d.Seeds.Length == 0;
        int completed = d.Matches.Count(m=>m.Order.Length>0);
        var active=d.Next;
        status.Text = preview ? "资格赛排名预览" : active==null ? "本组别已完赛" : $"{active.Label}　已完成 {completed}/{total} 场";
        if(active!=null) locate.Visibility=Visibility.Visible;
        Title = $"{d.Name} · {entrants} 人 PK 晋级对阵树";
        chart.Children.Clear();
        chart.Width = Pad*2 + (shift+rounds+(format<=8?1:0))*(Card+Gap)-Gap;
        double middle = Head + template.Length*Step/2;
        double finalGap = smallFinal ? (format==8 ? Step/2 : 81) : 0;
        double summaryTop = format<=8?Head:middle + finalGap + 81;
        bool hasFinalResults = standings.Length>0 || d.Matches.Any(m=>m.Size==4 && m.Order.Length>0);
        int summaryRows = hasFinalResults ? Math.Min(8,standings.Length>0?standings.Length:entrants) : 1;
        chart.Height = Math.Max(Head + template.Length*Step + 12, summaryTop + 44 + 26*summaryRows);
        Label(competition+"　"+Title,Pad,9,chart.Width-2*Pad,Navy,true,19);
        Label(preview ? "按资格赛名次预排" : "色块数字为资格赛名次",Pad,40,chart.Width-2*Pad,Muted);
        if(format>=8 && !preview)
        {
            Label("● 当前组",chart.Width-Pad-256,40,80,Blue,true);
            Label(smallFinal?"● 晋级 / 大决赛":"● 晋级",chart.Width-Pad-179,40,108,Green,true);
            if(smallFinal) Label("● 小决赛",chart.Width-Pad-68,40,68,"#914700",true);
        }
        double Center(int level,int index) => Head + ((index+0.5)*(1<<level))*Step;
        Match? Find(int size,int index) => d.Matches.FirstOrDefault(m=>m.Size==size && m.Number==index+1);
        if(extra>0)
        {
            Box(Pad,65,Card,28,active?.Size==draw?Blue:Navy,null,4);
            Label($"QHR · 前 {Division.Direct(draw)} 名直通 · 各组取 2 人",Pad+9,69,Card-10,"#FFFFFF",true,14);
            var groups=Division.FirstRound(draw);
            for(int i=0;i<extra;i++)
            {
                var heat=Find(draw,i);
                bool current=heat!=null && heat==active, done=heat?.Order.Length>0;
                double center=Head+(i+0.5)*template.Length*Step/extra,top=center-63;
                if(current) activeCenter=new Point(Pad+Card/2,center);
                Box(Pad,top,Card,126,current?Blue:"#F5F8FC",current?Blue:"#CBDAE8",6);
                Label($"第 {i+1} 组    {(done?"已确认":current?"当前组":preview?"预排":"待比赛")}",
                    Pad+10,top+4,Card-12,current?"#FFFFFF":done?Green:Navy,true);
                for(int row=0;row<groups[i].Length;row++)
                {
                    int seed=groups[i][row];
                    var id=heat==null?null:(done?heat.Order:heat.Ids)[row];
                    var person=id==null?null:people[id];
                    double y=top+27+24*row;
                    Box(Pad+2,y,Card-4,23,done && row<2?"#E0F5EC":"#FFFFFF");
                    VestRank(Pad+6,y+1,id==null?row:Array.IndexOf(heat!.Ids,id),id==null?seed.ToString():RankNumber(id),person);
                    Label(person?.Name??$"第 {seed} 名",Pad+50,y+2,102,Navy,true);
                    Label(person?.Team??"",Pad+155,y+2,84,Muted,false,12);
                    var run=id==null?null:results[(heat?.HeatId,id)].FirstOrDefault();
                    if(done) Label(run is {Placement:null,IsTerminal:true}?run.State.ToString().ToUpperInvariant():(row+1).ToString(),
                        Pad+245,y+2,38,Green,true,12);
                }
            }
        }
        for (int level=0;level<rounds;level++)
        {
            int size = format >> level;
            double x = Pad + (level+shift)*(Card+Gap);
            string heading = size switch {32=>"1/8 决赛",16=>"1/4 决赛",8=>"半决赛",_=>"最终决赛"};
            bool twoFinals = size == 4 && smallFinal;
            int heats=twoFinals?2:size/4;
            int confirmed=d.Matches.Count(m=>m.Size==size && m.Order.Length>0);
            bool live=active?.Size==size;
            Box(x,65,Card,28,live?Blue:Navy,null,4);
            Label(twoFinals?"决赛":heading,x+10,69,110,"#FFFFFF",true,14);
            string progress=live?"当前轮":confirmed==heats?"已结束":preview?"预排":"待比赛";
            Label($"{progress}    {confirmed} / {heats}",x+Card-108,70,104,"#FFFFFF",true,12);
            for (int i=0;i<heats;i++)
            {
                var match = Find(size,i);
                bool done = match?.Order.Length>0;
                bool current = match!=null && match==active;
                bool small = twoFinals && i==0;
                const string bronze = "#914700";
                double center = twoFinals ? middle + (small ? finalGap : -finalGap) : Center(level,i);
                if (size==8 && smallFinal)
                {
                    foreach (bool lowerPair in new[] { true, false })
                    {
                        double mid = x+Card+(lowerPair ? 10 : Gap-10);
                        double start = center + (lowerPair ? 37 : -11);
                        double end = middle + (lowerPair ? finalGap : -finalGap) + (i==0 ? -9 : 9);
                        Put(new Polyline { Stroke=Brush(lowerPair?bronze:Green),StrokeThickness=2,Opacity=done?1:0.35,
                            Points = new PointCollection { new(x+Card,start),new(mid,start),new(mid,end),new(x+Card+Gap,end) } },0,0);
                    }
                }
                else if (size>4)
                {
                    double mid = x+Card+Gap/2, target = Center(level+1,i/2);
                    Put(new Polyline { Stroke=Brush(done?Green:"#A9B9CF"),StrokeThickness=done?2:1.5,
                        Points = new PointCollection { new(x+Card,center),new(mid,center),new(mid,target),new(x+Card+Gap,target) } },0,0);
                }
                double top = center-63;
                if(current) activeCenter=new Point(x+Card/2,center);
                Box(x,top,Card,126,current?Blue:"#F5F8FC",current?Blue:"#CBDAE8",6);
                Label(twoFinals?(small?"小决赛":"大决赛"):size==4?"决赛":$"第 {i+1} 组",x+10,top+4,66,current?"#FFFFFF":Navy,true);
                Label(done?"已确认":current?"当前组":match!=null?"待比赛":"待晋级",x+83,top+4,110,
                    done?Green:current?"#FFFFFF":Muted,true);
                if (twoFinals) Label(small?$"第 5–{Math.Min(8,entrants)} 名":"第 1–4 名",x+160,top+4,80,current?"#FFFFFF":small?bronze:Green,true,12);
                Label(size==4?"总名次":"名次",x+236,top+4,46,current?"#FFFFFF":Muted,false,12);
                for (int row=0;row<4;row++)
                {
                    double y = top+27+24*row;
                    string? id = null;
                    string placeholder = "";
                    int vest = row;
                    bool vacant=match!=null?row>=match.Ids.Length:
                        level==0?template[i][row]>entrants:
                        small && level==1 && template[row/2][2+row%2]>entrants;
                    if(vacant)
                    {
                        Box(x+2,y,Card-4,23,"#F5F8FC");
                        Label("空位",x+48,y+2,180,Muted);
                        continue;
                    }
                    if (match!=null)
                    {
                        id = (done?match.Order:match.Ids)[row];
                        vest = Array.IndexOf(match.Ids,id);
                    }
                    else if (level==0)
                    {
                        int slot=template[i][row];
                        if(extra>0 && slot>Division.Direct(draw)) placeholder=$"QHR 回填第 {slot} 席";
                        else { id=d.Seeds.ElementAtOrDefault(slot-1); placeholder=$"资格赛第 {slot} 名"; }
                    }
                    else
                    {
                        int feeder = (twoFinals ? 0 : i*2)+row/2;
                        int sourceRow = row%2 + (small ? 2 : 0);
                        var source = Find(size*2,feeder);
                        if (source?.Order.Length>sourceRow) id = source.Order[sourceRow];
                        else placeholder = $"上轮第 {feeder+1} 组 · 第 {sourceRow+1} 名";
                    }
                    bool advanced = done && size>4 && row<2;
                    bool consolation = done && size==8 && smallFinal && row>=2;
                    Box(x+2,y,Card-4,23,advanced?"#E0F5EC":consolation?"#FFF0DA":"#FFFFFF");
                    if (match!=null || level==0 && (extra==0 || template[i][row]<=Division.Direct(draw)))
                        VestRank(x+6,y+1,vest,id==null?template[i][row].ToString():RankNumber(id),id==null?null:people[id]);
                    else if(id!=null)
                        Label(RankNumber(id),x+16,y+2,30,Muted,true);
                    if (id==null) { Label(placeholder,x+50,y+2,218,Muted); continue; }
                    var a = people[id];
                    string ink = advanced?Green:consolation?bronze:Navy;
                    Label(a.Name,x+50,y+2,102,ink,true);
                    Label(a.Team,x+155,y+2,84,Muted,false,12);
                    var result = results[(match?.HeatId,id)].FirstOrDefault();
                    string place = result?.State switch
                    {
                        RunState.Dsq=>"DSQ", RunState.Dns=>"DNS", RunState.Dnf=>"DNF",
                        _=>done?match!.Place(row+1).ToString():""
                    };
                    Label(place,x+245,y+2,38,ink,true,12);
                }
            }
        }
        double left = chart.Width-Pad-Card+8;
        if(format<=8)
        {
            Box(left-8,65,Card,28,Navy,null,4);
            Label("最终排名",left,69,Card-16,"#FFFFFF",true,14);
            summaryTop-=23;
        }
        else Label("最终排名",left,summaryTop,Card-16,Navy,true,16);
        if(!hasFinalResults) Label("待决赛确认",left,summaryTop+30,Card-16,Muted);
        for (int place=1;hasFinalResults && place<=summaryRows;place++)
        {
            double y = summaryTop+30+(place-1)*26;
            if (standings.Length>0)
            {
                var entry=standings[place-1];
                var person=people[entry.AthleteId];
                Label($"{entry.Label}　{QualificationRank(person.Id)}　{person.Name}　{person.Team}",left,y,Card-16,place==1?Blue:Navy,true,14);
                continue;
            }
            var final = d.Matches.FirstOrDefault(m=>m.Size==4 && m.IsSmallFinal==(place>4));
            if (final==null || final.Order.Length<=(place-1)%4)
            {
                Label($"{place}　待决赛确认",left,y,Card-16,Muted);
                continue;
            }
            var a = people[final.Order[(place-1)%4]];
            var r = results[(final.HeatId,a.Id)].FirstOrDefault();
            if (r!=null && r.Placement==null)
            {
                Label($"{place}　—",left,y,Card-16,Muted);
                continue;
            }
            Label($"{place}　{QualificationRank(a.Id)}　{a.Name}　{a.Team}",left,y,Card-16,place==1?Blue:Navy,true,14);
        }
        ResizeChart();
    }
}
