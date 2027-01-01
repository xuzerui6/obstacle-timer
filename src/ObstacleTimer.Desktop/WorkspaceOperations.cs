using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public sealed partial class TimingHub
{
    public void DeleteAthletes(Athlete[] selection)
    {
        var ids=selection.Select(a=>a.Id).ToHashSet();
        Mutate("athletesDeleted",()=>
        {
            if(ids.Count==0 || ids.Count!=selection.Length || !selection.ToHashSet().IsSubsetOf(Engine.Athletes))
                throw new DomainException("名单已变更，请重新选择");
            if(Engine.Teams.Any(t=>ids.Contains(t.Man)||ids.Contains(t.Woman)))
                throw new DomainException("所选选手已加入混合团体，请先取消组队");
            var draws=Engine.Divisions.Where(d=>d.Starts.Any(ids.Contains)||d.OriginalStarts.Any(ids.Contains)||d.Seeds.Any(ids.Contains)).ToArray();
            if(Engine.Runs.Any(r=>ids.Contains(r.Athlete.Id)) ||
               draws.Any(d=>d.Qualifiers.Count>0||d.Matches.Count>0||d.Seeds.Length>0))
                throw new DomainException("选手已有计时记录或所在小项已开赛，不能删除");
            BackupWorkspace();
            foreach(var draw in draws)
            {
                draw.Starts=draw.Starts.Where(id=>!ids.Contains(id)).ToArray();
                draw.OriginalStarts=draw.OriginalStarts.Where(id=>!ids.Contains(id)).ToArray();
                if(draw.Starts.Length==0)Engine.Divisions.Remove(draw);
            }
            Engine.Athletes.RemoveAll(a=>ids.Contains(a.Id));
            return ids.ToArray();
        },tx=>store.RemoveRosterRows(ids,tx));
    }

    public void UpdatePerson(Athlete before,Athlete after) => Mutate("athleteUpdated",()=>
    {
        int i=Engine.Athletes.IndexOf(before);
        if(i<0 || after.Id!=before.Id || after.Bib.Length==0 || after.Name.Length==0 ||
           Engine.Athletes.Any(a=>a.Id!=before.Id && a.Bib.Equals(after.Bib,StringComparison.OrdinalIgnoreCase)))
            throw new DomainException("请核对姓名与唯一号码，或刷新名单后重试");
        bool team=Engine.Teams.Any(t=>t.Man==before.Id || t.Woman==before.Id);
        if(Engine.ActiveHeat!=null || team && after.Team!=before.Team ||
            before.Division!=after.Division && (team || Engine.Divisions.Any(d=>d.Starts.Contains(before.Id) || d.Name==after.Division)))
            throw new DomainException("请先结束当前组。已组队不能变更单位，已编排的小项不能直接调组。");
        Engine.Athletes[i]=after;
        foreach(var run in Engine.Runs.Where(r=>r.Athlete.Id==before.Id)) run.Athlete=after;
        return after.Id;
    });
}

public partial class MainWindow
{
    private void ChooseLibrary(object sender,RoutedEventArgs e)
    {
        var app=(App)Application.Current;
        var dialog=new OpenFolderDialog {Title="选择新赛事的根目录（不移动已有赛事）",InitialDirectory=app.CompetitionLibrary};
        if(dialog.ShowDialog(this)==true) Act(()=>{app.SetLibrary(dialog.FolderName); LibraryPath.Text=app.CompetitionLibrary;});
    }

    private bool settingFilters;
    private static string Sex(string name)=>name.EndsWith("男子")?"男子":name.EndsWith("女子")?"女子":"未指定";
    private static string Age(string name)=>Sex(name)=="未指定"?(name==""?"未分组":name):name[..^2];
    private static bool MatchesFilter(ComboBox? box,string value)=>box is not {SelectedIndex:>0} || value==box.SelectedItem as string;
    private bool InDraw(string name)=>MatchesFilter(DrawAge,Age(name)) && MatchesFilter(DrawSex,Sex(name));
    private static void Choices(ComboBox box,string title,IEnumerable<string> values)
    {
        var old=box.SelectedItem as string;
        var items=new[]{title}.Concat(values.Distinct()).ToArray();
        if(box.Items.Cast<string>().SequenceEqual(items)) return;
        box.ItemsSource=items;
        box.SelectedIndex=old!=null?Math.Max(0,box.Items.IndexOf(old)):0;
    }

    private void SetupFilters()
    {
        settingFilters=true;
        var people=picks.Select(p=>p.Athlete);
        foreach(var box in new[]{PersonAge,DrawAge}) Choices(box,"全部组别",people.Select(a=>Age(a.Division)).Order());
        foreach(var box in new[]{PersonSex,DrawSex}) Choices(box,"全部性别",people.Select(a=>Sex(a.Division)));
        Choices(PersonUnit,"全部单位",people.Select(a=>a.Team==""?"未填单位":a.Team).Order());
        settingFilters=false;
        draftProject=-1;
        SaveDrawButton.IsEnabled=false;
        plannedStarts[0]=plannedStarts[1]=[];
        FilterPeople(this,null!);
        UpdatePlanningPreview();
    }

    private void ResetPeople(object sender,RoutedEventArgs e)=>PersonAge.SelectedIndex=PersonSex.SelectedIndex=PersonUnit.SelectedIndex=0;
    private void FilterPeople(object sender,SelectionChangedEventArgs e)
    {
        if(settingFilters || WorkspaceRoster.ItemsSource==null)return;
        WorkspaceRoster.Items.Filter=item=>item is AthletePick {Athlete:var a} &&
            MatchesFilter(PersonAge,Age(a.Division)) && MatchesFilter(PersonSex,Sex(a.Division)) &&
            MatchesFilter(PersonUnit,a.Team==""?"未填单位":a.Team);
        UpdateRosterSelection();
    }

