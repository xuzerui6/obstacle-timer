using ObstacleTimer.Core;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ObstacleTimer.Desktop;

public partial class MainWindow
{
    private bool registering, updatingRegistration;
    private sealed record RegistrationRow(string Age,string Unit,string Man,string Woman,string Group,string Id);
    private string[] EntryAges()=>new[]{"甲组","乙组","丙组"}.Concat(picks.Select(p=>Age(p.Athlete.Division))
        .Where(a=>a.EndsWith("组") && a!="未分组")).Distinct().ToArray();

    private void AddFromWorkspaceRoster(object sender,RoutedEventArgs e)
    {
        if(RosterEditor.IsVisible){RosterEditor.Visibility=Visibility.Collapsed;return;}
        if(flights.Length!=0)return;
        RosterAge.ItemsSource=EntryAges();
        RosterAge.SelectedItem=(registering?RegisterAge.SelectedItem:PersonAge.SelectedIndex>0?PersonAge.SelectedItem:null)??"甲组";
        RosterSex.ItemsSource=new[]{"男子","女子"};
        RosterSex.SelectedIndex=PersonSex.SelectedItem as string=="女子"?1:0;
        var unit=registering?RegisterUnit.SelectedItem as string:PersonUnit.SelectedIndex>0?PersonUnit.SelectedItem as string:null;
        RosterUnit.ItemsSource=picks.Select(p=>p.Athlete.Team).Where(t=>t!="").Distinct().Order().ToArray();
        RosterUnit.Text=unit=="未填单位"?"":unit??"";
        RosterName.Clear();RosterNotice.Text="";
        SuggestRosterBib(null,null);
        RosterEditor.Visibility=Visibility.Visible;
        RosterName.Focus();
    }

    private void SuggestRosterBib(object? sender,SelectionChangedEventArgs? e)
    {
        if(RosterSex?.SelectedItem is not string sex||RosterBib==null)return;
        var used=picks.Select(p=>p.Athlete).Where(a=>Sex(a.Division)==sex).Select(a=>a.Bib).ToHashSet();
        int n=1;while(used.Contains(n.ToString()))n++;
        RosterBib.Text=n.ToString();
    }

    private void SaveRosterEntry(object sender,RoutedEventArgs e)
    {
        try
        {
            string age=RosterAge.Text.Trim();
            if(!age.EndsWith("组")||age=="未分组"||RosterSex.SelectedItem is not string sex)
                throw new DomainException("请填写组别并选择性别");
            var a=hub.AddAthlete(RosterBib.Text,RosterName.Text,RosterUnit.Text,age+sex);
            Refresh();
            if(registering){RegisterAge.SelectedItem=age;RegisterUnit.SelectedItem=a.Team;}
            else
            {
                var row=picks.FirstOrDefault(p=>p.Athlete.Id==a.Id);
                if(row!=null){
                    if(!WorkspaceRoster.Items.Contains(row))ResetPeople(sender,e);
                    WorkspaceRoster.SelectedItem=row;WorkspaceRoster.ScrollIntoView(row);
                }
            }
            RosterNotice.Foreground=Brushes.SeaGreen;
            RosterNotice.Text=$"已添加 {a.Bib} · {a.Name} · {a.Division}";
            RosterName.Clear();SuggestRosterBib(null,null);RosterName.Focus();
        }
        catch(Exception error){RosterNotice.Foreground=Brushes.Firebrick;RosterNotice.Text=error.Message;}
    }

    private void ToggleTeamRegistration(object sender,RoutedEventArgs e)
    {
        registering=!registering;
        RosterTeams.Content=registering?"返回选手名单":"混合团体报名";
        RegistrationControls.Visibility=RegisteredTeams.Visibility=registering?Visibility.Visible:Visibility.Collapsed;
        IndividualFilters.Visibility=WorkspaceRoster.Visibility=registering?Visibility.Collapsed:Visibility.Visible;
        RefreshRegistration();
    }

