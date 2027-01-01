using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using ObstacleTimer.Live;
using QRCoder;

namespace ObstacleTimer.Desktop;

public sealed partial class TimingHub
{
    public CheckinBoard CheckinRoster()
    {
        lock(gate)return CheckinBoard.FromDraw(store.ReadCompetitionInformation().Name,Engine.Athletes,Engine.Divisions);
    }
}

public partial class MainWindow
{
    void OpenCheckin(object sender,RoutedEventArgs e)
    {
        try{
            if(hub.Simulation)throw new InvalidOperationException("模拟赛事不上传公网");
            if(!CloudPublisher.ValidKey(CloudKey())&&!ConfigureKey())return;
            using var client=new CheckinClient(hub.Publication.PersistentId(),CloudKey());
            new CheckinWindow(hub,client,summary=>CheckinSummary.Text=summary){Owner=this}.ShowDialog();
        }catch(Exception ex){MessageBox.Show(this,ex.Message,"赛前检录");}
    }
}

public partial class CheckinWindow : Window
{
    readonly TimingHub hub;
    readonly CheckinClient client;
    readonly Action<string> summary;
    readonly DispatcherTimer timer=new(){Interval=TimeSpan.FromSeconds(6)};
    CheckinBoard board=new("",[]);
    string? url;
    bool busy,closed;
    public CheckinWindow(TimingHub hub,CheckinClient client,Action<string> summary)
    {
        this.hub=hub;this.client=client;this.summary=summary;
        InitializeComponent();
        TitleText.Text=hub.ReadCompetitionInformation().Name;
        Apply(board);
        Loaded+=(_,_)=>Refresh(this,new RoutedEventArgs());
        timer.Tick+=(_,_)=>{if(board.Active&&!busy)Refresh(this,new RoutedEventArgs());};
        Closed+=(_,_)=>{closed=true;timer.Stop();};
        Closing+=(_,e)=>{if(busy&&IsEnabled==false)e.Cancel=true;};
        timer.Start();
    }
    static BitmapImage ImageOf(byte[] data)
    {
        using var stream=new MemoryStream(data);
        var img=new BitmapImage();img.BeginInit();img.CacheOption=BitmapCacheOption.OnLoad;
        img.StreamSource=stream;img.EndInit();img.Freeze();return img;
    }
    void Apply(CheckinBoard value)
    {
        if(closed)return;
        board=value;
        string? next=value.Active?client.Url+"#"+value.Access:null;
        if(next!=url){
            url=next;Code.Source=null;
            if(url!=null){
                using var gen=new QRCodeGenerator();
                using var data=gen.CreateQrCode(url,QRCodeGenerator.ECCLevel.M);
                using var qr=new PngByteQRCode(data);
                Code.Source=ImageOf(qr.GetGraphic(8));
            }
        }
        State.Text=value.Active?"检录中":value.Rows.Length==0?"未开启":"已结束";
        Pin.Text=value.Active?"检录口令   "+value.Pin:"";
        EmptyQr.Visibility=value.Active?Visibility.Collapsed:Visibility.Visible;
        Copy.IsEnabled=Stop.IsEnabled=value.Active;
        Sync.Content=value.Active?"同步出发名单":"开启检录";
        Purge.IsEnabled=!value.Active&&value.Rows.Length>0;
        Export.IsEnabled=value.Rows.Any(x=>x.Status=="done");
        var old=Group.SelectedItem as string;
        var options=new[]{"全部组别"}.Concat(value.Rows.Select(x=>x.Division).Distinct()).ToArray();
        if(Group.ItemsSource is not string[] previous||!previous.SequenceEqual(options)){
            Group.ItemsSource=options;Group.SelectedItem=options.Contains(old)?old:options[0];
        }
        ShowRows();
        summary($"检录照片 · {State.Text}    {value.Rows.Count(x=>x.Status=="done")} / {value.Rows.Length}");
    }
    void ShowRows()
    {
        var items=board.Rows.Where(x=>Group.SelectedIndex<=0||x.Division==(string)Group.SelectedItem).ToArray();
        var selected=(People.SelectedItem as CheckinRow)?.Id;
        if(People.ItemsSource is not CheckinRow[] prior||!prior.SequenceEqual(items)){
            People.ItemsSource=items;People.SelectedItem=items.FirstOrDefault(x=>x.Id==selected);
        }
        int done=items.Count(x=>x.Status=="done"), absent=items.Count(x=>x.Status=="absent");
        Counts.Text=$"已拍 {done} / {items.Length}    待拍 {items.Length-done-absent}    缺席 {absent}";
        Meter.Maximum=Math.Max(1,items.Length);Meter.Value=done+absent;
        SetActions();
    }
    void SetActions(){
        bool done=People.SelectedItem is CheckinRow {Status:"done"};
        ViewPhoto.IsEnabled=done;RemovePhoto.IsEnabled=done&&board.Active;
        ReplacePhoto.IsEnabled=board.Active&&People.SelectedItem!=null;
    }
    void Filter(object sender,SelectionChangedEventArgs e){if(People!=null)ShowRows();}
    void SelectRow(object sender,SelectionChangedEventArgs e)=>SetActions();
    async void Run(Func<Task> action,bool silent=false)
    {
        if(busy||closed)return;
        busy=true;if(!silent){IsEnabled=false;Notice.Text="正在处理…";}
        try{
            await action();
            if(!silent&&Notice.Text=="正在处理…")Notice.Text="";
        }catch(Exception ex){Notice.Text=ex is TaskCanceledException?"连接超时，请重试":ex.Message;}
        finally{busy=false;if(!closed)IsEnabled=true;}
    }
    void Refresh(object sender,RoutedEventArgs e)=>Run(async()=>{Apply(await client.Status());Notice.Text="已刷新  "+DateTime.Now.ToString("HH:mm:ss");},true);
    void Publish(object sender,RoutedEventArgs e)=>Run(async()=>{
        var roster=hub.CheckinRoster();
        if(MessageBox.Show(this,$"将已编排的 {roster.Rows.Length} 人的姓名、性别、组别、单位、号码和顺序同步到检录服务。请确认已取得名单和照片采集授权。","开启检录",MessageBoxButton.OKCancel)!=MessageBoxResult.OK)return;
        Apply(await client.Open(roster));Notice.Text="名单已同步";
    });
    void CopyUrl(object sender,RoutedEventArgs e)=>Run(()=>{Clipboard.SetText(url!);Notice.Text="链接已复制，请单独告知口令";return Task.CompletedTask;});
    void End(object sender,RoutedEventArgs e)=>Run(async()=>{
        if(MessageBox.Show(this,"停止本场扫码检录？照片仍可导出。","结束检录",MessageBoxButton.YesNo)==MessageBoxResult.Yes)Apply(await client.Close());
    });
    void ClearRemote(object sender,RoutedEventArgs e)=>Run(async()=>{
        if(MessageBox.Show(this,"永久删除本场云端检录名单和全部照片？请先完成导出。","清除检录",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
        await client.Clear();Apply(new("",[]));Notice.Text="云端检录数据已清除";
    });
    void Download(object sender,RoutedEventArgs e)=>Run(async()=>{
        var dialog=new SaveFileDialog{Filter="照片压缩包|*.zip",FileName="检录照片_"+DateTime.Now.ToString("yyyyMMdd_HHmmss")+".zip"};
        if(dialog.ShowDialog(this)!=true)return;
        Notice.Text="正在下载全部组别…";
        await client.Export(dialog.FileName);Notice.Text="已导出 "+dialog.FileName;
    });
    void PreviewPhoto(object sender,RoutedEventArgs e)=>Run(async()=>{
        var x=(CheckinRow)People.SelectedItem;
        var image=new Image{Source=ImageOf(await client.View(x))};
        new Window{Owner=this,Title=x.Bib+" · "+x.Name,Width=530,Height=610,Content=image,WindowStartupLocation=WindowStartupLocation.CenterOwner}.ShowDialog();
    });
    void Remove(object sender,RoutedEventArgs e)=>Run(async()=>{
        var x=(CheckinRow)People.SelectedItem;
        if(MessageBox.Show(this,"删除 "+x.Bib+" · "+x.Name+" 的检录照片？","删除照片",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)==MessageBoxResult.Yes)
            Apply(await client.Change(x,null));
    });
    void Replace(object sender,RoutedEventArgs e)=>Run(async()=>{
        var x=(CheckinRow)People.SelectedItem;
        var choose=new OpenFileDialog{Title="上传照片 · "+x.Bib+" "+x.Name,Filter="图片|*.jpg;*.jpeg;*.png"};
        if(choose.ShowDialog(this)!=true)return;
        if(x.Status=="done"&&MessageBox.Show(this,"替换 "+x.Bib+" · "+x.Name+" 的照片？","替换照片",MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return;
        var img=new BitmapImage();img.BeginInit();img.CacheOption=BitmapCacheOption.OnLoad;
        img.UriSource=new Uri(choose.FileName);img.DecodePixelWidth=960;img.EndInit();
        var jpeg=new JpegBitmapEncoder{QualityLevel=85};jpeg.Frames.Add(BitmapFrame.Create(img));
        using var buffer=new MemoryStream();jpeg.Save(buffer);
        if(buffer.Length>1048576)throw new IOException("请选用较小的照片");
        Apply(await client.Change(x,buffer.ToArray()));
    });
}
