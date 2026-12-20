using System.Windows;
using System.Windows.Controls;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public sealed partial class TimingHub
{
    public void ChangeTeam(string? man,string? woman,int? size=null) => Mutate("teamEntry",()=>
    {
        if (store.ReadCompetitionInformation() is not {SnowboardMixedTeam:true,SnowboardCross:true})
            throw new DomainException("请在赛事设置启用混合团体");
        if (Engine.Heats.Any(h=>!h.Deleted && h.Phase==HeatPhase.MixedTeam))
            throw new DomainException("混合团体已开始，不能改动报名和抽签");
        var teams=Engine.Teams;
        if (size!=null)
        {
            if (size is <1 or >32 || teams.Count==0) throw new DomainException("请添加队伍，并核对每组队数");
            Engine.Teams=teams.GroupBy(t=>t.Age).SelectMany(g=>
            {
                var rows=g.ToArray();
                Random.Shared.Shuffle(rows);
                return rows.Select((t,i)=>t with { Group=i/size.Value+1 });
            }).ToList();
            return true;
        }
        if (woman==null) teams.RemoveAll(t=>t.Man==man);
        else
        {
            var m=Engine.Athletes.Single(a=>a.Id==man);
            var w=Engine.Athletes.Single(a=>a.Id==woman);
            if (m.Team=="" || m.Team!=w.Team || !m.Division.EndsWith("男子") || w.Division!=m.Division.Replace("男子","女子"))
                throw new DomainException("请选择同一单位、同年龄组的一男一女");
            if (teams.Any(t=>t.Man==man || t.Woman==woman)) throw new DomainException("队员已报名");
            if (teams.Count(t=>t.Unit==m.Team)>=2) throw new DomainException("同一参赛单位最多两队，请核对规程");
            teams.Add(new(m.Team,m.Division[..2],m.Id,w.Id,0));
        }
        Engine.Teams=teams.Select(t=>t with {Group=0}).ToList();
        return true;
    });

    public string BeginTeam(string age,int number,TimingProfile profile)=>Mutate("teamStart",()=>
    {
        if (number<1 || !store.ReadCompetitionInformation().SnowboardMixedTeam)
            throw new DomainException("请先启用混合团体并抽签");
        if(Engine.Heats.Any(h=>!h.Deleted && h.Phase==HeatPhase.MixedTeam && h.Mixed==null))
            throw new DomainException("旧版团体记录请继续手动复核，自动赛程需独立赛事");
        return Engine.StartMixed(age,profile).Id;
    });

    public string? ConfirmTeamFinal(string age,string[] men)=>Mutate("mixedFinalConfirmed",()=>
    {
        Engine.ConfirmMixed(age,men);
        return Engine.OnlinePhone==null?null:Engine.StartMixed(age,Engine.Heats.First(h=>h.Mixed?.Age==age).Profile).Id;
    });
}

public partial class MainWindow
{
    private sealed record PersonChoice(string Id,string Text);
    private sealed record PairRow(string Age,string Unit,string Man,string Woman,string Id,int Group,
        string Male,string Female,string Total,string Rank,string FinalMale,string FinalFemale,string FinalTotal,string Overall);
    private MixedEntry[] mixedEntries=[];
    private MixedResult[] mixedResults=[];
    private string MixedAge=>TeamAge.SelectedItem as string??"";

    private void ShowTeams(MixedEntry[] teams)
    {
        mixedEntries=teams;
        if (TeamMan.Items.Count+TeamWoman.Items.Count!=picks.Count)
        {
            var all=picks.Select(p=>p.Athlete).ToArray();
            PersonChoice[] Choices(string sex)=>all.Where(a=>a.Division.EndsWith(sex))
                .Select(a=>new PersonChoice(a.Id,$"{a.Division} {a.Team} {a.Bib} {a.Name}")).ToArray();
            TeamMan.ItemsSource=Choices("男子");
            TeamWoman.ItemsSource=Choices("女子");
        }
        var ages=teams.Select(t=>t.Age).Distinct().ToArray();
        if(!TeamAge.Items.Cast<string>().SequenceEqual(ages))
        {
            var previous=MixedAge;
            TeamAge.ItemsSource=ages;
            TeamAge.SelectedItem=ages.Contains(previous)?previous:ages.FirstOrDefault();
        }
        RefreshTeams();
    }

