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
    private static int checks;
    private static void Check(bool condition,string message){if(!condition){Console.WriteLine("::error::FAIL: "+message);throw new Exception(message);}Console.WriteLine("PASS "+message);checks++;}
    private static void Pump(){var frame=new DispatcherFrame();Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,new Action(()=>frame.Continue=false));Dispatcher.PushFrame(frame);}
    private static void PumpClock(){var frame=new DispatcherFrame();var timer=new DispatcherTimer(DispatcherPriority.Background){Interval=TimeSpan.FromMilliseconds(80)};timer.Tick+=(_,_)=>{timer.Stop();frame.Continue=false;};timer.Start();Dispatcher.PushFrame(frame);}
    [STAThread]
    private static int Main(){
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
                    HeatId = sample.Id, Athlete = new Athlete(Wire.Id(), i.ToString(), $"选手{i}", ""),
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
            Check(fieldSummary.TextWrapping==TextWrapping.NoWrap&&fieldSummary.TextTrimming==TextTrimming.CharacterEllipsis&&
                !fieldSummary.Text.Contains('\n')&&fieldSummary.Text.Contains("采集组 现场回归")&&fieldSummary.Text.Contains("已起跑"),
                "field summary fits a single line with the active group and start state");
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
            Check(Find<TextBlock>("FieldStatusText").Text.Contains("等待手机保存确认"),"stop request is visibly distinct from phone save acknowledgment");
            Check(window.Title.Contains(Find<TextBlock>("CurrentCompetitionLabel").Text),"Windows title shows the current competition");
            var monitor=Find<EmbeddedMonitor>("PhoneMonitor");
            var fullscreen=typeof(EmbeddedMonitor).GetMethod("SetPresentationFullscreen",BindingFlags.NonPublic|BindingFlags.Instance)!;
            var fullscreenSummary=((Grid)monitor.Content).Children.OfType<DockPanel>().Single();
            var fullscreenText=fullscreenSummary.Children.OfType<TextBlock>().Single();
            fullscreen.Invoke(monitor,[true]);
            try
            {
                Check(monitor.PresentationFullscreen&&fullscreenSummary.Visibility==Visibility.Visible&&
                    fullscreenText.Text==fieldSummary.Text&&Equals(fullscreenText.ToolTip,fieldSummary.ToolTip)&&
                    fullscreenText.TextWrapping==TextWrapping.NoWrap&&fullscreenText.TextTrimming==TextTrimming.CharacterEllipsis&&
                    Equals(fullscreenSummary.Children.OfType<Button>().Single().Content,Find<Button>("ReviewTodoButton").Content),
                    "reparented fullscreen monitor keeps the same field summary and review-list button");
            }
            finally { fullscreen.Invoke(monitor,[false]); }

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
            FieldPanelChecks(output);
            HeatManagerChecks(output);
            Console.WriteLine($"{checks} native Windows UI checks passed; simulation only.");return 0;
        }catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
        finally{window.Close();hub.DisposeAsync().AsTask().GetAwaiter().GetResult();app.Shutdown();}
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
            foreach(var size in new[]{(1280d,900d),(1120d,780d)})
            {
                window.Width=size.Item1;window.Height=size.Item2;Settle();
                var visible=grids.Select(VisibleRows).ToArray();
                Console.WriteLine($"LAYOUT {size}: rows={string.Join(',',visible)} gridHeights={string.Join(',',grids.Select(g=>g.ActualHeight))}");
                geometry.Add(new{width=window.ActualWidth,height=window.ActualHeight,rows=visible});Capture($"field-{size.Item1}x{size.Item2}");
                Check(visible.All(n=>n>=4),$"all four panels show at least four full rows at {size.Item1}x{size.Item2} with 100 entrants");
            }
            var search=Find<TextBox>("AthleteSearch");var roster=grids[0];
            search.Text="甲队";Settle();Check(roster.Items.Count==50,"roster search filters by team without replacing the source");
            Click(Find<Button>("SelectVisibleButton"));
            Check(Find<TextBlock>("SelectedAthleteCount").Text=="已选 50 人"&&Descendants<CheckBox>(roster).Any(c=>c.IsChecked==true),"bulk check selects only matching athletes and updates rendered checkboxes");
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
        finally{window.Close();hub.DisposeAsync().AsTask().GetAwaiter().GetResult();}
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
