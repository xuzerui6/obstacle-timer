using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Windows.Markup;
using System.Xml.Linq;
using ObstacleTimer.Core;
using ObstacleTimer.Desktop;

internal static class Program
{
    private static void BracketChecks(string output)
    {
        foreach(bool sb in new[]{true,false})
        {
            int count=sb?55:64;
            var info=CompetitionInformation.Empty with {Name="青少年障碍追逐测试赛",Codex="HIDDEN-CODEX",Venue="测试场地",Date=new DateOnly(2026,1,18),
                SnowboardCross=sb,SkiCross=!sb,CourseName="一号雪道",StartAltitude=420,FinishAltitude=320,LengthMetres=650,GateCount=22};
            var roster=Enumerable.Range(1,count).Select(i=>new Athlete("p"+i,(100-i).ToString(),"测试选手"+i,
                i==8?"吉林省青少年冬季运动训练中心障碍追逐代表队":"测试队"+i%8,"甲组男子",(9100000+i).ToString(),2008)).ToDictionary(a=>a.Id);
            var table=roster.Values.Select((a,i)=>new QualificationPlace(new RaceRun{Athlete=a,TimingMethod="timy-device",
                Profile=new TimingProfile(),State=RunState.Confirmed,Revisions=[new(1,"","confirmed",65000000+i*20000,null,null,null,"",DateTimeOffset.Now)]},
                i+1,QualificationStatus.Qualified)).ToArray();
            var division=new Division{Name="甲组男子",Quota=32,SmallFinal=true};
            division.Seed(roster.Keys.Take(32).ToArray(),table,32);
            var report=new CompetitionPrint(info);
            report.Final(division,table,[],roster);
            Check(report.Count==0,"no final print before finish");
            while(division.Next is {} match)division.Advance(match.Ids);
            report.List(division.Name,"出发顺序",roster.Values.Select((a,i)=>new CompetitionPrint.Entry(a,"资格赛第 1 轮",(i+1).ToString())),false);
            if(sb)report.List(division.Name,"出发顺序",roster.Values.Select((a,i)=>new CompetitionPrint.Entry(a,"资格赛第 2 轮",(i+1).ToString())),false);
            report.Qualification(division.Name,"资格赛成绩",sb,table.Select(q=>new CompetitionPrint.Qualifier(q.Run.Athlete,
                q.Rank<=32?"晋级":"未晋级",q.Rank.ToString(),QualificationPlace.Display(q.Run),"DNF",QualificationPlace.Display(q.Run),"—")));
            report.Bracket(division,table,[],roster);
            report.Final(division,table,[],roster);
            string html=report.Html();
            Check(!html.Contains("FIS 编码") && !html.Contains("HIDDEN-CODEX") &&
                roster.Values.All(a=>!html.Contains(a.FisCode)),"all personal print formats omit athlete and event FIS codes");
            Check(html.Contains("text-anchor='middle' font-weight='700' fill='white'>1</text>") &&
                html.Contains("text-anchor='middle' font-weight='700' fill='#102E50'>32</text>") &&
                !html.Contains(">红</text>"),"printed vest shows qualification rank, not bib or colour text");
            Check(html.Contains("大决赛") && html.Contains("小决赛") && html.Contains("BRACKETS") && html.Contains("START LIST") && html.Contains("测试选手"+count) &&
                html.Contains(sb?"资格赛名次":"晋级路径") && html.Contains("100 m") && report.Count>=5,"FIS qualification, bracket and final pages");
            File.WriteAllText(Path.Combine(output,sb?"sbx.html":"sx.html"),html);
            if(Environment.GetEnvironmentVariable("TEST_FIS_PRINT")=="1")
                SaveReport(sb?"单板打印样张":"双板打印样张",html,output);
        }
        {
            var report=new CompetitionPrint(CompetitionInformation.Empty with {Name="混合团体测试赛",SnowboardCross=true,Codex="HIDDEN-CODEX"});
            string unit="吉林省青少年冬季运动训练中心障碍追逐代表队";
            var m=new Athlete("m","012","测试男选手",unit,"甲组男子","9177221",2008);
            var w=new Athlete("w","012","测试女选手",unit,"甲组女子","9177222",2008);
            var row=new CompetitionPrint.TeamRow("团体最终排名","",unit,m,w,null,new("23.456","24.567",48023000,"48.023",false),"1");
            report.MixedList("甲组混合团体","最终成绩", [row],true);
            string html=report.Html();
            string[] cells=[unit,m.Name,w.Name,"23.45","24.56","48.02"];
            int cursor=0;
            foreach(string cell in cells){
                cursor=html.IndexOf(cell,cursor,StringComparison.Ordinal);
                Check(cursor>=0,"mixed print column "+cell);cursor+=cell.Length;
            }
            Check(!html.Contains("917722")&&!html.Contains("HIDDEN-CODEX")&&html.Contains("参赛人数　2"),"two athletes with the same bib are counted, no FIS codes");
            report.MixedList("甲组混合团体","出发顺序",[row with{Round="男子预赛第 1 组",Position="1",Rank="",Women=false}],false);
            report.MixedList("甲组混合团体","分轮成绩单",[row with{Round="女子预赛第 1 组",Position="1",Rank="",Women=true}],true);
            report.MixedList("甲组混合团体","出发顺序",[row with{Round="决赛晋级名单",Position="1",Rank=""}],false);
            Check(report.Count==4&&!report.Html().Contains("917722"),"mixed leg and advancement lists omit codes");
            File.WriteAllText(Path.Combine(output,"mixed.html"),report.Html());
            if(Environment.GetEnvironmentVariable("TEST_FIS_PRINT")=="1")SaveReport("混合团体打印样张",report.Html(),output);
        }
        foreach(int n in new[]{2,3,4,5,6,7,8,9,10,11,12,14,20,23,24})
        foreach(int choice in new Division{Quota=n>=23?32:16}.Options(n).DefaultIfEmpty(0))
        {
            var people=Enumerable.Range(1,n).Select(i=>new Athlete("id"+i,i.ToString("000"),"选手"+i,"吉林省青少年冬季运动训练中心障碍追逐代表队")).ToArray();
            var division=new Division{Name="甲组男子",Quota=n>=23?32:16,SmallFinal=true};
            var view=new BracketWindow{Left=-10000,Top=-10000,ShowInTaskbar=false};
            view.Display("编排测试",division,people,[],[],n);
            view.Show();Pump();
            if(choice==0){Check(view.Title.Contains("待裁定"),"small category holds");view.Close();continue;}
            var table=people.Select((a,i)=>new QualificationPlace(new RaceRun{Athlete=a},i+1,QualificationStatus.Qualified)).ToArray();
            division.Seed(people.Take(choice).Select(a=>a.Id).ToArray(),table,choice);
            while(division.Next is {} m)
            {
                view.Display("编排测试",division,people,[],table);
                division.Advance(m.Ids.Reverse().ToArray());
            }
            view.Display("编排测试",division,people,[],table);Pump();
            var grid=(DataGrid)typeof(BracketWindow).GetField("standingsGrid",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(view)!;
            Check(grid.Items.Count==n,"adaptive bracket full standings "+n+"/"+choice);
            if(n is 3 or 6 or 11 or 14)
            {
                var canvas=(Canvas)Descendants<ScrollViewer>(view).First(s=>s.Content is Canvas).Content;
                Check(canvas.Children.OfType<System.Windows.Shapes.Rectangle>().All(box=>Canvas.GetTop(box)+box.Height<=canvas.Height),
                    "all heat cards fit inside the chart "+n+"/"+choice);
                var teamLabels=canvas.Children.OfType<TextBlock>().Where(t=>t.ToolTip?.ToString()?.Contains("冬季运动训练中心")==true).ToArray();
                Check(teamLabels.Length>0 && teamLabels.All(t=>t.TextWrapping==TextWrapping.NoWrap &&
                    t.TextTrimming==TextTrimming.CharacterEllipsis && t.ActualHeight<=24),"long unit names stay on one line with full tooltip "+n);
                canvas.LayoutTransform=Transform.Identity;
                canvas.Measure(new Size(canvas.Width,canvas.Height));canvas.Arrange(new Rect(0,0,canvas.Width,canvas.Height));canvas.UpdateLayout();
                var bmp=new RenderTargetBitmap((int)canvas.Width,(int)canvas.Height,96,96,PixelFormats.Pbgra32);
                bmp.Render(canvas);
                var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(bmp));
                using var file=File.Create(Path.Combine(output,$"draw-{n}-{choice}.png"));png.Save(file);
            }
            view.Close();
        }
        foreach(int n in new[]{5,6})
        {
            var athletes=Enumerable.Range(1,n).Select(i=>new Athlete("id"+i,i.ToString("000"),"选手"+i,"吉林队")).ToArray();
            var qhrRanks=athletes.Select((a,i)=>new QualificationPlace(new RaceRun{Athlete=a},i+1,QualificationStatus.Qualified)).ToArray();
            var group=new Division{Name="甲组女子",Quota=16,SmallFinal=true};
            var view=new BracketWindow{Left=-10000,Top=-10000,ShowInTaskbar=false};
            group.Seeds=athletes.Select(a=>a.Id).ToArray();
            group.Matches=[new Match(n,1,group.Seeds[2..])];
            view.Display("障碍追逐测试赛",group,athletes,[],qhrRanks,n);
            view.Show();Pump();
            var canvas=(Canvas)Descendants<ScrollViewer>(view).First(s=>s.Content is Canvas).Content;
            bool Has(string value)=>canvas.Children.OfType<TextBlock>().Any(t=>t.Text.Contains(value));
            Check(Has("直通决赛") && Has($"QHR 资格淘汰轮 · {n-2} 进 2") && !Has("小决赛"),"QHR preview "+n);
            group.Advance(group.Next!.Ids.Reverse().ToArray());
            view.Display("障碍追逐测试赛",group,athletes,[],qhrRanks);
            Check(canvas.Children.OfType<TextBlock>().Count(t=>t.Text==n.ToString() && t.ToolTip?.ToString()?.Contains("色背心")==true)==2,"QHR rank follows athlete into final");
            Check(Has("最终决赛") && !Has("晋级席位"),"filled four final slots "+n);
            group.Advance(group.Next!.Ids.Reverse().ToArray());
            view.Display("障碍追逐测试赛",group,athletes,[],qhrRanks); Pump();
            Check(Has($"第{n}名") && !Has("待确认"),"QHR standings "+n);
            canvas.LayoutTransform=Transform.Identity;
            canvas.Measure(new Size(canvas.Width,canvas.Height));canvas.Arrange(new Rect(0,0,canvas.Width,canvas.Height));canvas.UpdateLayout();
            var bitmap=new RenderTargetBitmap((int)canvas.Width,(int)canvas.Height,96,96,PixelFormats.Pbgra32);
            bitmap.Render(canvas);
            var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(bitmap));
            using var file=File.Create(Path.Combine(output,$"qhr-{n}.png"));png.Save(file);
            view.Close();
        }
        foreach (bool small in new[]{false,true})
        foreach (int size in new[] {16,32})
        {
            var people=Enumerable.Range(1,size).Select(i=>new Athlete("id"+i,i.ToString("000"),"选手"+i,"吉林队")).ToArray();
            var d=new Division {Name="甲组男子", Quota=size, SmallFinal=small};
            var window=new BracketWindow {Left=-10000,Top=-10000,ShowInTaskbar=false,Width=1250,Height=850};
            window.Display("东北亚站模拟赛",d,people,[]);
            window.Show(); Pump();
            var chart=(Canvas)Descendants<ScrollViewer>(window).First(s=>s.Content is Canvas).Content;
            int Count(string text)=>chart.Children.OfType<TextBlock>().Count(t=>t.Text==text);
            Check(Count("资格赛第 "+size+" 名")==1 && (small ? Count("小决赛")==1 && Count("大决赛")==1 : Count("决赛")==1 && Count("小决赛")==0) && Count("第 1 组")== (size==16?2:3),"all bracket rounds visible for "+size);
            d.Seeds=people.Select(p=>p.Id).ToArray();
            d.Matches=Division.Bracket(size).Select((row,i)=>new Match(size,i+1,row.Select(n=>d.Seeds[n-1]).ToArray())).ToList();
            d.Advance(d.Next!.Ids.Reverse().ToArray());
            var qualification=people.Select((a,i)=>new QualificationPlace(new RaceRun{Athlete=a},i==size-1?size-1:i+1,QualificationStatus.Qualified)).ToArray();
            window.Display("东北亚站模拟赛",d,people,[],qualification);
            var badges=chart.Children.OfType<TextBlock>().Where(t=>t.ToolTip?.ToString()?.Contains("色背心")==true).ToArray();
            Check(badges.Length==size && badges.All(t=>int.TryParse(t.Text,out _)) &&
                badges.Count(t=>t.Text==(size-1).ToString())==2 && Count("第"+(size-1)+"名")==0 && Count("001")==0,"bracket uses tied qualification place instead of bib or seed");
            Check(Count("选手"+size)==2 && Count("选手1")==1 && Count("当前组")==1,"upset winner shown in next round before sibling heat");
            Check(badges.Any(t=>t.Text=="1" && t.ToolTip.ToString()!.Contains("号码布 001")) && Count("#001")==0 && Count("当前轮    1 / "+size/4)==1,"vest rank and active round progress");
            if(size==16 && small)
            {
                while(d.Next?.Size==16) d.Advance(d.Next.Ids.Reverse().ToArray());
                window.Display("东北亚站模拟赛",d,people,[],qualification);
                Pump();
                Check(Count("当前轮    0 / 2")==1 && Count("已结束    4 / 4")==1,"round change shown");
                var transform=chart.LayoutTransform;
                chart.LayoutTransform=Transform.Identity;
                chart.Measure(new Size(chart.Width,chart.Height));chart.Arrange(new Rect(0,0,chart.Width,chart.Height));chart.UpdateLayout();
                var preview=new RenderTargetBitmap((int)chart.Width,(int)chart.Height,96,96,PixelFormats.Pbgra32);
                preview.Render(chart);
                var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(preview));
                using(var shot=File.Create(Path.Combine(output,"active16.png"))) encoder.Save(shot);
                chart.LayoutTransform=transform;
            }
            while (d.Next!=null) d.Advance(d.Next.Ids.Reverse().ToArray());
            window.Display("东北亚站模拟赛",d,people,[],qualification);
            Check(Count("已确认")==size/2-(small?0:1) && Count("当前组")==0 &&
                chart.Children.OfType<TextBlock>().Any(t=>t.Text.StartsWith("1　") && t.Text.Contains(people.Single(p=>p.Id==d.Matches.Last().Order[0]).Name)),
                "complete bracket shows confirmed champion for "+size);
            var grid=(DataGrid)typeof(BracketWindow).GetField("standingsGrid",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(window)!;
            Check(grid.Items.Count==size && Descendants<Button>(window).Any(b=>Equals(b.Content,"完整排名") && b.IsEnabled),
                "full standings available for "+size);
            Check(chart.Children.OfType<TextBlock>().Count(t=>t.Text.Contains("　选手") && t.Text.Contains("吉林队"))==8,"top eight with or without consolation");
            if (size==16 && !small)
            {
                var button=Descendants<Button>(window).Single(b=>Equals(b.Content,"完整排名"));
                for (int attempt=0;attempt<2;attempt++)
                {
                    bool rendered=false;
                    window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,new Action(()=>
                    {
                        rendered=grid.IsVisible && grid.Columns.Count==7 && grid.Items.Count==size;
                        Window.GetWindow(grid)?.Close();
                    }));
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check(rendered,$"open and reopen final ranking table (attempt {attempt+1}, columns {grid.Columns.Count})");
                }
            }
            if (small)
            {
                var fifth = people.Single(p=>p.Id==d.Matches[^2].Order[0]);
                Check(chart.Children.OfType<TextBlock>().Any(t=>t.Text.StartsWith("5　") && t.Text.Contains(fifth.Name)),
                    "small final winner displayed in fifth place");
            }
            chart.LayoutTransform=Transform.Identity;
            chart.Measure(new Size(chart.Width,chart.Height));chart.Arrange(new Rect(0,0,chart.Width,chart.Height));chart.UpdateLayout();
            var bitmap=new RenderTargetBitmap((int)chart.Width,(int)chart.Height,96,96,PixelFormats.Pbgra32);
            bitmap.Render(chart);
            var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(bitmap));
            using var file=File.Create(Path.Combine(output,"tree"+size+(small?"-both":"")+".png"));png.Save(file);
            window.Close();
        }
    }

    // WebView draft saving can defer Closed. Keep the hub alive until UI timers stop.
    private static void CloseBeforeDispose(Window window)
    {
        bool closed = false;
        window.Closed += (_,_) => closed = true;
        window.Close();
        var wait = System.Diagnostics.Stopwatch.StartNew();
        while (!closed && wait.ElapsedMilliseconds < 10000) { Pump(); System.Threading.Thread.Sleep(10); }
        if (!closed) throw new TimeoutException("Window did not finish closing before hub disposal");
    }

    private static void RegistrationChecks(string dir,string output)
    {
        Directory.CreateDirectory(dir);
        var hub=new TimingHub(dir,38118,true);
        hub.SaveCompetitionInformation(CompetitionInformation.Empty with{Name="报名测试",SnowboardCross=true,SnowboardMixedTeam=true});
        var window=new MainWindow(hub){Left=-10000,Top=-10000,ShowInTaskbar=false,Width=1180,Height=760};
        T Find<T>(string n)=>(T)window.FindName(n);
        void Click(string n){var button=Find<Button>(n);Check(button.IsEnabled && button.IsVisible,"available "+n);button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump();}
        void Capture(string n){
            var bmp=new RenderTargetBitmap((int)window.ActualWidth,(int)window.ActualHeight,96,96,PixelFormats.Pbgra32);bmp.Render(window);
            var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(bmp));using var file=File.Create(Path.Combine(output,n+".png"));png.Save(file);
        }
        try
        {
            window.Show();Pump();Find<TabItem>("RosterTab").IsSelected=true;Pump();Click("RosterAdd");
            Check(Find<TabItem>("RosterTab").IsSelected&&Find<TextBox>("RosterName").IsVisible,"add athlete stays on roster");
            void Add(int sex,string unit,string name){
                Find<ComboBox>("RosterSex").SelectedIndex=sex;
                Find<TextBox>("RosterName").Text=name;
                var units=Find<ComboBox>("RosterUnit");
                var input=(TextBox)units.Template.FindName("PART_EditableTextBox",units);
                Check(input.IsVisible && input.IsEnabled && !input.IsReadOnly,"club accepts keyboard input");
                input.Text=unit;Pump();
                Click("RosterSave");
            }
            Add(0,"测试队","张明");Add(1,"测试队","王雪");Add(1,"其他队","李兰");
            Check(hub.Engine.Athletes.Count==3&&hub.Engine.Athletes.Take(2).All(a=>a.Bib=="1"),"roster assigns bib independently by sex");
            var age=Find<ComboBox>("RosterAge");
            Check(((TextBox)age.Template.FindName("PART_EditableTextBox",age)).Text=="甲组","selected age is visible in the add form");
            Capture("add-athlete");Click("RosterAdd");Click("RosterTeams");
            Find<ComboBox>("RegisterUnit").SelectedItem="测试队";Pump();
            Check(Find<ComboBox>("RegisterWoman").Items.Count==1,"team unit filter excludes another club");
            Click("RegisterTeam");
            Check(Find<DataGrid>("RegisteredTeams").Items.Count==1&&!Find<Button>("RegisterTeam").IsEnabled,"direct registration excludes entered athletes");
            Capture("registered-teams");Click("PlanRegisteredTeams");
            Check(Find<DataGrid>("TeamEntries").Items.Count==1&&Find<ComboBox>("PlanningProject").SelectedIndex==2,"planning shares roster team list");
            hub.SaveDraw(hub.Engine.Athletes.Select(a=>a.Id).ToArray());Pump();
            Find<TabItem>("RosterTab").IsSelected=true;Pump();
            Check(!Find<Button>("RosterAdd").IsEnabled,"confirmed draw locks roster additions");
        }
        finally{CloseBeforeDispose(window);hub.DisposeAsync().AsTask().GetAwaiter().GetResult();}
    }
    private static void MixedSchedule(string dir,string output,int count=5)
    {
        Directory.CreateDirectory(dir);
        var hub=new TimingHub(dir,38118,true);
        hub.Engine.TimyOnline=true;
        hub.SaveCompetitionInformation(CompetitionInformation.Empty with {Name="团体测试",SnowboardCross=true,SnowboardMixedTeam=true});
        var roster=Enumerable.Range(1,count).SelectMany(i=>new[]{
            new Athlete("m"+i,(10+i).ToString(),"男选手"+i,"单位"+i,"甲组男子"),
            new Athlete("w"+i,(20+i).ToString(),"女选手"+i,"单位"+i,"甲组女子")}).ToArray();
        hub.ImportRoster(roster);
        hub.SaveDraw(roster.Select(a=>a.Id).ToArray());
        for(int i=1;i<=count;i++)hub.ChangeTeam("m"+i,"w"+i);
        var window=new MainWindow(hub){Left=-10000,Top=-10000,ShowInTaskbar=false,Width=1280,Height=850};
        T Find<T>(string name)=>(T)window.FindName(name);
        void Click(string name){Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump();}
        try
        {
            window.Show();Pump();
            Find<TabItem>("PlanningTab").IsSelected=true;
            Find<ComboBox>("PlanningProject").SelectedIndex=2;Pump();
            Check(Find<TextBox>("TeamSize").Text=="4" && Find<DataGrid>("TeamEntries").Items.Count==count,"team schedule visible, four teams default");
            var ages=Find<ComboBox>("TeamAge");
            ages.SelectedItem="乙组";Pump();
            Check(ages.Items.Count==3 && Find<DataGrid>("TeamEntries").Items.Count==0 &&
                !Find<Button>("TeamStart").IsVisible && !Find<Button>("TeamAdvance").IsVisible,"empty mixed age has no races");
            ages.SelectedItem="甲组";Pump();
            var draw=Descendants<Button>(Find<WrapPanel>("TeamDraw")).Single();
            draw.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump();
            var drawOrder=hub.Engine.Teams.ToArray();
            var sizes=drawOrder.GroupBy(t=>t.Group).Select(g=>g.Count()).ToArray();
            Check(sizes.Length==(count+3)/4 && sizes.Max()-sizes.Min()<=1 && sizes.Max()<=4,
                "balanced mixed draw "+string.Join("+",sizes));
            Check(Find<Button>("TeamStart").IsVisible && !Find<WrapPanel>("FlightBar").IsVisible,"mixed draw opens next heat without manual roster");
            Find<CheckBox>("ProfileConfirmed").IsChecked=true;
            hub.Engine.OnlinePhone="test";
            var decision=Find<CheckBox>("SingleTeamConfirmed");
            Check(decision.IsVisible==(count==1),"single team prompt only for one entry");
            if(count==1)
            {
                Check(!Find<Button>("TeamStart").IsEnabled && hub.Engine.ActiveHeat==null,"no start until organizer approves");
                decision.IsChecked=true;Pump();
                ages.SelectedItem="乙组";Pump();ages.SelectedItem="甲组";Pump();
                Check(decision.IsChecked==false && !Find<Button>("TeamStart").IsEnabled,"approval cleared after changing class");
                decision.IsChecked=true;Pump();
            }
            Check(Find<Button>("TeamStart").IsEnabled,"mixed start available");
            Click("TeamStart");
            Check(Find<Grid>("FinishDesk").IsVisible && Find<ItemsControl>("FinishTeams").Items.Count==count &&
                Find<ItemsControl>("FinishEntries").Items.Count==hub.Engine.Members(hub.Engine.ActiveHeat!).Count(),
                "mixed timing embeds review with current runners and team totals");
            void Complete()
            {
                var h=hub.Engine.ActiveHeat??throw new Exception("no heat "+Find<TextBlock>("MessageLabel").Text);
                if(h.Mixed is {Final:false} slot)
                    Check(hub.Engine.Members(h).Select(r=>r.Athlete.Id).SequenceEqual(
                        drawOrder.Where(t=>t.Group==slot.Group).Select(t=>slot.Women?t.Woman:t.Man)),
                        "same start positions in both legs");
                h.Start=TimyParser.Parse("0001 C0 12:00:00.0000 00","device","wire",1000)!;
                h.RecordingStopped=true;
                foreach(var r in hub.Engine.Members(h))
                {
                    if(count==6 && h.Mixed is {Final:true} && (r.Athlete.Id==drawOrder[3].Man || r.Athlete.Id==drawOrder[3].Woman))
                    {
                        r.State=RunState.Dns;
                        continue;
                    }
                    r.Start=h.Start;r.State=RunState.Confirmed;
                    r.Revisions.Add(new ResultRevision(1,Wire.Id(),"confirmed",30009000L+Array.FindIndex(drawOrder,t=>t.Man==r.Athlete.Id || t.Woman==r.Athlete.Id)*1000000L,null,null,null,"test",DateTimeOffset.UtcNow));
                }
                typeof(MainWindow).GetMethod("Refresh",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(window,null);
                Pump();
                var cards=Find<ItemsControl>("TeamCards");
                Check(cards.IsVisible && cards.Items.Count==h.RunIds.Count &&
                    Find<TextBlock>("VideoStage").Text.Contains(h.Mixed!.Women?"女子棒":"男子棒") &&
                    Find<TextBlock>("VideoRound").Text.Contains(h.Mixed.Final?"决赛":"预赛"),
                    "stage and active team cards: "+h.Name);
                if(h.Mixed!.Women && count==4){
                    Check(cards.Items.Cast<object>().Any(c=>c.ToString()!.Contains("暂计 60.018000 秒")),
                        "team subtotal uses both legs and original microseconds before closing");
                    var shot=new RenderTargetBitmap((int)window.ActualWidth,(int)window.ActualHeight,96,96,PixelFormats.Pbgra32);
                    shot.Render(window);
                    var img=new PngBitmapEncoder();img.Frames.Add(BitmapFrame.Create(shot));
                    using var dst=File.Create(Path.Combine(output,h.Mixed.Final?"team-final.png":"team-qual.png"));img.Save(dst);
                }
                Check(Find<Button>("CloseGroupButton").IsEnabled,"can confirm "+h.Name);
                Click("CloseGroupButton");
            }
            for(int i=0;i<2*((count+3)/4);i++)Complete();
            Check(Find<Button>("TeamAdvance").IsVisible && Find<Button>("TeamAdvance").IsEnabled,"returns to team confirmation after preliminary heats");
            window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,new Action(()=>
            {
                var dialog=window.OwnedWindows.Cast<Window>().FirstOrDefault(w=>w.Title.Contains("混合团体晋级"));
                if(dialog!=null)
                {
                    Check(Descendants<TextBlock>(dialog).Count(t=>t.Text.Contains("空位"))==Math.Max(0,4-count),"empty final slots displayed");
                    Descendants<Button>(dialog).First(b=>b.Content?.ToString()?.Contains("准备男子决赛")==true).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
            }));
            Click("TeamAdvance");
            Check(hub.Engine.Teams.Where(t=>t.FinalSeed>0).OrderBy(t=>t.FinalSeed).Select(t=>t.Man)
                .SequenceEqual(drawOrder.Take(4).Select(t=>t.Man)),"fastest teams advance across heats including entire first heat");
            Check(hub.Engine.ActiveHeat?.RunIds.Count==Math.Min(4,count),"no placeholder starters");
            Complete();Complete();
            Check(MixedRace.Results(hub.Engine.Teams.ToArray(),hub.Engine.Heats,hub.Engine.Runs)
                .Select(r=>r.Overall).SequenceEqual(Enumerable.Range(1,count).Cast<int?>()),"all real teams ranked");
            Check(hub.Engine.ActiveHeat==null && Find<TextBlock>("TeamStatus").Text.Contains("决赛结束"),"mixed finals complete");
            Find<TabItem>("PrintTab").IsSelected=true;Pump();
            var sheetType=Find<ComboBox>("SheetType");
            sheetType.SelectedIndex=4;Pump();
            Find<ComboBox>("SheetDivision").SelectedItem="甲组混合团体";Pump();
            var grid=Find<DataGrid>("SheetGrid");
            Check(grid.Items.Count==count && grid.Columns[5].DisplayIndex<grid.Columns[4].DisplayIndex,
                "final print includes each mixed unit before athlete names");
            Find<TabItem>("PlanningTab").IsSelected=true;Pump();
            var csv=Path.Combine(output,$"mixed-{count}.csv");
            typeof(MainWindow).GetMethod("WriteTeamCsv",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(window,[csv]);
            var lines=File.ReadAllLines(csv);
            if(count==6) Check(lines[4].EndsWith("\"DNS\",\"DNS\",\"DNS\",\"4\"") && lines[5].EndsWith("\"5\""),
                "DNS is fourth on export without promoting fifth");
            Check(lines.Length==count+1 && lines[1].Contains("\"30.009000\",\"30.009000\",\"60.018000\",\"1\"")
                && lines[1].EndsWith("\"60.018000\",\"1\""),"mixed export keeps exact leg, total and place");
            var bmp=new RenderTargetBitmap((int)window.ActualWidth,(int)window.ActualHeight,96,96,PixelFormats.Pbgra32);
            bmp.Render(window);
            var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(bmp));
            using var file=File.Create(Path.Combine(output,count==5?"mixed.png":$"mixed-{count}.png"));png.Save(file);
        }
        finally{CloseBeforeDispose(window);hub.DisposeAsync().AsTask().GetAwaiter().GetResult();}
    }

    private static void SaveReport(string name,string html,string output)
    {
        var preview=new QualificationPreview("资格赛",html){Left=-10000,Top=-10000,ShowInTaskbar=false};
        preview.Show();
        try
        {
            var deadline=System.Diagnostics.Stopwatch.StartNew();
            bool Ready()=>Descendants<Button>(preview).Any(b=>b.IsEnabled && Equals(b.Content,"导出 PDF"));
            while(!Ready() && deadline.Elapsed.TotalSeconds<30){Pump();Thread.Sleep(25);}
            Check(Ready(),"print preview loaded");
            string path=Path.Combine(output,name+".pdf");
            var task=preview.SavePdf(path);
            while(!task.IsCompleted && deadline.Elapsed.TotalSeconds<60){Pump();Thread.Sleep(20);}
            Check(task.IsCompleted,"PDF export finished");
            task.GetAwaiter().GetResult();
            Check(new FileInfo(path).Length>1000,"saved "+name);
        }
        finally{preview.Close();}
    }
    private static void ConfirmDrawChecks(string dir)
    {
        var hub=new TimingHub(dir,38118,true);
        hub.Engine.TimyOnline=true;
        hub.SaveCompetitionInformation(CompetitionInformation.Empty with { Name="测试编排",SkiCross=true });
        var roster=Enumerable.Range(1,5).Select(i=>new Athlete(Wire.Id(),i.ToString(),"选手"+i,"吉林","甲组女子")).ToArray();
        hub.ImportRoster(roster);
        hub.SaveDraw(roster.Select(a=>a.Id).ToArray());
        var engine=hub.Engine;
        var d=engine.Divisions.Single();
        engine.BeginDivision(d,new TimingProfile(10000,RoundingMode.Cut,true));
        for(int i=0;i<5;i++)
        {
            engine.OnImpulse(TimyParser.Parse($"0001 C0 12:{i:00}:00.0000 00","device","wire",i*1000000+1)!);
            engine.OnImpulse(TimyParser.Parse($"0001 C1 12:{i:00}:{i+10:00}.0000 00","device","wire",i*1000000+100)!);
            engine.AutoFinish();
        }
        var window=new MainWindow(hub){Left=-10000,Top=-10000,ShowInTaskbar=false};
        try
        {
            window.Show();Pump();
            Check(d.Seeds.Length==0 && ((TextBlock)window.FindName("QualificationSummary")).Text.Contains("预计晋级 5"),"five athletes advance before QHR approval");
            window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,new Action(()=>
            {
                var dialog=window.OwnedWindows.Cast<Window>().Single(w=>w.Title.StartsWith("核对晋级"));
                Check(Descendants<ListBox>(dialog).Single().Items.Cast<string>().Count(s=>s.Contains("直通主签表"))==2 &&
                    Descendants<ListBox>(dialog).Single().Items.Cast<string>().Count(s=>s.Contains("QHR 第 1 组"))==3,
                    "automatic QHR routes all five athletes");
                Descendants<Button>(dialog).Single(b=>Equals(b.Content,"确认并生成对阵树")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }));
            ((Button)window.FindName("ReviewSeeds")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump();
            Check(engine.Divisions.Single().Next?.Size==5 && window.OwnedWindows.OfType<BracketWindow>().Any(w=>w.IsVisible),
                "confirmation opens selected QHR bracket");
        }
        finally{CloseBeforeDispose(window);hub.DisposeAsync().AsTask().GetAwaiter().GetResult();}
    }

    private static void KnockoutDeskChecks(string dir,string output)
    {
        var summary=typeof(MainWindow).GetMethod("RoundSummary",BindingFlags.Static|BindingFlags.NonPublic)!;
        var a=new Match(8,1,["a","b","c","d"]){Order=["a","c","b","d"]};
        var b=new Match(8,2,["e","f","g","h"]);
        var final=new Match(4,1,["a","c","e","h"]);
        var d=new Division{Name="男子",Matches=[a,b,final]};
        (string Heading,string Notice) Read(Match match)=>((string,string))summary.Invoke(null,[d,match])!;
        Check(Read(b).Heading.Contains("第 2 / 2 组")&&Read(b).Notice=="第 1 组已结束","PK distinguishes group completion from round completion");
        b.Order=["e","h","f","g"];
        Check(Read(final).Heading.Contains("决赛")&&Read(final).Notice=="8 进 4 已结束","PK next round carries the completed round notice");
        final.Order=final.Ids;
        Check(Read(final).Notice=="本小项已完赛","PK final has an explicit completion state");
        var hub=new TimingHub(dir,38124,true,true);
        hub.Engine.OnlinePhone="test-phone";
        var ids=new[]{"林浩","周辰","王宁","张佳"}.Select((name,i)=>hub.AddAthlete((i+21).ToString(),name,"测试队").Id).ToArray();
        hub.PrepareHeat(ids,"男子组 半决赛 第1组",new(10000,RoundingMode.Cut,true),phase:HeatPhase.Knockout);
        var w=new MainWindow(hub){Left=-10000,Top=-10000,ShowInTaskbar=false,Width=1120,Height=780};
        T Find<T>(string key)=>(T)w.FindName(key);
        void Toggle(){Find<Button>("FinishSwitch").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump();}
        try
        {
            w.Show();Find<TabItem>("FieldTab").IsSelected=true;Pump();w.UpdateLayout();
            Check(Find<Grid>("FinishDesk").IsVisible && Find<ItemsControl>("FinishEntries").Items.Count==4 &&
                Find<Grid>("FinishDesk").ActualHeight>350 && !Find<Grid>("RaceDesk").IsVisible,"PK timing opens the embedded finish desk at 1120");
            var bmp=new RenderTargetBitmap((int)w.ActualWidth,(int)w.ActualHeight,96,96,PixelFormats.Pbgra32);
            bmp.Render(w);var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(bmp));
            using(var file=File.Create(Path.Combine(output,"knockout.png")))png.Save(file);
            Check(Find<Border>("VideoStageBar").IsVisible && Find<TextBlock>("VideoDivision").Text.Contains("半决赛") &&
                !Find<Border>("TeamStrip").IsVisible,"PK opens with the chosen heat and no team strip");
            var flags=BindingFlags.Instance|BindingFlags.NonPublic;
            var field=typeof(MainWindow).GetField("flights",flags)!;
            var original=field.GetValue(w);
            b.HeatId=hub.Engine.ActiveHeat!.Id;
            field.SetValue(w,new Division[]{d});
            typeof(MainWindow).GetMethod("ShowVideoStage",flags)!.Invoke(w,[hub.Engine.ActiveHeat]);
            Check(Find<TextBlock>("VideoGroup").Text=="第 2 / 2 组" && Find<TextBlock>("VideoStage").Text.Contains("半决赛") &&
                Find<TextBlock>("VideoRound").Text=="第 1 轮","bracket heat uses round-relative position");
            field.SetValue(w,original);
            Check(!Find<Button>("FinishSwitch").IsVisible && !Find<Button>("DeskReconnect").IsVisible && !Find<Expander>("DetectionExtras").IsVisible,"PK hides secondary tools");
            Find<Button>("MoreTiming").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump();
            Check(Find<Button>("FinishSwitch").IsVisible && Find<Button>("DeskReconnect").IsVisible,"PK secondary tools open");
            var pause = Find<CheckBox>("LocalOnly");
            Check(pause.IsVisible && pause.IsChecked==false,"local-only video is opt-in under more tools");
            pause.IsChecked=true;pause.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            Find<Button>("MoreTiming").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump();
            Check(pause.IsVisible && pause.IsChecked==true,"paused monitoring stays visible while tools are collapsed");
            pause.IsChecked=false;pause.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));Pump();
            Check(!pause.IsVisible,"resuming live monitoring restores the compact layout");
            Find<Button>("MoreTiming").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump();
            Toggle(); Check(Find<Grid>("FieldPanels").IsVisible && !Find<Grid>("FinishDesk").IsVisible,"PK signal corrections available");
            Toggle(); Check(Find<Grid>("FinishDesk").IsVisible && !hub.Engine.DeviceImpulses.Any(),"returning to PK preserves timing");
        }
        finally{CloseBeforeDispose(w);hub.DisposeAsync().AsTask().GetAwaiter().GetResult();}
    }

    private static void FieldDeskChecks(string dir,string output)
    {
        var hub=new TimingHub(dir,38123,true);
        hub.Engine.TimyOnline=true;
        hub.SaveCompetitionInformation(CompetitionInformation.Empty with {Name="青少年滑雪障碍追逐赛",Quota=16});
        string[] names=["陈子航","周亦辰","林昊","王一鸣","张泽宇","高远","李思源","孙浩然","陆嘉树","杨晨","许博文","马骁","刘承宇","陈明","郭俊","王思齐","秦川","林宇","吴一帆","董宁"];
        string[] teams=["长春队","白山队","通化队","吉林队"];
        hub.ImportRoster(names.Select((n,i)=>new Athlete(Wire.Id(),(i+21).ToString(),n,teams[i%4])).ToArray());
        var d=hub.RotationPlan();
        hub.EnableRotation(d);
        hub.StartFlight(d.Name,new(10000,RoundingMode.Cut,true));
        long now=Wire.NowUs();
        void Signal(string text)=>typeof(TimingHub).GetMethod("HandleLine",BindingFlags.Instance|BindingFlags.NonPublic)!
            .Invoke(hub,[text,"test","wire",now,"timy"]);
        for(int i=0;i<8;i++)
        {
            Signal($"{i+1:0000} C0 12:{i:00}:00.0000 00");
            Signal($"{i+1:0000} C1 12:{i:00}:{34+i*7%9:00}.{(13+i*11)%100:00}00 00");
        }
        Signal("0009 C0 12:08:00.0000 00");
        now+=18340000;Signal("TIMY: 436983400\r");
        var w=new MainWindow(hub,()=>now){WindowStartupLocation=WindowStartupLocation.Manual,Left=-10000,Top=-10000,ShowInTaskbar=false};
        T Find<T>(string s)=>(T)w.FindName(s);
        void Save(string name)
        {
            Pump();w.UpdateLayout();Pump();
            var bmp=new RenderTargetBitmap((int)w.ActualWidth,(int)w.ActualHeight,96,96,PixelFormats.Pbgra32);
            bmp.Render(w);var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(bmp));
            using var file=File.Create(Path.Combine(output,name+".png"));png.Save(file);
        }
        try
        {
            w.Show();Find<TabItem>("FieldTab").IsSelected=true;Pump();
            w.Width=1366;w.Height=900;Save("race-desk");
            void ToggleTools(){ Find<Button>("MoreTiming").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump(); }
            Check(Find<Button>("PauseRotation").IsVisible && Find<Button>("DeskToggle").IsVisible &&
                !Find<Border>("TimingTools").IsVisible && !Find<StackPanel>("BroadcastTools").IsVisible,"active desk prioritizes rotation and signals");
            ToggleTools();Save("race-tools");
            Check(Find<ComboBox>("HeatList").IsVisible && Find<Button>("ShowQualificationList").IsVisible &&
                Find<StackPanel>("FieldActions").IsVisible,"advanced controls reopen without changing timing");
            ToggleTools();
            Find<TabItem>("DevicesTab").IsSelected=true;
            if(Environment.GetEnvironmentVariable("OT_CHECK_NETWORK")=="1")
            {
                var button=Find<Button>("NetworkButton");
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var waitNetwork=System.Diagnostics.Stopwatch.StartNew();
                while(!button.IsEnabled && waitNetwork.Elapsed.TotalSeconds<12){Pump();Thread.Sleep(20);}
                Check(button.IsEnabled && Find<TextBlock>("LocalStatus").Text.EndsWith("已连通") &&
                    Find<TextBlock>("PublicStatus").Text.EndsWith("已连通") && hub.Cloud==null,
                    "device connectivity button checks local and public service without publishing");
            }
            Save("devices");
            Check(Find<StackPanel>("BroadcastTools").IsVisible && Find<Button>("NetworkButton").IsVisible &&
                Find<Button>("KeyButton").IsVisible && Find<Button>("CloudStatusButton").IsVisible &&
                Find<Button>("CheckinButton").IsVisible && Find<Button>("CheckinButton").IsEnabled,
                "network and spectator tools available in device management");
            Check(!Find<Expander>("PhonePairing").IsExpanded && !Find<Expander>("DeviceDiagnostics").IsExpanded &&
                Find<TextBlock>("PhoneUsbAutoStatus").Text=="未连接" && Find<TextBlock>("DeviceSync").Text=="未连接",
                "offline phone and sync are explicit with setup and diagnostics collapsed");
            Find<TabItem>("FieldTab").IsSelected=true;Pump();
            Check(Find<DataGrid>("DeskRanks").Items.Count==8 && Find<DataGrid>("StartOrder").Items.Count==11,"finished and active athletes removed from upcoming list");
            Check(Find<TextBlock>("RunnerTime").Text==Find<TextBlock>("LiveClockText").Text && Find<TextBlock>("RunnerName").Text.Contains(names[8]),"active bib and device time paired");
            now+=6000000;PumpClock();
            Check(Find<TextBlock>("RunnerState").Text=="走时待核验","stale Timy clock visibly flagged");
            now+=12230000;Signal("TIMY: 437165700\r");PumpClock();
            hub.ToggleRotation(d.Name);
            Signal("0009 C1 12:08:18.3400 00");Pump();
            var h=hub.Engine.ActiveHeat!;
            hub.IgnoreFinish(h.Id,h.Finishes.Single().Id,h.Version,true,"误触测试");
            Signal("0009 C1 12:08:36.5700 00");Pump();
            w.Width=1120;w.Height=780;Save("race-signals");
            Check(Find<DataGrid>("DeskSignals").Items.Count==2 && Find<DataGrid>("DeskRanks").Items.Count==8,"ignored and pending signals excluded from standings");
            Find<DataGrid>("DeskSignals").SelectedIndex=0;
            Find<Button>("InspectSignal").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump();
            Check(Find<Grid>("FieldPanels").IsVisible && Find<DataGrid>("FinishGrid").SelectedIndex==1,"review opens precise matching impulse");
            Signal("0010 C0 12:08:37.0000 00");Pump();
            Find<Button>("DeskToggle").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump();
            Check(Find<DataGrid>("DeskSignals").Items.Count==3 && Find<DataGrid>("DeskRanks").Items.Count==8,"unlinked extra start is visible and never becomes a time");
        }
        finally{CloseBeforeDispose(w);hub.DisposeAsync().AsTask().GetAwaiter().GetResult();}
    }

    private static void OverviewChecks(string dir,string output)
    {
        var hub=new TimingHub(dir,38152,true,true);
        var info=CompetitionInformation.Empty with {Name="青少年障碍追逐锦标赛",SnowboardCross=true,SnowboardMixedTeam=true,Quota=32,SmallFinal=true};
        hub.SaveCompetitionInformation(info);
        var engine=hub.Engine;
        var groups=new[]{"甲组男子","甲组女子","乙组男子","乙组女子","丙组男子","丙组女子"};
        var roster=groups.SelectMany((name,i)=>Enumerable.Range(1,new[]{32,16,14,12,8,8}[i]).Select(n=>
            new Athlete(Wire.Id(),(100*i+n).ToString(),"选手"+n,"代表队"+n,name))).ToArray();
        hub.ImportRoster(roster);
        hub.SaveDraw(roster.Where(a=>a.Division!=groups[^1]).Select(a=>a.Id).ToArray(),scoped:true);
        var lookup=roster.ToDictionary(a=>a.Id);
        Heat Add(string[] ids,HeatPhase phase,MixedSlot? slot=null)
        {
            var heat=new Heat {State=HeatState.Closed,Phase=phase,Name=slot?.Label??"资格赛",Mixed=slot,Profile=new(10000,RoundingMode.Cut,true)};
            engine.Heats.Add(heat);
            foreach(var id in ids)
            {
                var r=new RaceRun {HeatId=heat.Id,Athlete=lookup[id],Profile=heat.Profile,TimingMethod="timy-device",
                    OfficialSource="manual-entry",State=RunState.Confirmed,
                    Revisions=[new(1,"","confirmed",30000000+int.Parse(lookup[id].Bib)*10000L,null,null,null,"",DateTimeOffset.Now)]};
                engine.Runs.Add(r);
                heat.RunIds.Add(r.Id);
            }
            return heat;
        }
        foreach(var d in engine.Divisions.Take(4))
        {
            int n=d.Name==groups[3]?17:d.Starts.Length;
            foreach(string id in d.Starts.Take(n)) d.Qualifiers.Add(Add([id],HeatPhase.Qualification).Id);
            if(d.Name==groups[2] || d.Name==groups[3]) continue;
            var table=QualificationPlace.Calculate(engine.Heats,engine.Runs,d.Quota,d);
            d.Seed(d.OriginalStarts,table);
            while(d.Next is {} m && (d.Name==groups[1] || m.Size>8 || m.Number==1 && m.Size==8))
            {
                m.HeatId=Add(m.Ids,HeatPhase.Knockout).Id;
                d.Advance(m.Ids);
            }
        }
        foreach(var age in new[]{"甲组","乙组","丙组"})
        {
            var teams=Enumerable.Range(1,6).Select(i=>new MixedEntry("代表队"+i,age,
                roster.First(a=>a.Division==age+"男子" && a.Name=="选手"+i).Id,
                roster.First(a=>a.Division==age+"女子" && a.Name=="选手"+i).Id,
                (i+1)/2,age=="甲组" && i<=4?i:0)).ToArray();
            engine.Teams.AddRange(teams);
            if(age=="丙组") continue;
            foreach(var g in teams.GroupBy(t=>t.Group))
            {
                Add(g.Select(t=>t.Man).ToArray(),HeatPhase.MixedTeam,new(age,g.Key,false,false));
                Add(g.Select(t=>t.Woman).ToArray(),HeatPhase.MixedTeam,new(age,g.Key,true,false));
            }
            if(age=="甲组")
            {
                Add(teams.Take(4).Select(t=>t.Man).ToArray(),HeatPhase.MixedTeam,new(age,1,false,true));
                Add(teams.Take(4).Select(t=>t.Woman).ToArray(),HeatPhase.MixedTeam,new(age,1,true,true));
            }
        }
        var first=engine.Divisions[0];
        var now=Add(first.Next!.Ids,HeatPhase.Knockout);
        now.State=HeatState.Running;
        now.Name="甲组男子 半决赛 第2组";
        now.FinishAuthority="video-order";
        first.Next.HeatId=now.Id;
        OverviewSection[] Read()=>CompetitionOverview.Build(info,roster,engine.Divisions.ToArray(),engine.Teams.ToArray(),engine.Heats,engine.Runs);
        var state=Read();
        Check(state[0].Groups.Length==6 && state[1].Groups.Length==3,"one overview row per division and team age");
        Check(state[0].Groups[0].Phases.Single(p=>p.Name=="半决赛").Progress=="1 / 2" &&
            state[0].Groups[0].Detail.Contains("第2组"),"current semifinal and confirmed heats");
        Check(state[0].Groups[1].State==OverviewState.Complete && state[0].Groups[1].Phases[2].Total==0 &&
            state[0].Groups[1].Phases[^2].Done==1,"16 seeds skip round of 32 and finish consolation");
        Check(state[0].Groups[2].Status=="待确认晋级" && state[0].Groups[3].Phases[1].Done==5 &&
            state[0].Groups[5].Status=="待抽签","qualification rounds and unscheduled divisions");
        Check(state[1].Groups[0].State==OverviewState.Complete && state[1].Groups[1].Status=="待确认晋级" &&
            state[1].Groups[2].State==OverviewState.Waiting,"mixed finals, advancement and upcoming heats");
        now.RecordingStopped=true;
        Check(Read()[0].Groups[0].Status=="等待原片" &&
            CompetitionOverview.Build(info,roster,engine.Divisions.ToArray(),engine.Teams.ToArray(),engine.Heats,engine.Runs,now.Id)[0].Groups[0].Status=="待判读",
            "distinguish pending upload from a recording ready to judge");
        Check(state[0].Groups.Count(r=>r.State==OverviewState.Live)==1 && !state[0].Groups[3].CanOpen,
            "only the active heat is live and timing cannot be switched mid-run");
        now.RecordingStopped=false;
        var five=roster.Take(5).ToArray();
        var one=new Division {Name=groups[0],Quota=16,Starts=five.Select(a=>a.Id).ToArray(),OriginalStarts=five.Select(a=>a.Id).ToArray()};
        var legs=engine.Heats.Take(5).ToArray();
        one.Qualifiers=legs.Select(h=>h.Id).ToList();
        var singleInfo=info with {SnowboardCross=false,SkiCross=true,SmallFinal=false,Quota=16};
        one.Seed(one.Starts,QualificationPlace.Calculate(legs,engine.Runs,16,one),5);
        var qhr=CompetitionOverview.Build(singleInfo,five,[one],[],legs,engine.Runs)[0];
        Check(qhr.Headers.Contains("QHR") && !qhr.Headers.Contains("资格赛 2") &&
            qhr.Groups.Single().Phases.Single(p=>p.Name=="QHR").Total==1,"one qualifying round and QHR shown only where applicable");
        var old=new Heat {Name="原组",ReplacedByHeatId=legs[0].Id,Phase=HeatPhase.MixedTeam,Mixed=new("甲组",1,false,false)};
        var retired=new Heat {Name="已删除",Deleted=true};
        var current=CompetitionOverview.Build(singleInfo,five,[one],[],[..legs,old,retired],engine.Runs);
        Check(current.Length==1 && current[0].Groups.Length==1,"deleted and superseded heats never create extra rows");
        Check(CompetitionOverview.Build(info,[],[],[],[],[]).Length==0,"empty event has no phantom groups");
        var w=new MainWindow(hub){Left=-10000,Top=-10000,ShowInTaskbar=false,Width=1360,Height=900};
        T Find<T>(string name)=>(T)w.FindName(name);
        void Capture(string name)
        {
            Pump();w.UpdateLayout();
            var area=(FrameworkElement)w.Content;
            var bmp=new RenderTargetBitmap((int)area.ActualWidth,(int)area.ActualHeight,96,96,PixelFormats.Pbgra32);
            bmp.Render(w);
            var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(bmp));
            using var file=File.Create(Path.Combine(output,name+".png"));png.Save(file);
        }
        try
        {
            w.Show(); Pump();
            Find<TabItem>("OverviewTab").IsSelected=true; Pump();
            var sections=Find<ItemsControl>("OverviewSections");
            Check(sections.Items.Count==2 && Descendants<Button>(sections).Count(b=>b.DataContext is OverviewGroup)==9,
                "overview renders nine groups, not hundreds of starts");
            Capture("overview");
            w.Width=1120; w.Height=780;
            Capture("overview-small");
            var filters=Find<ListBox>("OverviewFilters");
            filters.SelectedIndex=2; Pump();
            Check(sections.Items.Cast<OverviewSection>().SelectMany(s=>s.Groups).Count()==3,"pending filter selects both disciplines");
            Capture("overview-pending");
            filters.SelectedIndex=4; Pump();
            var done=Descendants<Button>(sections).First(b=>b.DataContext is OverviewGroup {Target:OverviewTarget.Bracket});
            done.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Pump();
            var tree=w.OwnedWindows.OfType<BracketWindow>().Single();
            Check(tree.Title.Contains("甲组女子") && engine.ActiveHeat==now,"inspect completed bracket without switching active timing");
            tree.Close();
            filters.SelectedIndex=1; Pump();
            var live=Descendants<Button>(sections).First(b=>b.DataContext is OverviewGroup {HeatId:not null});
            live.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Pump();
            Check(Find<TabItem>("FieldTab").IsSelected && engine.ActiveHeat==now,"live action returns to current heat without mutation");
        }
        finally{CloseBeforeDispose(w);hub.DisposeAsync().AsTask().GetAwaiter().GetResult();}
    }

    private static void ScheduledRace(string dir)
    {
        Directory.CreateDirectory(dir);
        var template=Path.Combine(dir,"选手导入模板.xlsx");
        RosterImport.SaveTemplate(template);
        using (var zip=System.IO.Compression.ZipFile.Open(template,System.IO.Compression.ZipArchiveMode.Update))
        {
            var part=zip.GetEntry("xl/worksheets/sheet1.xml")!;
            XDocument sheet;
            using (var input=part.Open()) sheet=XDocument.Load(input);
            var ns=sheet.Root!.Name.Namespace;
            Check(sheet.Descendants(ns+"dataValidation").Count()==2,"template has sex and age group dropdowns");
            var row=sheet.Descendants(ns+"row").First(x=>(string?)x.Attribute("r")=="2");
            row.ReplaceNodes(new[]{"001","张三","女","乙组","","测试队"}.Select((value,i)=>
                new XElement(ns+"c",new XAttribute("r",$"{(char)('A'+i)}2"),new XAttribute("t","inlineStr"),
                    new XElement(ns+"is",new XElement(ns+"t",value)))));
            using var output=part.Open();
            output.SetLength(0);
            sheet.Save(output);
        }
        var imported=RosterImport.Read(template,[],2026);
        Check(imported.Single() is {Bib:"001",Name:"张三",Division:"乙组女子",Team:"测试队"},
            "filled downloaded Excel template imports into correct class with leading zeros");
        var hub=new TimingHub(dir,38117,true);
        hub.Engine.TimyOnline=true;
        hub.SaveCompetitionInformation(CompetitionInformation.Empty with { Name="冬季赛",SnowboardCross=true,Quota=32,SmallFinal=true });
        hub.ImportRoster(Enumerable.Range(1,12).Select(i=>new Athlete(Wire.Id(),((i+1)/2).ToString(),"选手"+i,"吉林",
            new[]{"甲组男子","甲组女子","乙组男子","乙组女子","丙组男子","丙组女子"}[i%6])).ToArray());
        var window=new MainWindow(hub){Left=-10000,Top=-10000,ShowInTaskbar=false};
        T Find<T>(string name)=>(T)window.FindName(name);
        void Click(string name){Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump();}
        try
        {
            window.Show(); Pump();
            var editor=Find<CompetitionEditor>("CompetitionDetails");
            Check(((CheckBox)editor.FindName("SmallFinalField")).IsChecked==true,"saved small final option shown in editor");
            Find<TabItem>("RosterTab").IsSelected=true; Pump();
            Find<ComboBox>("PersonAge").SelectedItem="甲组";
            Find<ComboBox>("PersonSex").SelectedItem="女子";
            Find<ComboBox>("PersonUnit").SelectedItem="吉林";
            Pump();
            Check(Find<DataGrid>("WorkspaceRoster").Items.Count==2,"combined roster filters");
            Click("SelectRosterButton");
            Check(Find<Button>("DeleteRosterButton").IsEnabled && Find<Button>("DeleteRosterButton").Content.ToString()=="删除已选（2）","select filtered athletes");
            Find<ComboBox>("PersonSex").SelectedItem="男子"; Pump();
            Check(!Find<Button>("DeleteRosterButton").IsEnabled,"hidden checked rows are excluded from deletion");
            Find<ComboBox>("PersonSex").SelectedItem="女子"; Pump();
            Click("SelectRosterButton");
            Check(!Find<Button>("DeleteRosterButton").IsEnabled,"clear visible selection");
            Check(Find<Button>("ImportAthletes").IsVisible && Find<Button>("DownloadRosterTemplate").IsVisible,
                "Excel import and template actions visible on roster");
            Find<TabItem>("OverviewTab").IsSelected=true; Pump();
            Check(Find<Button>("ImportAthletes").IsVisible && Find<Button>("DownloadRosterTemplate").IsVisible,
                "Excel import and template visible on overview");
            Find<TabItem>("PlanningTab").IsSelected=true;
            Find<ComboBox>("DrawAge").SelectedItem="乙组";
            Find<ComboBox>("DrawSex").SelectedItem="男子";
            Click("DrawPreviewButton");
            Check(Find<DataGrid>("DrawPreviewGrid").Items.Count==2,"division draw independent of roster filter");
            Find<ComboBox>("DrawAge").SelectedIndex=Find<ComboBox>("DrawSex").SelectedIndex=0;
            Click("DrawPreviewButton");
            Check(Find<DataGrid>("DrawPreviewGrid").Items.Count==12 && Find<DataGrid>("BracketPreviewGrid").Items.Count==8,"all divisions drawn in one click for 32 bracket");
            Click("SaveDrawButton");
            Find<TabItem>("PrintTab").IsSelected=true; Pump();
            Check(Find<DataGrid>("SheetGrid").Items.Count==24,"print all confirmed starts in both rounds");
            Find<ComboBox>("SheetDivision").SelectedItem="乙组男子";
            Find<ComboBox>("SheetRound").SelectedIndex=1; Pump();
            Check(Find<DataGrid>("SheetGrid").Items.Count==2,"print a single round");
            Find<TabItem>("PlanningTab").IsSelected=true;
            Find<ComboBox>("DrawAge").SelectedItem="乙组";
            Find<ComboBox>("DrawSex").SelectedItem="男子";
            Pump();
            Check(Find<ComboBox>("FlightList").Items.Count==1 && Find<ComboBox>("FieldFlight").Text=="乙组男子","PK and timing selected by division");
            Click("ShowBracket");
            var bracketView=window.OwnedWindows.OfType<BracketWindow>().Single();
            Descendants<ComboBox>(bracketView).First().SelectedItem="甲组女子"; Pump();
            Check(Find<ComboBox>("FieldFlight").Text=="乙组男子","viewing another bracket preserves field selection");
            bracketView.Close();
            Find<ComboBox>("DrawAge").SelectedIndex=Find<ComboBox>("DrawSex").SelectedIndex=0;
            Find<ComboBox>("FieldFlight").SelectedIndex=0;
            Pump();
            Find<TabItem>("FieldTab").IsSelected=true; Pump();
            Check(hub.Engine.Divisions.Count==6 && hub.Engine.Divisions.All(d=>d.SmallFinal) && Find<ComboBox>("FieldFlight").Items.Count==6,"saved six independent start lists");
            Find<CheckBox>("ProfileConfirmed").IsChecked=true;
            Click("FlightStart");
            Check(hub.Engine.ActiveHeat?.State==HeatState.Armed,"automatic first start armed");
            void Signal(string line)=>typeof(TimingHub).GetMethod("HandleLine",BindingFlags.Instance|BindingFlags.NonPublic)!
                .Invoke(hub,[line,"test","wire",Wire.NowUs(),"timy"]);
            Signal("0001 C0 12:11:00.0000 00");Pump();
            Check(Find<DataGrid>("StartOrder").Items.Count==1 && Find<Grid>("RaceDesk").IsVisible,"only upcoming athletes in this round");
            Check(Find<TextBlock>("RunnerName").Text.Contains(hub.Engine.Members(hub.Engine.ActiveHeat!).Single().Athlete.Name),"timer follows active start");
            Signal("0001 C1 12:11:30.0000 00"); Pump();
            Check(Find<DataGrid>("DeskRanks").Items.Count==1,"first confirmed time added to live ranks");
            Check(Find<DataGrid>("StartOrder").Items.Count==0 && Find<TextBlock>("RunnerName").Text.Contains(hub.Engine.Members(hub.Engine.ActiveHeat!).Single().Athlete.Name),"finish immediately replaces pinned starter");
            Click("DeskToggle");Check(Find<Grid>("FieldPanels").IsVisible,"full controls accessible from desk");
            Click("DeskToggle");Check(Find<Grid>("RaceDesk").IsVisible,"return from signal controls");
            Check(hub.Engine.Heats.Count==2 && hub.Engine.ActiveHeat?.State==HeatState.Armed &&
                Find<TextBlock>("FlightStatus").Text.Contains("1/2"),"STOP changes selected runner and arms next one");
            Click("PauseRotation");
            Signal("0002 C0 12:12:00.0000 00");Signal("0002 C1 12:12:30.0000 00");Pump();
            Check(hub.Engine.ActiveHeat?.State==HeatState.Running,"pause for referee");
            Click("PauseRotation");
            var div=hub.Engine.Divisions.First();
            Check(div.TwoRuns && div.Starts.Take(2).SequenceEqual(div.Starts.Skip(2)) &&
                Find<TextBlock>("FlightStatus").Text.Contains("第 2 轮"),"SBX starts round two in draw order");
            Signal("0011 C0 12:12:32.0000 00");Signal("0011 C1 12:12:41.0000 00");Pump();
            Signal("0012 C0 12:12:42.0000 00");Signal("0012 C1 12:12:59.0000 00");Pump();
            var best=QualificationPlace.Calculate(hub.Engine.Heats,hub.Engine.Runs,32,div);
            Check(best.Length==2 && best[0].Run.ElapsedUs==9000000 && best[1].Run.ElapsedUs==17000000,"best run per athlete");
            Check(hub.Engine.ActiveHeat==null && Find<TextBlock>("FlightStatus").Text.Contains("2/2"),"last STOP closes only the selected division");
            Find<CheckBox>("QualificationOnly").IsChecked=true;Pump();
            Check(Find<DataGrid>("DeskRanks").Items.Count==2,"best time per athlete on desk");
            Check(Find<DataGrid>("StartOrder").Items.Count==0 && Find<TextBlock>("RunnerName").Text=="本轮已结束","last finisher never remains pinned");
            var reportRows=typeof(MainWindow).GetMethod("QualificationRows",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(window,null);
            string report=(string)typeof(MainWindow).GetMethod("QualificationHtml",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(window,[reportRows])!;
            Check(report.Contains("第一轮") && report.Contains("第二轮") && report.Contains("最佳") && report.Contains("30.00") && report.Contains("17.00"),"SBX sheet has both times and best");
            if(Environment.GetEnvironmentVariable("TEST_QUALIFICATION_PDF")=="1")
                SaveReport("sbx-two",report,Environment.GetEnvironmentVariable("E2E_OUTPUT")??dir);
            var first=hub.Engine.Heats.First();
            var rerun=hub.RepeatStart(hub.Engine.Divisions.First().Name,first.Id,hub.Engine.Members(first).Single().Revision);
            hub.Inject("0003 C0 12:13:00.0000 00");
            hub.Inject("0004 C0 12:13:01.0000 00");
            hub.Inject("0005 C1 12:13:30.0000 00"); Pump();
            Check(hub.Engine.ActiveHeat?.Id==rerun && hub.Engine.GetHeat(rerun).Finishes.Single().RunId==null &&
                hub.Engine.Members(first).Single().ElapsedUs==30000000,"extra START blocks automatic assignment and rerun keeps original evidence");
        }
        finally{CloseBeforeDispose(window);hub.DisposeAsync().AsTask().GetAwaiter().GetResult();}
    }
    private static int checks;
    private static void Check(bool condition,string message){if(!condition){Console.WriteLine("::error::FAIL: "+message);throw new Exception(message);}Console.WriteLine("PASS "+message);checks++;}
    private static void Pump(){var frame=new DispatcherFrame();Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,new Action(()=>frame.Continue=false));Dispatcher.PushFrame(frame);}
    private static void PumpClock(){var frame=new DispatcherFrame();var timer=new DispatcherTimer(DispatcherPriority.Background){Interval=TimeSpan.FromMilliseconds(80)};timer.Tick+=(_,_)=>{timer.Stop();frame.Continue=false;};timer.Start();Dispatcher.PushFrame(frame);}
    [STAThread]
    private static int Main(){
        using (var process=System.Diagnostics.Process.GetCurrentProcess())
        {
            var initial=process.PriorityClass;
            var scope=typeof(TimingHub).Assembly.GetType("ObstacleTimer.Desktop.UsbTimingScope",true)!;
            using var first=(IDisposable)Activator.CreateInstance(scope,true)!;
            process.Refresh();
            var active=process.PriorityClass;
            using var replacement=(IDisposable)Activator.CreateInstance(scope,true)!;
            first.Dispose(); first.Dispose(); process.Refresh();
            Check(process.PriorityClass==active,"reconnecting USB keeps timing priority while the replacement is active");
            replacement.Dispose(); process.Refresh();
            Check(process.PriorityClass==initial,"last USB disconnect restores the previous process priority");
        }
        var data=Path.Combine(Path.GetTempPath(),"ObstacleTimer-native-"+Guid.NewGuid().ToString("N"));
        var output=Environment.GetEnvironmentVariable("E2E_OUTPUT")??Path.Combine(data,"screenshots");Directory.CreateDirectory(output);
        // App's constructor queues its production OnStartup even without Run().
        // Use a plain WPF Application and only the production resource styles.
        var app=new Application();XNamespace presentation="http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var source=XDocument.Load(Path.Combine(AppContext.BaseDirectory,"App.styles.source.xaml"));
        var styles=new XElement(presentation+"ResourceDictionary",new XAttribute("xmlns",presentation),new XAttribute(XNamespace.Xmlns+"x","http://schemas.microsoft.com/winfx/2006/xaml"),source.Root!.Element(presentation+"Application.Resources")!.Elements());
        app.Resources=(ResourceDictionary)XamlReader.Parse(styles.ToString());
        // No server, bridge, camera, or real competition database is opened.
        var hub=new TimingHub(data,38000,true);
        hub.SaveCompetitionInformation(CompetitionInformation.Empty with {Name="青少年单板滑雪障碍追逐测试赛",Venue="模拟赛场",Date=new DateOnly(2027,1,2),StartTime=new TimeOnly(10,30),SnowboardCross=true});
        var e=hub.Engine;e.OnlinePhone="synthetic-phone";e.TimyOnline=true;
        var a=hub.AddAthlete("1","回归选手甲","测试");var b=hub.AddAthlete("2","回归选手乙","测试");
        var h=hub.PrepareHeat([a.Id,b.Id],"现场回归",new(10000,RoundingMode.Cut,true));hub.ArmHeat(h.Id);
        hub.Inject("0001 C0 12:00:00.00 00");hub.Inject("0001 C1 12:00:01.00 00");
        hub.Inject("TIMY: 432000000\r");
        long clockNow=hub.GetDeviceClock()!.HostUs;
        var window=new MainWindow(hub,()=>clockNow){Left=-10000,Top=-10000,ShowInTaskbar=false};window.Show();Pump();
        T Find<T>(string name)where T:FrameworkElement=>(T)window.FindName(name);
        var refresh=typeof(MainWindow).GetMethod("Refresh",BindingFlags.NonPublic|BindingFlags.Instance)!;
        void Refresh(){refresh.Invoke(window,null);Pump();}
        try{
            OverviewChecks(Path.Combine(data,"overview"),output);
            static double Luminance(Brush brush)
            {
                var c=((SolidColorBrush)brush).Color;
                static double Linear(double channel) => channel<=0.04045 ? channel/12.92 : Math.Pow((channel+0.055)/1.055,2.4);
                return 0.2126*Linear(c.R/255d)+0.7152*Linear(c.G/255d)+0.0722*Linear(c.B/255d);
            }
            Brush Palette(string name) => (Brush)window.FindResource(name);
            void Contrast(Brush light, Brush dark, string name) =>
                Check((Luminance(light)+0.05)/(Luminance(dark)+0.05)>=4.5,"text contrast "+name);
            foreach(string key in new[]{"StatusOk","StatusPending","StatusError","StatusIdle","WorkspaceMuted","WorkspaceInk"})
                Contrast(Palette("WorkspacePaper"),Palette(key),key);
            Contrast(Brushes.White,Palette("WorkspaceBlue"),"primary action");
            Contrast(Palette("RaceGold"),Palette("WorkspaceInstrument"),"running time");
            Contrast(Palette("TimingConfirmedSurface"),Palette("TimingConfirmedInk"),"confirmed time");
            Check(app.GetType()==typeof(Application)&&ReferenceEquals(app.MainWindow,window),"native regression startup never creates a production server, USB bridge or real-data window");
            Check(LiveRaceClock.Format(62_345_678)=="01:02.34"&&LiveRaceClock.Format(3_723_450_000)=="01:02:03.45","live clock formats hundredths and hours without wrapping");
            Check(new LiveRaceClock().Read(h,"different-session",clockNow).Text=="—","restart does not invent live elapsed from a previous clock session");
            Check(Find<TextBlock>("LiveClockText").Text=="00:00.00","accepted start initializes shared group live display");
            // A busy Windows dispatcher can deliver the first render tick after
            // 80ms. Wait for the observable update before asserting.
            clockNow+=1_000_000;
            var clockDeadline=System.Diagnostics.Stopwatch.StartNew();
            do { PumpClock(); } while(Find<TextBlock>("LiveClockText").Text!="00:01.00"&&clockDeadline.Elapsed<TimeSpan.FromSeconds(3));
            Check(Find<TextBlock>("LiveClockText").Text=="00:01.00","display smoothly fills between USB packets without waiting for list refresh");
            Check(Find<TextBlock>("DeviceClockRaw").Text=="USB原始读数：12:00:00.00"&&Find<TextBlock>("DeviceClockText").Text=="12:00:01.00","raw USB value remains separate from smooth estimated device display");
            hub.Inject("TIMY: 432123450\r");clockNow=hub.GetDeviceClock()!.HostUs;
            clockDeadline.Restart();
            do { PumpClock(); } while(Find<TextBlock>("LiveClockText").Text!="00:12.34"&&clockDeadline.Elapsed<TimeSpan.FromSeconds(3));
            Check(Find<TextBlock>("LiveClockText").Text=="00:12.34",$"USB device sample updates elapsed without a full list refresh (actual={Find<TextBlock>("LiveClockText").Text}, status={Find<TextBlock>("LiveClockStatus").Text})");
            Check(Find<TextBlock>("DeviceClockText").Text=="12:00:12.34"&&Find<TextBlock>("DeviceClockStatus").Text.Contains("Timy3"),"Windows shows the USB device time separately from group elapsed");
            hub.Inject("0002 C0 12:00:02.00 00");Refresh();
            Check(Find<TextBlock>("LiveClockText").Text=="00:12.34","duplicate start and first finish never reset or stop the group live clock");
            var fieldPanels = Find<Grid>("FieldPanels").Children.OfType<GroupBox>().ToArray();
            var back = Find<Button>("RestoreFieldButton");
            Check(fieldPanels.Length == 4, "field layout has four panels");
            foreach (var panel in fieldPanels)
            {
                var expand = ((StackPanel)panel.Header).Children.OfType<Button>().Single(btn => Equals(btn.Tag, panel.Name));
                expand.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Refresh();
                Check(back.IsVisible && back.IsEnabled && Grid.GetRowSpan(panel) == 3, $"return action available during timing in {panel.Name}");
                back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Pump();
                Check(!back.IsVisible && fieldPanels.All(p => p.IsVisible && Grid.GetRowSpan(p) == 1 && Grid.GetColumnSpan(p) == 1),
                    $"restore all four panels from {panel.Name}");
            }
            var filter = Find<CheckBox>("QualificationOnly");
            filter.IsChecked = true;
            Refresh();
            Check(Find<DataGrid>("ResultsGrid").Items.Count == 0 && Find<ComboBox>("QualificationQuota").Text == "16",
                "qualification filter defaults to 16 and excludes other phases");
            filter.IsChecked = false;
            var sampleHeats = new List<Heat>();
            for (int i = 1; i <= 20; i++)
            {
                var sample = new Heat { Name = $"资格赛 {i}", Phase = HeatPhase.Qualification, State = HeatState.Closed };
                var result = new RaceRun
                {
                    HeatId = sample.Id, Athlete = new Athlete(Wire.Id(), i.ToString(), $"选手{i}", "测试队"+(i%5+1),"甲组男子",(9000000+i).ToString(),2009),
                    TimingMethod = "timy-device", State = RunState.Confirmed, Profile = new TimingProfile(10000, RoundingMode.Cut, true),
                    Start = TimyParser.Parse("0001 C0 12:00:00.0000 00", "d", "c", 1),
                    Revisions = [new ResultRevision(1, "r", "confirmed", (30-i)*1000000L, null, null, null, "", DateTimeOffset.UtcNow)]
                };
                sample.RunIds.Add(result.Id);
                e.Heats.Add(sample);
                e.Runs.Add(result);
                sampleHeats.Add(sample);
            }
            Refresh();
            var history = Find<DataGrid>("ResultsGrid");
            Check(filter.IsChecked == true && history.Items.Count == 20 && Find<TextBlock>("QualificationSummary").Text.Contains("晋级 16 人"),
                "20 confirmed qualification times automatically open ranked history with 16 qualifiers");
            Find<Button>("ShowQualificationList").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();
            Check(history.IsVisible, "field shortcut opens qualification list across phases");
            var rankingBitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            rankingBitmap.Render(window);
            var rankingPng = new PngBitmapEncoder();
            rankingPng.Frames.Add(BitmapFrame.Create(rankingBitmap));
            using (var file = File.Create(Path.Combine(output, "qualification-standings.png"))) rankingPng.Save(file);
            Check(history.Columns.Where(c=>c.Visibility==Visibility.Visible).All(c=>c.ActualWidth>=60),"qualification columns readable on first open");
            Check(Find<Button>("ReportButton").IsEnabled && history.Items.Groups?.Count==2,
                "qualification sheet groups qualified and outside results");
            string Cell(int index,string key)=>history.Items[index].GetType().GetProperty(key)!.GetValue(history.Items[index])!.ToString()!;
            Check(Cell(0,"Gap")=="—" && Cell(1,"Gap")=="+1.00","qualification gap relative to fastest published time");
            if(Environment.GetEnvironmentVariable("TEST_QUALIFICATION_PDF")=="1")
            {
                string Html()=> (string)typeof(MainWindow).GetMethod("QualificationHtml",BindingFlags.NonPublic|BindingFlags.Instance)!
                    .Invoke(window,[history.ItemsSource])!;
                void ExportReport(string name)=>SaveReport(name,Html(),output);
                ExportReport("qualification");
                Find<CheckBox>("QualifiedOnly").IsChecked=true;
                Refresh();
                Check(Html().Contains("资格赛晋级名单") && !Html().Contains("Not Qualified"),"filtered sheet includes qualifiers only");
                ExportReport("qualified-only");
                Find<CheckBox>("QualifiedOnly").IsChecked=false;
                Refresh();
                for(int i=21;i<=55;i++)
                {
                    var sample=new Heat{Name="资格赛 "+i,Phase=HeatPhase.Qualification,State=HeatState.Closed};
                    var score=new RaceRun { HeatId=sample.Id,Athlete=new Athlete(Wire.Id(),i.ToString(),"选手"+i,"测试队"),
                        TimingMethod="timy-device",State=RunState.Confirmed,Profile=new TimingProfile(10000,RoundingMode.Cut,true),
                        Start=TimyParser.Parse("0001 C0 12:00:00.0000 00","d","c",1),
                        Revisions=[new ResultRevision(1,"r","confirmed",(i+10)*1000000L,null,null,null,"",DateTimeOffset.UtcNow)] };
                    sample.RunIds.Add(score.Id);e.Heats.Add(sample);e.Runs.Add(score);sampleHeats.Add(sample);
                }
                Refresh();
                ExportReport("multi");
                var extra=e.Runs.Where(r=>sampleHeats.Any(q=>q.Id==r.HeatId)).ToArray();
                foreach(var row in extra)row.Athlete=row.Athlete with {FisCode="",BirthYear=null};
                Refresh();
                Check(!Html().Contains("FIS 编码") && !Html().Contains("出生年"),"optional columns hidden for old rosters");
                e.Runs.RemoveAll(run=>sampleHeats.Skip(20).Any(x=>x.Id==run.HeatId));
                e.Heats.RemoveAll(x=>sampleHeats.Skip(20).Contains(x));
                Refresh();
            }
            Find<CheckBox>("QualifiedOnly").IsChecked = true;
            Refresh();
            Check(history.Items.Count == 16, "qualified-only view contains exactly 16 athletes");
            Find<TabControl>("WorkspaceTabs").SelectedItem = Find<TabItem>("FieldTab");
            var picker = Find<ComboBox>("HeatList");
            picker.SelectedItem = picker.Items.OfType<Heat>().First(item => item.Id == sampleHeats[0].Id);
            Refresh();
            Check(Find<DataGrid>("GroupResults").Items.Count == 20 && Find<TextBlock>("ResultsHeading").Text.Contains("16 人晋级"),
                "single-athlete qualification heat displays full standings on field screen");
            picker.SelectedItem = picker.Items.OfType<Heat>().First(item => item.Id == h.Id);
            e.Runs.RemoveAll(run => sampleHeats.Any(sample => sample.Id == run.HeatId));
            e.Heats.RemoveAll(sampleHeats.Contains);
            Refresh();
            var members=Find<DataGrid>("MemberGrid");var finishes=Find<DataGrid>("FinishGrid");var heats=Find<ComboBox>("HeatList");
            members.SelectedIndex=1;finishes.SelectedIndex=0;var member=members.SelectedItem;var finish=finishes.SelectedItem;var heat=heats.SelectedItem;
            var note=Find<TextBox>("StatusNote");note.Text="正在输入的裁判原因";note.CaretIndex=4;
            for(int i=0;i<400;i++)Refresh();
            Check(ReferenceEquals(members.SelectedItem,member)&&ReferenceEquals(finishes.SelectedItem,finish)&&ReferenceEquals(heats.SelectedItem,heat),"400 heartbeat refreshes preserve selection and list item identities");
            var fieldSummary=Find<TextBlock>("FieldStatusText");
            Check(Find<Button>("ReviewTodoButton").Content.ToString()=="待判 2 ／ 待采用 0"&&
                fieldSummary.ToolTip is string details&&details.Contains("队列 未知")&&!Find<Button>("ArmButton").IsEnabled,
                "same desktop summary reports the running group's pending counts, unknown queue and start block");
            Check(fieldSummary.Text=="现场信号" && fieldSummary.ToolTip is string hover &&
                hover.Contains("采集组 现场回归") && hover.Contains("已起跑"),
                "signal heading stays concise and group and start state remain available on hover");
            Check(note.Text=="正在输入的裁判原因"&&note.CaretIndex==4,"heartbeat never resets typed judge reason or caret");
            Check(Find<Button>("AssignFinishButton").IsEnabled&&!Find<Button>("UndoFinishButton").IsEnabled,"finish actions reflect unbound selection");
            var injection=Task.Run(()=>{
                for(int i=3;i<=22;i++)hub.Inject($"{i:0000} C1 12:00:{i:00}.00 00");
            });
            while(!injection.IsCompleted)Refresh();
            injection.GetAwaiter().GetResult();Refresh();
            Check(finishes.Items.Count==21&&Find<Button>("ReviewTodoButton").Content.ToString()=="待判 2 ／ 待采用 0"&&
                note.Text=="正在输入的裁判原因"&&note.CaretIndex==4,
                "concurrent finish injection and WPF refresh preserve group counts and input focus context");
            var run=e.Members(h).Last();hub.AssignFinish(h.Id,h.Finishes[0].Id,run.Id,h.Version,"核对号码");Refresh();
            Check(!Find<Button>("AssignFinishButton").IsEnabled&&Find<Button>("UndoFinishButton").IsEnabled,"binding changes atomically update action availability");
            hub.SetStatus(run.Id,RunState.Dnf,"明确未完成");Refresh();
            Check(!Find<Button>("AssignFinishButton").IsEnabled&&Find<Button>("RestoreButton").IsEnabled,"DNF cannot be rebound without explicit restoration");
            var tabs=Descendants<TabControl>(window).Single();tabs.SelectedIndex=1;Pump();window.UpdateLayout();Pump();
            Check(Find<TextBlock>("VisionEmptyState").Visibility==Visibility.Visible,"empty video candidate list has a visible actionable explanation");
            var bmp=new RenderTargetBitmap((int)window.ActualWidth,(int)window.ActualHeight,96,96,PixelFormats.Pbgra32);bmp.Render(window);var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(bmp));using(var file=File.Create(Path.Combine(output,"windows-live-clock.png")))png.Save(file);
            hub.CloseHeatForReview(h.Id,h.Version,"明确保留待复核");Refresh();
            Check(!Find<Button>("CloseGroupButton").IsEnabled&&!Find<Button>("BindVisionButton").IsEnabled&&Find<Button>("ReopenButton").IsEnabled,"closed group disables timing changes and enables explicit reopening");
            members.SelectedIndex=0;finishes.SelectedIndex=1;Refresh();
            Check(Find<Button>("AssignFinishButton").IsEnabled&&Find<Button>("ReviewFinishButton").IsEnabled&&Find<Button>("IgnoreFinishButton").IsEnabled,
                "closed group keeps backup matching, event checks and mistake correction available without reopening");
            Find<Button>("AssignFinishButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Refresh();
            Check(e.Members(h).First().FinishEventId==h.Finishes[1].Id&&e.Members(h).First().ElapsedUs==null&&Find<Button>("UndoFinishButton").IsEnabled,
                "actual post-race match click saves the backup with a receipt and no automatic score");
            Find<ComboBox>("VisionRunner").SelectedIndex=0;Refresh();
            Check(Find<Button>("UseBackupButton").IsEnabled,"explicit backup adoption remains available after closure");
            Find<Button>("UseBackupButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Refresh();
            Check(e.Members(h).First().OfficialSource=="photocell-backup"&&h.State==HeatState.Closed&&!h.AcceptingFinishes,
                "actual closed-group backup adoption never reopens event capture");
            Find<Button>("UndoFinishButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Refresh();
            Check(e.Members(h).First().FinishEventId==null&&e.Members(h).First().ElapsedUs==null&&h.State==HeatState.Closed,
                "actual closed-group undo retains history and clears only the adopted backup");
            members.SelectedIndex=1;Refresh();
            Check(Find<Button>("RestoreButton").IsEnabled&&!Find<Button>("AssignFinishButton").IsEnabled,
                "closed DNF runner requires explicit restoration before matching");
            Check(fieldSummary.Text=="现场信号" && fieldSummary.ToolTip is string pendingSave && pendingSave.Contains("等待手机保存确认"),"signal tooltip distinguishes a stop request from phone save acknowledgment");
            Check(window.Title.Contains(Find<TextBlock>("CurrentCompetitionLabel").Text),"Windows title shows the current competition");
            var monitor=Find<EmbeddedMonitor>("PhoneMonitor");
            var fullscreen=typeof(EmbeddedMonitor).GetMethod("SetPresentationFullscreen",BindingFlags.NonPublic|BindingFlags.Instance)!;
            var fullscreenSummary=((Grid)monitor.Content).Children.OfType<DockPanel>().Single();
            var fullscreenText=fullscreenSummary.Children.OfType<TextBlock>().Single();
            var banner=Find<Border>("PhoneAlert");
            Check(!banner.IsVisible,"no phone alert while connected");
            var onlineId=e.OnlinePhone;
            e.OnlinePhone=null;Refresh();
            Check(banner.IsVisible && Find<TextBlock>("PhoneAlertTitle").Text.Contains("已断开"),"visible disconnect banner");
            fullscreen.Invoke(monitor,[true]);
            try
            {
                window.UpdateLayout();
                Check(banner.IsVisible && banner.ActualHeight>0 && Grid.GetRow(monitor)>Grid.GetRow(banner),"fullscreen video leaves space for phone alert");
                Check(monitor.PresentationFullscreen&&fullscreenSummary.Visibility==Visibility.Visible&&
                    fullscreenText.Text==fieldSummary.Text&&Equals(fullscreenText.ToolTip,fieldSummary.ToolTip)&&
                    fullscreenText.TextWrapping==TextWrapping.NoWrap&&fullscreenText.TextTrimming==TextTrimming.CharacterEllipsis&&
                    Equals(fullscreenSummary.Children.OfType<Button>().Single().Content,Find<Button>("ReviewTodoButton").Content),
                    "reparented fullscreen monitor keeps the same field summary and review-list button");
            }
            finally { fullscreen.Invoke(monitor,[false]); }
            Check(banner.IsVisible,"phone alert survives leaving fullscreen");
            e.OnlinePhone=onlineId;Refresh();
            Check(!banner.IsVisible,"reconnect clears idle disconnect warning");
            var showAlert=typeof(MainWindow).GetMethod("ShowPhoneAlert",BindingFlags.NonPublic|BindingFlags.Instance)!;
            var pending=hub.ReadFieldStatus(null) with {
                InterruptedCapture=new TimingHub.CaptureStatus("test","saved",new TimingHub.UploadStatus("queued",["frames","cadence","alignment","session"],5,null))
            };
            showAlert.Invoke(window,[pending]);
            Check(banner.IsVisible && Find<TextBlock>("PhoneAlertDetail").Text.Contains("4/5"),"reconnect alone does not confirm original");
            Refresh();

            string frozen=Find<TextBlock>("LiveClockText").Text;clockNow+=10_000_000;PumpClock();
            Check(Find<TextBlock>("LiveClockText").Text==frozen&&Find<TextBlock>("LiveClockStatus").Text=="本组已结束","closed group freezes its displayed elapsed");
            var next=hub.PrepareHeat([a.Id],"下一组",new(10000,RoundingMode.Cut,true));Refresh();heats.SelectedItem=heats.Items.OfType<Heat>().Single(x=>x.Id==next.Id);Pump();
            Check(Find<TextBlock>("LiveClockText").Text=="00:00.00"&&Find<TextBlock>("LiveClockStatus").Text.Contains("等待 Timy3"),"new group waits at zero until its own accepted START");
            hub.ArmHeat(next.Id);hub.Inject("0003 C0 12:01:00.00 00");hub.Inject("TIMY: 432625000\r");clockNow=hub.GetDeviceClock()!.HostUs;Refresh();PumpClock();
            Check(Find<TextBlock>("LiveClockText").Text=="00:02.50","next group uses a new start without inheriting previous elapsed");
            heats.SelectedItem=heats.Items.OfType<Heat>().Single(x=>x.Id==h.Id);Pump();
            Check(Find<TextBlock>("LiveClockText").Text==frozen,"switching back to a closed group preserves its frozen display");
            h.Start=h.Start! with{ConnectionId="prior-usb-connection"};Refresh();
            Check(Find<TextBlock>("DeviceClockText").Text=="12:01:02.50","historical group selection cannot hide the currently connected device clock");
            FieldDeskChecks(Path.Combine(data,"desk"),output);
            KnockoutDeskChecks(Path.Combine(data,"pk-desk"),output);
            FieldPanelChecks(output);
            HeatManagerChecks(output);
            ConfirmDrawChecks(Path.Combine(data,"confirm-draw"));
            RegistrationChecks(Path.Combine(data,"roster-entry"),output);
            ScheduledRace(Path.Combine(data,"schedule"));
            MixedSchedule(Path.Combine(data,"mixed"),output);
            foreach(int count in new[]{1,2,3,4}) MixedSchedule(Path.Combine(data,"mixed-"+count),output,count);
            MixedSchedule(Path.Combine(data,"mixed-six"),output,6);
            BracketChecks(output);
            Console.WriteLine($"{checks} native Windows UI checks passed; simulation only.");return 0;
        }catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
        finally{CloseBeforeDispose(window);hub.DisposeAsync().AsTask().GetAwaiter().GetResult();app.Shutdown();}
    }
    private static void FieldPanelChecks(string output)
    {
        var data=Path.Combine(Path.GetTempPath(),"ObstacleTimer-field-layout-"+Guid.NewGuid().ToString("N"));
        var hub=new TimingHub(data,38001,true);hub.Engine.OnlinePhone="synthetic-layout-phone";hub.Engine.TimyOnline=true;
        var athletes=Enumerable.Range(1,100).Select(i=>hub.AddAthlete(i.ToString(),$"测试选手{i:000}",i<=50?"甲队":"乙队")).ToArray();
        var heat=hub.PrepareHeat(athletes.Select(a=>a.Id).ToArray(),"百人模拟组",new(10000,RoundingMode.Cut,true));hub.ArmHeat(heat.Id);
        hub.Inject("0001 C0 12:00:00.00 00");
        for(int i=1;i<=100;i++)hub.Inject($"{i:0000} C1 12:01:{i/2%60:00}.{i%2*50:00} 00");
        var window=new MainWindow(hub){Left=-10000,Top=-10000,ShowInTaskbar=false};window.Show();Pump();
        T Find<T>(string name)where T:FrameworkElement=>(T)window.FindName(name);
        void Settle(){Pump();window.UpdateLayout();Pump();}
        void Click(Button button){button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Settle();}
        Button Toggle(string panel)=>((StackPanel)Find<GroupBox>(panel).Header).Children.OfType<Button>().Single(b=>b.Tag?.ToString()==panel);
        void Capture(string name){var bmp=new RenderTargetBitmap((int)window.ActualWidth,(int)window.ActualHeight,96,96,PixelFormats.Pbgra32);bmp.Render(window);var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(bmp));using var file=File.Create(Path.Combine(output,name+".png"));png.Save(file);}
        var geometry=new List<object>();
        var names=new[]{"AthleteGrid","MemberGrid","FinishGrid","GroupResults"};
        var grids=names.Select(Find<DataGrid>).ToArray();
        try
        {
            // Hosted Windows runners may clamp a nominal 1280-wide window to a 1024-wide desktop.
            var client=(FrameworkElement)window.Content;
            foreach(var size in new[]{(1024d,780d),(1280d,900d),(1120d,780d)})
            {
                window.Width=size.Item1;window.Height=size.Item2;
                client.Width=size.Item1==1024 ? 1024 : double.NaN;
                Settle();
                var nav=Find<ListBox>("WorkspaceNavigation");
                var items=nav.Items.Cast<ListBoxItem>().ToArray();
                double offset=nav.TranslatePoint(new Point(),client).X+(nav.ActualWidth-client.ActualWidth)/2;
                Console.WriteLine($"NAV requested={size.Item1} window={window.ActualWidth} client={client.ActualWidth} nav={nav.ActualWidth} offset={offset}");
                Check(items.All(item=>item.Content is TextBlock) && nav.ActualWidth<client.ActualWidth*.73 &&
                    Math.Abs(offset)<16,
                    $"compact centered text navigation at {size.Item1}");
                Check(items.Length==8 && items.All(item=>item.IsVisible && Math.Abs(item.TranslatePoint(new Point(),nav).Y)<2
                    && item.TranslatePoint(new Point(),nav).X+item.ActualWidth<=nav.ActualWidth+1
                    && ((FrameworkElement)item.Content).DesiredSize.Width+6<=item.ActualWidth+1),
                    $"all workspace items fit one row at {size.Item1}");
                var visible=grids.Select(VisibleRows).ToArray();
                Console.WriteLine($"LAYOUT {size}: rows={string.Join(',',visible)} gridHeights={string.Join(',',grids.Select(g=>g.ActualHeight))}");
                geometry.Add(new{width=window.ActualWidth,height=window.ActualHeight,rows=visible});Capture($"field-{size.Item1}x{size.Item2}");
                Check(visible.All(n=>n>=4),$"all four panels show at least four full rows at {size.Item1}x{size.Item2} with 100 entrants");
            }
            var tabs = Find<TabControl>("WorkspaceTabs");
            var plan = Find<TabItem>("PlanningTab");
            var field = Find<TabItem>("FieldTab");
            tabs.SelectedItem = plan; Settle();
            var drawAll = Find<Button>("DrawPreviewButton");
            var drawSelected = Find<Button>("DrawSelectedButton");
            var preview = Find<DataGrid>("DrawPreviewGrid");
            Click(drawAll);
            Check(preview.Items.Count == 100 && preview.Items.Cast<object>().DistinctBy(row => row.GetType().GetProperty("Bib")!.GetValue(row)).Count() == 100
                && Find<TextBlock>("SelectedAthleteCount").Text == "已选 0 人", "draw all 100 once without selecting or changing timing roster");
            tabs.SelectedItem = field; Settle();
            var search=Find<TextBox>("AthleteSearch");var roster=grids[0];
            search.Text="甲队";Settle();Check(roster.Items.Count==50,"roster search filters by team without replacing the source");
            Click(Find<Button>("SelectVisibleButton"));
            Check(Find<TextBlock>("SelectedAthleteCount").Text=="已选 50 人"&&Descendants<CheckBox>(roster).Any(c=>c.IsChecked==true),"bulk check selects only matching athletes and updates rendered checkboxes");
            tabs.SelectedItem = plan; Settle();
            Click(drawAll);
            Check(preview.Items.Count == 100 && drawSelected.IsVisible, "draw all ignores timing search and partial selection");
            Click(drawSelected);
            Check(preview.Items.Count == 50, "partial draw uses only marked entrants");
            var project = Find<ComboBox>("PlanningProject");
            project.SelectedIndex = 1; Settle(); Click(drawAll);
            Check(preview.Items.Count == 100 && Find<Button>("SaveDrawButton").IsEnabled, "ungrouped snowboard supports confirming a full draw");
            project.SelectedIndex = 2; Settle();
            Check(!drawAll.IsVisible && !drawSelected.IsVisible, "team event does not draw individuals");
            project.SelectedIndex = 0; Settle();
            Check(preview.Items.Count == 50, "ski draw survives switching projects");
            tabs.SelectedItem = field; Settle();
            search.Text="乙队";Settle();
            Check(roster.Items.Count==50&&Find<TextBlock>("SelectedAthleteCount").Text=="已选 50 人"&&!Descendants<CheckBox>(roster).Any(c=>c.IsChecked==true),"search keeps hidden selections without checking other athletes");
            Click(Descendants<Button>(Find<GroupBox>("AthletePanel")).Single(b=>b.Content?.ToString()=="清空勾选"));
            Check(Find<TextBlock>("SelectedAthleteCount").Text=="已选 0 人","clear selection also clears filtered-out athletes");
            search.Text="测试选手100";Settle();Check(roster.Items.Count==1,"roster search finds a name");
            search.Text="99";Settle();Check(roster.Items.Count==1,"roster search finds a bib");Click(Find<Button>("SelectVisibleButton"));
            var item=roster.Items[0];roster.SelectedItem=item;
            for(int i=0;i<100;i++)typeof(MainWindow).GetMethod("Refresh",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(window,null);
            Settle();Check(search.Text=="99"&&roster.Items.Count==1&&ReferenceEquals(roster.SelectedItem,item)&&Find<TextBlock>("SelectedAthleteCount").Text=="已选 1 人","100 heartbeat refreshes preserve query, hidden checks and current selection");
            search.Clear();Settle();
            var panels=new[]{"AthletePanel","MemberPanel","FinishPanel","ResultsPanel"};
            for(int i=0;i<panels.Length;i++)
            {
                grids[i].SelectedIndex=10;var selected=grids[i].SelectedItem;
                Click(Toggle(panels[i]));
                int expanded=VisibleRows(grids[i]);
                Check(expanded>=10&&panels.Count(p=>Find<GroupBox>(p).IsVisible)==1,$"{panels[i]} expands to at least ten rows with one-click restore");
                if(i==0)Capture("field-roster-expanded");
                Click(Toggle(panels[i]));
                Check(panels.All(p=>Find<GroupBox>(p).IsVisible)&&ReferenceEquals(grids[i].SelectedItem,selected),$"{panels[i]} restores four panels without losing its selection");
            }
            // New roster entries must not erase existing checks or the active filter.
            search.Text="99";hub.AddAthlete("101","新增测试选手","乙队");
            typeof(MainWindow).GetMethod("Refresh",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(window,null);Settle();
            Check(roster.Items.Count==1&&Find<TextBlock>("SelectedAthleteCount").Text=="已选 1 人","adding an athlete preserves checks and active search");
            var add=(Button)window.FindName("AddAthleteButton");
            Check(add.IsVisible,"add-athlete entry is always visible beside the roster heading");
            Click(add);var popup=(System.Windows.Controls.Primitives.Popup)window.FindName("AthleteEntryPopup");
            var bib=(TextBox)window.FindName("BibInput");var athleteName=(TextBox)window.FindName("NameInput");
            Check(popup.IsOpen&&bib.IsVisible&&athleteName.IsVisible,"add-athlete button reveals visible bib and name inputs");
            string freshBib=bib.Text;athleteName.Text="新增模拟选手";Click((Button)window.FindName("SaveAthleteButton"));
            Check(hub.Engine.Athletes.Any(a=>a.Bib==freshBib&&a.Name=="新增模拟选手")&&athleteName.Text.Length==0&&((TextBlock)window.FindName("AthleteEntryStatus")).Text.Contains("已添加"),"popup adds the athlete and acknowledges the entry without changing group membership");
            int people=hub.Engine.Athletes.Count;bib.Text=freshBib;athleteName.Text="重复号码";Click((Button)window.FindName("SaveAthleteButton"));
            Check(hub.Engine.Athletes.Count==people&&athleteName.Text=="重复号码"&&((TextBlock)window.FindName("AthleteEntryStatus")).Text.Length>0,"invalid athlete entry preserves inputs and displays the error inside the popup");
            popup.IsOpen=false;
            File.WriteAllText(Path.Combine(output,"field-layout-geometry.json"),System.Text.Json.JsonSerializer.Serialize(geometry,new System.Text.Json.JsonSerializerOptions{WriteIndented=true}));
        }
        finally{CloseBeforeDispose(window);hub.DisposeAsync().AsTask().GetAwaiter().GetResult();}
    }
    private static void HeatManagerChecks(string output)
    {
        var data=Path.Combine(Path.GetTempPath(),"ObstacleTimer-group-ui-"+Guid.NewGuid().ToString("N"));
        var hub=new TimingHub(data,38002,true);hub.Engine.OnlinePhone="group-ui-phone";hub.Engine.TimyOnline=true;
        var athlete=hub.AddAthlete("1","模拟选手","");var heat=hub.PrepareHeat([athlete.Id],"20",new(10000,RoundingMode.Cut,true));
        int changes=0;
        var dialog=new HeatManagementWindow(hub,heat.Id,_=>changes++,_=>true){Left=-10000,Top=-10000,ShowInTaskbar=false};dialog.Show();Pump();
        void Click(Button b){b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump();dialog.UpdateLayout();}
        try
        {
            Check(dialog.Groups.Items.Count==1&&dialog.Rename.IsEnabled&&!dialog.Restore.IsVisible,"group manager opens on the selected current group");
            dialog.GroupName.Text="3";Click(dialog.Rename);
            Check(hub.Engine.GetHeat(heat.Id).Name=="第 3 组"&&dialog.Status.Text.Contains("已保存"),"editing the group number has a visible save receipt");
            dialog.GroupName.Text="";Click(dialog.Rename);
            Check(hub.Engine.GetHeat(heat.Id).Name=="第 3 组"&&dialog.Status.Text.Contains("组名"),"invalid group names show a reason without losing the saved name");
            Click(dialog.Delete);
            Check(dialog.Groups.Items.Count==0&&hub.Snapshot().GetProperty("heats").GetArrayLength()==0&&dialog.Status.Text.Contains("已删除"),"delete removes the group from ordinary choices and reports recovery");
            dialog.DeletedOnly.IsChecked=true;Pump();
            Check(dialog.Groups.Items.Count==1&&dialog.Restore.IsEnabled&&!dialog.Delete.IsVisible,"deleted groups are available through a separate recovery list");
            dialog.GroupName.Text="8";Click(dialog.Restore);
            Check(hub.Engine.GetHeat(heat.Id) is {Deleted:false,Name:"第 8 组"}&&changes==3,"restore accepts a new group number and notifies the main screen");
            dialog.DeletedOnly.IsChecked=false;Pump();
            Check(dialog.Groups.Items.Count==1&&dialog.GroupName.Text=="第 8 组","restored group is selectable again");
            var second=hub.PrepareHeat([athlete.Id],"9",new(10000,RoundingMode.Cut,true));hub.CloseHeatForReview(second.Id,second.Version,"fixture");
            var third=hub.PrepareHeat([athlete.Id],"10",new(10000,RoundingMode.Cut,true));hub.ArmHeat(third.Id);
            Click(Descendants<Button>(dialog).Single(b=>b.Content?.ToString()=="刷新列表"));Click(dialog.SelectAll);
            Check(dialog.Delete.Content.ToString()=="删除所选（3组）","select-all marks every visible group for batch deletion");
            Click(dialog.ClearAll);Check(dialog.Delete.Content.ToString()=="删除本组","cancel-select-all clears batch marks");
            Click(dialog.SelectAll);Click(dialog.Delete);
            Check(hub.ManagedHeats().All(h=>!h.Deleted)&&dialog.Status.Text.Contains("都未删除"),"batch deletion rolls back every group when one is armed");
            var live=hub.Engine.GetHeat(third.Id);hub.CloseHeatForReview(live.Id,live.Version,"fixture");
            Click(Descendants<Button>(dialog).Single(b=>b.Content?.ToString()=="刷新列表"));Click(dialog.Delete);
            Check(dialog.Groups.Items.Count==0&&hub.ManagedHeats().All(h=>h.Deleted)&&hub.Engine.Runs.Count==3,"batch deletion removes all marked groups together and keeps their runs");
            var bmp=new RenderTargetBitmap((int)dialog.ActualWidth,(int)dialog.ActualHeight,96,96,PixelFormats.Pbgra32);bmp.Render(dialog);var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(bmp));using var file=File.Create(Path.Combine(output,"group-management.png"));png.Save(file);
        }
        finally{dialog.Close();hub.DisposeAsync().AsTask().GetAwaiter().GetResult();}
    }
    private static int VisibleRows(DataGrid grid)
    {
        var viewport=Descendants<ScrollContentPresenter>(grid).First();
        return Descendants<DataGridRow>(grid).Count(row=>{var p=row.TransformToAncestor(viewport).Transform(new Point(0,0));return row.IsVisible&&p.Y>=-0.5&&p.Y+row.ActualHeight<=viewport.ActualHeight+0.5;});
    }
    private static IEnumerable<T> Descendants<T>(DependencyObject root)where T:DependencyObject{
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++){var child=VisualTreeHelper.GetChild(root,i);if(child is T match)yield return match;foreach(var nested in Descendants<T>(child))yield return nested;}
    }
}
