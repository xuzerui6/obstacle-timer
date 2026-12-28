using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public sealed partial class TimingHub
{
    public void EnterTime(Heat h,RaceRun r,long us,string reason)=>Mutate("manualTime",()=>{
        Engine.EnterTime(h.Id,h.Version,r.Id,r.Revision,us,reason);
        return true;
    });
    public void EnterOrder(Heat h,string[] ids,string reason)=>Mutate("manualOrder",()=>{
        Engine.EnterOrder(h.Id,h.Version,ids,reason);
        return true;
    });
}

public partial class MainWindow
{
    private void EnterScore(object sender,RoutedEventArgs e)
    {
        if(Current is not {} h || h.Phase==HeatPhase.Legacy)
        {
            MessageLabel.Text="请选择已创建的资格赛、PK 或团体组次";
            return;
        }
        var panel=new StackPanel();
        void Label(string s)=>panel.Children.Add(new TextBlock{Text=s,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,8,0,4)});
        Label(h.Name);
        var athletes=h.RunIds.Select(id=>runs.Single(r=>r.Id==id)).ToArray();
        string Person(RaceRun r)=>r.Athlete.Bib+" · "+r.Athlete.Name;
        var person=new ComboBox{ItemsSource=athletes.Select(r=>Person(r)+(r.ElapsedUs is long t?"　原 "+MixedRace.Seconds(t)+" 秒":"")).ToArray(),SelectedIndex=0};
        var time=new TextBox{MaxLength=12};
        var order=new List<ComboBox>();
        if(h.OrderOnly)
        {
            Label("按过线顺序填写整组名次，未完赛选手列在最后。确认后将推进对阵。");
            for(int i=0;i<athletes.Length;i++)
            {
                Label($"本组第 {i+1} 位");
                var box=new ComboBox{ItemsSource=athletes.Select(Person).ToArray()};
                panel.Children.Add(box);
                order.Add(box);
            }
        }
        else
        {
            panel.Children.Add(person);
            Label("补录用时（秒，最多 6 位小数）");
            panel.Children.Add(time);
        }
        Label("修改原因（必填，保留原始记录）");
        var reason=new TextBox{MaxLength=300};
        panel.Children.Add(reason);
        EditDialog(h.OrderOnly?"补录 PK 名次":"补录用时",panel,()=>{
            if(h.OrderOnly)
            {
                if(order.Any(b=>b.SelectedIndex<0) || order.Select(b=>b.SelectedIndex).Distinct().Count()!=order.Count)
                    throw new DomainException("请逐位选择不同的选手");
                hub.EnterOrder(h,order.Select(b=>athletes[b.SelectedIndex].Id).ToArray(),reason.Text);
            }
            else
            {
                var text=time.Text.Trim();
                if(!decimal.TryParse(text,NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var seconds)
                    || seconds is <=0 or >=86400 || text.Contains('.') && text.Split('.')[1].Length>6)
                    throw new DomainException("请以秒填写用时，例如 35.126");
                hub.EnterTime(h,athletes[person.SelectedIndex],(long)(seconds*1000000),reason.Text);
            }
        });
    }
}