    private bool changingRosterSelection;
    private void UpdateRosterSelection()
    {
        if(WorkspaceRoster?.ItemsSource==null)return;
        int count=WorkspaceRoster.Items.Count;
        int selected=WorkspaceRoster.Items.OfType<AthletePick>().Count(p=>p.Selected);
        PersonCount.Text=$"显示 {count} / {picks.Count} 人";
        SelectRosterButton.IsEnabled=count>0;
        SelectRosterButton.Content=count>0 && count==selected?"取消全选":"全选";
        DeleteRosterButton.IsEnabled=selected>0;
        DeleteRosterButton.Content=selected>0?$"删除已选（{selected}）":"删除已选";
    }

    private void ToggleRosterSelection(object sender,RoutedEventArgs e)
    {
        var visible=WorkspaceRoster.Items.OfType<AthletePick>().ToArray();
        bool select=visible.Any(p=>!p.Selected);
        changingRosterSelection=true;
        try { foreach(var p in visible)p.Selected=select; }
        finally { changingRosterSelection=false; UpdateAthleteSelectionCount(); }
    }

    private void DeleteRosterSelection(object sender,RoutedEventArgs e)
    {
        var selected=WorkspaceRoster.Items.OfType<AthletePick>().Where(p=>p.Selected).Select(p=>p.Athlete).ToArray();
        if(selected.Length==0)return;
        var names=string.Join("、",selected.Take(6).Select(a=>a.Bib+" "+a.Name));
        if(selected.Length>6)names+=" 等";
        if(MessageBox.Show(this,$"确认从本场赛事删除 {selected.Length} 名选手？\n{names}\n\n删除前自动备份，未开赛的出发名单将同步调整。若已开启公网检录，请另行同步名单。",
            "删除选手",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
        try { hub.DeleteAthletes(selected); }
        catch(Exception ex){MessageBox.Show(this,ex.Message,"未删除选手",MessageBoxButton.OK,MessageBoxImage.Warning);return;}
        Refresh();
        MessageLabel.Text=$"已删除 {selected.Length} 名选手";
    }

    private void FilterDraw(object sender,SelectionChangedEventArgs e)
    {
        if(settingFilters)return;
        draftProject=-1;
        SaveDrawButton.IsEnabled=false;
        syncingFlight=true;
        var names=flights.Select(d=>d.Name).Where(InDraw).ToArray();
        FlightList.ItemsSource=names;
        syncingFlight=false;
        if(names.Length>0) FlightList.SelectedItem=names.Contains(Flight?.Name)?Flight!.Name:names[0];
        if(flights.Length==0) plannedStarts[0]=plannedStarts[1]=[];
        UpdatePlanningPreview();
        Refresh();
    }

    private void EditPerson(object sender,RoutedEventArgs e)
    {
        if(WorkspaceRoster.SelectedItem is not AthletePick {Athlete:var a}) {MessageLabel.Text="请先选择选手";return;}
        var panel=new StackPanel();
        TextBox Field(string title,string text)
        {
            panel.Children.Add(new TextBlock{Text=title});
            var box=new TextBox{Text=text,MaxLength=100,Margin=new Thickness(0,3,0,8)};
            panel.Children.Add(box);
            return box;
        }
        var bib=Field("号码",a.Bib);
        var name=Field("姓名",a.Name);
        var team=Field("单位",a.Team);
        var division=Field("组别及性别（例如 甲组男子）",a.Division);
        var code=Field("FIS 编码",a.FisCode);
        var year=Field("出生年份",a.BirthYear?.ToString()??"");
        EditDialog("修改选手",panel,()=>
        {
            var d=division.Text.Trim();
            if(d!=a.Division && d!="" && (Sex(d)=="未指定" || !Age(d).EndsWith("组"))) throw new DomainException("请填写组别和性别，例如乙组女子");
            hub.UpdatePerson(a,a with {Bib=bib.Text.Trim(),Name=name.Text.Trim(),Team=team.Text.Trim(),Division=d,FisCode=code.Text.Trim(),
                BirthYear=year.Text.Trim()==""?null:int.TryParse(year.Text,out int y) && y>=1900 && y<=DateTime.Now.Year?y:throw new DomainException("出生年份无效")});
        });
    }

    private void EditDialog(string title,StackPanel panel,Action save)
    {
        panel.Margin=new Thickness(20);
        var dialog=new Window{Owner=this,Title=title,Width=500,MaxHeight=SystemParameters.WorkArea.Height*.9,
            WindowStartupLocation=WindowStartupLocation.CenterOwner,SizeToContent=SizeToContent.Height,
            Content=new ScrollViewer{Content=panel,VerticalScrollBarVisibility=ScrollBarVisibility.Auto}};
        dialog.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("/ObstacleTimer;component/RaceWorkspaceStyles.xaml",UriKind.Relative)});
        var buttons=new WrapPanel{HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,14,0,0)};
        buttons.Children.Add(new Button{Content="取消",IsCancel=true,Style=(Style)FindResource("WorkspaceSecondaryButton")});
        var confirm=new Button{Content="确认保存"};
        buttons.Children.Add(confirm);
        panel.Children.Add(buttons);
        confirm.Click+=(_,_)=>{
            try { save(); dialog.DialogResult=true; }
            catch(Exception error) {MessageBox.Show(dialog,error.Message,title);}
        };
        if(dialog.ShowDialog()==true) Refresh();
    }
}