    private void MixedAgeChanged(object sender,SelectionChangedEventArgs e)
    {
        if(TeamEntries!=null) RefreshTeams();
    }

    private void RefreshTeams()
    {
        var entries=mixedEntries.Where(t=>t.Age==MixedAge).ToArray();
        var lookup=picks.ToDictionary(p=>p.Athlete.Id,p=>p.Athlete);
        string Label(string id)=>lookup[id].Bib+" "+lookup[id].Name;
        string Place(int? rank,bool tie)=>rank==null?"—":rank+(tie?" 并列":"");
        mixedResults=MixedRace.Results(entries,heats,runs);
        UpdateRows(TeamEntries,mixedResults.Select(r=>
        {
            var t=r.Entry;
            return new PairRow(t.Age,t.Unit,Label(t.Man),Label(t.Woman),t.Man,t.Group,
                r.Qualifying.Man,r.Qualifying.Woman,r.Qualifying.Total,Place(r.Rank,r.Tie),
                r.Final?.Man??"",r.Final?.Woman??"",r.Final?.Total??"",Place(r.Overall,r.FinalTie));
        }).ToArray());
        bool locked=heats.Any(h=>h.Phase==HeatPhase.MixedTeam);
        TeamHeading.Text=locked?"混合团体成绩 · 单位为秒":"混合团体报名 · 同单位、同年龄组，一男一女";
        TeamRegistration.Visibility=locked?Visibility.Collapsed:Visibility.Visible;
        TeamDraw.Visibility=locked?Visibility.Collapsed:Visibility.Visible;
        var next=MixedRace.Next(entries,heats);
        var active=heats.LastOrDefault(h=>h.State!=HeatState.Closed);
        if(heats.Any(h=>h.Phase==HeatPhase.MixedTeam && h.Mixed==null))
        {
            TeamStart.Visibility=TeamAdvance.Visibility=Visibility.Collapsed;
            TeamStatus.Text="旧版男女同场记录保留在成绩与历史，请人工复核。新赛程请新建赛事。";
            return;
        }
        bool drawn=entries.Any(t=>t.Group>0);
        bool finals=entries.Any(t=>t.FinalSeed>0);
        bool ready=drawn && !finals && mixedResults.All(r=>!r.Qualifying.Pending);
        TeamAdvance.Visibility=ready?Visibility.Visible:Visibility.Collapsed;
        TeamAdvance.IsEnabled=active==null && mixedResults.Count(r=>r.Rank!=null)>=4;
        TeamStart.Visibility=next!=null || active?.Mixed!=null?Visibility.Visible:Visibility.Collapsed;
        TeamStart.IsEnabled=active==null || active.Mixed!=null;
        TeamStart.Content=active?.Mixed!=null?"返回当前场次":"准备下一场";
        TeamStatus.Text=active?.Mixed?.Label ?? (next!=null?"下一场 · "+next.Label:null) ??
            (!drawn?"同单位、同年龄组一男一女。请先完成全部年龄组报名，再抽签。":
             ready?(TeamAdvance.IsEnabled?"核对预赛名次与异常成绩，确认前四队晋级。晋级线并列由赛事方裁定。":"有效成绩不足四队，请赛事方核定。"):
             finals && mixedResults.All(r=>r.Final?.Pending!=true)?"决赛结束 · 前四名按决赛总用时，其余按预赛成绩。并列和异常请赛事方核定。":
             "请在终点判读中完成待复核成绩。");
    }