    private void RegistrationFilterChanged(object sender,SelectionChangedEventArgs e)=>RefreshRegistration();
    private void RefreshRegistration()
    {
        if(updatingRegistration||RosterAdd==null)return;
        RosterAdd.IsEnabled=flights.Length==0;
        RosterLock.Text=RosterAdd.IsEnabled?"":"已确认抽签 · 暂停添加选手";
        if(!RosterAdd.IsEnabled)RosterEditor.Visibility=Visibility.Collapsed;
        if(!registering)return;
        updatingRegistration=true;
        try
        {
            static void Fill<T>(ComboBox box,T[] items)
            {
                var previous=box.SelectedItem;
                if(UpdateRows(box,items))
                    box.SelectedIndex=previous!=null&&box.Items.Contains(previous)?box.Items.IndexOf(previous):items.Length==0?-1:0;
            }
            var people=picks.Select(p=>p.Athlete).ToArray();
            var ages=people.Where(a=>Sex(a.Division)!="未指定").Select(a=>Age(a.Division)).Union(mixedEntries.Select(t=>t.Age)).Distinct().ToArray();
            Fill(RegisterAge,ages.Length>0?ages:EntryAges());
            string age=RegisterAge.SelectedItem as string??"";
            var group=people.Where(a=>Age(a.Division)==age && a.Team!="").ToArray();
            Fill(RegisterUnit,group.Select(a=>a.Team).Distinct().Order().ToArray());
            var taken=mixedEntries.SelectMany(t=>new[]{t.Man,t.Woman}).ToHashSet();
            PersonChoice[] Candidates(string sex)=>group.Where(a=>a.Team==RegisterUnit.SelectedItem as string&&Sex(a.Division)==sex&&!taken.Contains(a.Id))
                .Select(a=>new PersonChoice(a.Id,a.Bib+" · "+a.Name)).ToArray();
            Fill(RegisterMan,Candidates("男子"));Fill(RegisterWoman,Candidates("女子"));
            var labels=people.ToDictionary(a=>a.Id,a=>a.Bib+" · "+a.Name);
            var rows=mixedEntries.Where(t=>t.Age==age).Select(t=>new RegistrationRow(t.Age,t.Unit,
                labels[t.Man],labels[t.Woman],t.Group==0?"待抽签":$"第 {t.Group} 组",t.Man)).ToArray();
            UpdateRows(RegisteredTeams,rows);
            bool enabled=reportInfo.SnowboardCross&&reportInfo.SnowboardMixedTeam;
            bool locked=heats.Any(h=>!h.Deleted&&h.Phase==HeatPhase.MixedTeam);
            bool editable=enabled&&!locked;
            RegisterUnit.IsEnabled=RegisterMan.IsEnabled=RegisterWoman.IsEnabled=editable;
            RegisterTeam.IsEnabled=editable&&RegisterMan.Items.Count>0&&RegisterWoman.Items.Count>0;
            RemoveTeamEntry.IsEnabled=editable&&rows.Length>0;
            EnableTeamProject.Visibility=enabled?Visibility.Collapsed:Visibility.Visible;
            PlanRegisteredTeams.Visibility=enabled&&rows.Length>0?Visibility.Visible:Visibility.Collapsed;
            string hint=!enabled?"请先启用单板混合团体":locked?"已开赛，报名锁定":group.Length==0?"请添加带单位的男女选手":
                RegisterTeam.IsEnabled?"":RegisterMan.Items.Count==0&&RegisterWoman.Items.Count==0?"该单位暂无可报名队员":
                RegisterMan.Items.Count==0?"该单位缺少可报名男选手":"该单位缺少可报名女选手";
            RegistrationStatus.Text=$"{age} · 已报名 {rows.Length} 队　{hint}";
        }
        finally{updatingRegistration=false;}
    }

    private bool ConfirmRosterChange(string message)
    {
        if(mixedEntries.Any(t=>t.Group>0))message+="\n修改报名会清除所有组的团体抽签，需重新抽签。";
        return message=="" || MessageBox.Show(this,message.Trim(),"混合团体报名",MessageBoxButton.YesNo,
            MessageBoxImage.Question,MessageBoxResult.No)==MessageBoxResult.Yes;
    }
    private void SaveRegisteredTeam(object sender,RoutedEventArgs e)=>Act(()=>
    {
        if(RegisterMan.SelectedItem is not PersonChoice m||RegisterWoman.SelectedItem is not PersonChoice w)return;
        var unit=RegisterUnit.SelectedItem as string;
        bool extra=mixedEntries.Count(t=>t.Unit==unit)>=2;
        if(!ConfirmRosterChange(extra?$"{unit} 已报名两队，赛事方是否允许超额报名？":""))return;
        hub.ChangeTeam(m.Id,w.Id,approvedExtra:extra);
    });
    private void RemoveRegisteredTeam(object sender,RoutedEventArgs e)=>Act(()=>
    {
        if(RegisteredTeams.SelectedItem is not RegistrationRow row)throw new DomainException("请先选择要移除的队伍");
        if(ConfirmRosterChange($"移除 {row.Unit} · {row.Man} / {row.Woman}？"))hub.ChangeTeam(row.Id,null);
    });
    private void GoTeamSettings(object sender,RoutedEventArgs e)=>WorkspaceTabs.SelectedItem=WorkspaceSettingsTab;
    private void PlanTeams(object sender,RoutedEventArgs e)
    {
        WorkspaceTabs.SelectedItem=PlanningTab;PlanningProject.SelectedIndex=2;
        TeamAge.SelectedItem=RegisterAge.SelectedItem;
    }
}
