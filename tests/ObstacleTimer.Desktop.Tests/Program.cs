using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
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
    private static void Check(bool condition,string message){if(!condition)throw new Exception(message);Console.WriteLine("PASS "+message);checks++;}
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
            clockNow+=1_000_000;PumpClock();
            Check(Find<TextBlock>("LiveClockText").Text=="00:01.00","display smoothly fills between USB packets without waiting for list refresh");
            Check(Find<TextBlock>("DeviceClockRaw").Text=="USB原始读数：12:00:00.00"&&Find<TextBlock>("DeviceClockText").Text=="12:00:01.00","raw USB value remains separate from smooth estimated device display");
            hub.Inject("TIMY: 432123450\r");clockNow=hub.GetDeviceClock()!.HostUs;
            // A busy Windows dispatcher can deliver the first render tick after
            // 80ms. Wait for the observable update rather than assuming a deadline.
            var clockDeadline=System.Diagnostics.Stopwatch.StartNew();
            do { PumpClock(); } while(Find<TextBlock>("LiveClockText").Text!="00:12.34"&&clockDeadline.Elapsed<TimeSpan.FromSeconds(3));
            Check(Find<TextBlock>("LiveClockText").Text=="00:12.34",$"USB device sample updates elapsed without a full list refresh (actual={Find<TextBlock>("LiveClockText").Text}, status={Find<TextBlock>("LiveClockStatus").Text})");
            Check(Find<TextBlock>("DeviceClockText").Text=="12:00:12.34"&&Find<TextBlock>("DeviceClockStatus").Text.Contains("Timy3"),"Windows shows the USB device time separately from group elapsed");
            hub.Inject("0002 C0 12:00:02.00 00");Refresh();
            Check(Find<TextBlock>("LiveClockText").Text=="00:12.34","duplicate start and first finish never reset or stop the group live clock");
            var members=Find<DataGrid>("MemberGrid");var finishes=Find<DataGrid>("FinishGrid");var heats=Find<ComboBox>("HeatList");
            members.SelectedIndex=1;finishes.SelectedIndex=0;var member=members.SelectedItem;var finish=finishes.SelectedItem;var heat=heats.SelectedItem;
            var note=Find<TextBox>("StatusNote");note.Text="正在输入的裁判原因";note.CaretIndex=4;
            for(int i=0;i<400;i++)Refresh();
            Check(ReferenceEquals(members.SelectedItem,member)&&ReferenceEquals(finishes.SelectedItem,finish)&&ReferenceEquals(heats.SelectedItem,heat),"400 heartbeat refreshes preserve selection and list item identities");
            Check(note.Text=="正在输入的裁判原因"&&note.CaretIndex==4,"heartbeat never resets typed judge reason or caret");
            Check(Find<Button>("AssignFinishButton").IsEnabled&&!Find<Button>("UndoFinishButton").IsEnabled,"finish actions reflect unbound selection");
            var run=e.Members(h).Last();hub.AssignFinish(h.Id,h.Finishes[0].Id,run.Id,h.Version,"核对号码");Refresh();
            Check(!Find<Button>("AssignFinishButton").IsEnabled&&Find<Button>("UndoFinishButton").IsEnabled,"binding changes atomically update action availability");
            hub.SetStatus(run.Id,RunState.Dnf,"明确未完成");Refresh();
            Check(!Find<Button>("AssignFinishButton").IsEnabled&&Find<Button>("RestoreButton").IsEnabled,"DNF cannot be rebound without explicit restoration");
            var tabs=Descendants<TabControl>(window).Single();tabs.SelectedIndex=1;Pump();window.UpdateLayout();Pump();
            Check(Find<TextBlock>("VisionEmptyState").Visibility==Visibility.Visible,"empty video candidate list has a visible actionable explanation");
            var bmp=new RenderTargetBitmap((int)window.ActualWidth,(int)window.ActualHeight,96,96,PixelFormats.Pbgra32);bmp.Render(window);var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(bmp));using(var file=File.Create(Path.Combine(output,"windows-live-clock.png")))png.Save(file);
            hub.CloseHeatForReview(h.Id,h.Version,"明确保留待复核");Refresh();
            Check(!Find<Button>("CloseGroupButton").IsEnabled&&!Find<Button>("BindVisionButton").IsEnabled&&Find<Button>("ReopenButton").IsEnabled,"closed group disables timing changes and enables explicit reopening");
            Check(Find<TextBlock>("VisionPipelineStatus").Text.Contains("等待保存确认"),"stop request is visibly distinct from phone save acknowledgment");
            Check(window.Title.Contains(Wire.AppVersion),"Windows title uses shared release version");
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
            Console.WriteLine($"{checks} native Windows UI checks passed; simulation only.");return 0;
        }catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
        finally{window.Close();hub.DisposeAsync().AsTask().GetAwaiter().GetResult();app.Shutdown();}
    }
    private static IEnumerable<T> Descendants<T>(DependencyObject root)where T:DependencyObject{
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++){var child=VisualTreeHelper.GetChild(root,i);if(child is T match)yield return match;foreach(var nested in Descendants<T>(child))yield return nested;}
    }
}