    private void ConfirmFinalists()
    {
        var age=MixedAge;
        var results=mixedResults;
        long? cutoff=results[3].Qualifying.TotalUs;
        bool tie=results.Count(r=>r.Qualifying.TotalUs<=cutoff)>4;
        var panel=new StackPanel {Margin=new Thickness(16)};
        panel.Children.Add(new TextBlock {Text=tie?"晋级线并列，请按赛事方裁定勾选至四队。":"核对四支队伍。确认后锁定预赛，决赛重新计时。",TextWrapping=TextWrapping.Wrap});
        var choices=new List<(CheckBox Box,string Id)>();
        var list=new StackPanel();
        panel.Children.Add(new ScrollViewer {Content=list,MaxHeight=300,VerticalScrollBarVisibility=ScrollBarVisibility.Auto});
        foreach(var r in results.Where(r=>r.Qualifying.TotalUs<=cutoff))
        {
            var row=TeamEntries.Items.Cast<PairRow>().Single(p=>p.Id==r.Entry.Man);
            bool fixedPlace=!tie || r.Qualifying.TotalUs<cutoff;
            var box=new CheckBox {Content=$"{row.Unit}　{row.Man} / {row.Woman}　{row.Total} 秒",IsChecked=fixedPlace,
                IsEnabled=!fixedPlace,Margin=new Thickness(4,10,4,10)};
            list.Children.Add(box);
            choices.Add((box,row.Id));
        }
        var confirm=new Button {Content="确认四队晋级，准备男子决赛",Margin=new Thickness(0,10,0,0)};
        panel.Children.Add(confirm);
        var dialog=new Window {Title=age+" · 混合团体晋级",Owner=this,Content=panel,Width=560,
            SizeToContent=SizeToContent.Height,WindowStartupLocation=WindowStartupLocation.CenterOwner};
        string[] Selected()=>choices.Where(c=>c.Box.IsChecked==true).Select(c=>c.Id).ToArray();
        foreach(var c in choices) c.Box.Click+=(_,_)=>confirm.IsEnabled=Selected().Length==4;
        confirm.IsEnabled=!tie;
        confirm.Click+=(_,_)=>dialog.DialogResult=true;
        if(dialog.ShowDialog()!=true) return;
        var id=hub.ConfirmTeamFinal(age,Selected());
        if(id!=null){selectedHeat=id;WorkspaceTabs.SelectedItem=FieldTab;}
    }

    private void ExportTeams()
    {
        var file=new Microsoft.Win32.SaveFileDialog {Filter="Excel CSV|*.csv",FileName=MixedAge+"混合团体成绩.csv"};
        if(file.ShowDialog(this)!=true)return;
        using var output=new System.IO.StreamWriter(file.FileName,false,new System.Text.UTF8Encoding(true));
        void Write(params string[] fields)=>output.WriteLine(string.Join(",",fields.Select(x=>"\""+("=+-@".Contains(x.FirstOrDefault())?"'":"")+x.Replace("\"","\"\"")+"\"")));
        Write("年龄组","组次","单位","男队员","女队员","预赛男","预赛女","预赛总用时","预赛名次","决赛男","决赛女","决赛总用时","最终名次");
        foreach(var r in TeamEntries.Items.Cast<PairRow>().OrderBy(p=>Array.FindIndex(mixedResults,a=>a.Entry.Man==p.Id)))
            Write(r.Age,r.Group.ToString(),r.Unit,r.Man,r.Woman,r.Male,r.Female,r.Total,r.Rank,r.FinalMale,r.FinalFemale,r.FinalTotal,r.Overall);
    }

    private void TeamAction(object sender,RoutedEventArgs e)=>Act(()=>
    {
        var selected=TeamEntries.SelectedItem as PairRow;
        switch (((Button)sender).Tag as string)
        {
            case "add":
                if (TeamMan.SelectedItem is not PersonChoice m || TeamWoman.SelectedItem is not PersonChoice w)
                    throw new DomainException("请选择男女队员");
                hub.ChangeTeam(m.Id,w.Id);
                Refresh();
                TeamAge.SelectedItem=picks.Single(p=>p.Athlete.Id==m.Id).Athlete.Division[..2];
                break;
            case "draw":
                if (!int.TryParse(TeamSize.Text,out int size)) throw new DomainException("请填写每组队数");
                hub.ChangeTeam(null,null,size);
                break;
            case "remove":
                if (selected!=null) hub.ChangeTeam(selected.Id,null);
                break;
            case "export": ExportTeams();break;
            case "advance": ConfirmFinalists();break;
            case "start":
                selectedHeat=heats.LastOrDefault(h=>h.State!=HeatState.Closed && h.Mixed!=null)?.Id ??
                    hub.BeginTeam(MixedAge,1,new(((PrecisionChoice)PrecisionList.SelectedItem).Unit,
                        ((RoundingChoice)RoundingList.SelectedItem).Mode,ProfileConfirmed.IsChecked==true));
                WorkspaceTabs.SelectedItem=FieldTab;
                break;
        }
    });
}
