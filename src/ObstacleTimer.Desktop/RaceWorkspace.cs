using ObstacleTimer.Core;
using System.Windows;
using System.Windows.Controls;

namespace ObstacleTimer.Desktop;

public partial class MainWindow
{
    private int draftProject=-1;
    private readonly PreviewStartRow[][] plannedStarts = [[], []];

    private void NavigationBarSizeChanged(object sender, SizeChangedEventArgs args)
    {
        // Leave equal space on both sides of the menu for the 164 DIP brand column.
        if (!args.WidthChanged || WorkspaceNavigation == null) return;
        foreach (ListBoxItem item in WorkspaceNavigation.Items)
        {
            if (args.NewSize.Width < 1060)
                item.Padding = new Thickness(10, 0, 10, 0);
            else
                item.ClearValue(Control.PaddingProperty);
        }
    }

    private void InitializeWorkspace()
    {
        BracketPreviewGrid.ItemsSource = new[]
        {
            new PreviewBracketRow(1, 1, 8, 9, 16),
            new PreviewBracketRow(2, 4, 5, 12, 13),
            new PreviewBracketRow(3, 3, 6, 11, 14),
            new PreviewBracketRow(4, 2, 7, 10, 15)
        };
        WorkspaceTabs.SelectedItem = FieldTab;
        SyncWorkspaceNavigation();
        UpdatePlanningPreview();
    }

    private void WorkspaceNavigationChanged(object sender, SelectionChangedEventArgs args)
    {
        if (WorkspaceTabs is not null && WorkspaceNavigation?.SelectedValue is string name &&
            FindName(name) is TabItem tab && WorkspaceTabs.SelectedItem != tab)
        {
            WorkspaceTabs.SelectedItem = tab;
        }
    }

    private void SyncWorkspaceNavigation()
    {
        if (WorkspaceTabs?.SelectedItem is not TabItem tab || WorkspaceNavigation is null || RosterActions is null)
            return;
        RefreshRosterActions();
        if (!Equals(WorkspaceNavigation.SelectedValue, tab.Name))
            WorkspaceNavigation.SelectedValue = tab.Name;
    }

    private void RefreshRosterActions()
    {
        var tab=WorkspaceTabs.SelectedItem;
        UpdateTimingTools();
        RosterActions.Visibility=tab==RosterTab || (tab==OverviewTab && flights.Length==0 && heats.Count==0) || (tab==FieldTab && picks.Count==0)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private OverviewSection[] overviewData=[];
    private readonly string[] overviewLabels=["全部","进行中","待处理","未开始","已完赛"];

    private void RefreshWorkspaceOverview()
    {
        if(OverviewTab?.IsSelected!=true || OverviewSections==null) return;
        var data=CompetitionOverview.Build(reportInfo,picks.Select(p=>p.Athlete),flights,
            reportInfo.SnowboardMixedTeam?mixedEntries:[],heats,runs,
            fieldStatus?.ActiveCapture?.Upload?.State=="confirmed"?fieldStatus.ActiveHeatId:null);
        // Avoid resetting scroll, focus or a pressed button on an unchanged timer tick.
        bool SameRow(OverviewGroup a,OverviewGroup b) =>
            (a with {Phases=b.Phases})==b && a.Phases.SequenceEqual(b.Phases);
        bool SameSection(OverviewSection a,OverviewSection b) =>
            a.Title==b.Title && a.Headers.SequenceEqual(b.Headers) && a.Groups.Length==b.Groups.Length &&
            a.Groups.Zip(b.Groups,SameRow).All(equal=>equal);
        if(OverviewSections.ItemsSource!=null && data.Length==overviewData.Length &&
           data.Zip(overviewData,SameSection).All(equal=>equal)) return;
        overviewData=data;
        var all=data.SelectMany(section=>section.Groups).ToArray();
        for(int i=0;i<OverviewFilters.Items.Count;i++)
        {
            var item=(ListBoxItem)OverviewFilters.Items[i];
            int count=item.Tag==null?all.Length:all.Count(g=>g.State.ToString()==(string)item.Tag);
            item.Content=$"{overviewLabels[i]}   {count}";
        }
        ShowOverviewFilter();
    }

    private void OverviewFilterChanged(object sender,SelectionChangedEventArgs args)
    {
        if(OverviewSections==null || OverviewTab?.IsSelected!=true) return;
        ShowOverviewFilter();
        OverviewScroll.ScrollToHome();
    }

    private void ShowOverviewFilter()
    {
        var tag=(OverviewFilters.SelectedItem as ListBoxItem)?.Tag as string;
        var visible=overviewData.Select(s=>s with {Groups=s.Groups.Where(g=>tag==null || tag==g.State.ToString()).ToArray()})
            .Where(s=>s.Groups.Length>0).ToArray();
        OverviewSections.ItemsSource=visible;
        OverviewEmpty.Visibility=visible.Length==0?Visibility.Visible:Visibility.Collapsed;
        OverviewEmptyText.Text=overviewData.Length==0?"暂无参赛组别":"当前筛选下暂无组别";
        OverviewEmptyAction.Content=overviewData.Length==0?"选手与队伍":"查看全部";
    }

    private void OverviewEmptyClick(object sender,RoutedEventArgs e)
    {
        if(overviewData.Length==0) WorkspaceTabs.SelectedItem=RosterTab;
        else OverviewFilters.SelectedIndex=0;
    }

    private void OpenOverviewGroup(object sender,RoutedEventArgs args)
    {
        if(sender is not Button {DataContext:OverviewGroup row}) return;
        var active=heats.LastOrDefault(h=>!h.Deleted && h.State!=HeatState.Closed);
        switch(row.Target)
        {
            case OverviewTarget.Bracket:
                OpenBracket(sender,args);
                bracket!.DivisionPicker.SelectedItem=row.Name;
                return;
            case OverviewTarget.Teams:
                PlanningProject.SelectedIndex=2;
                TeamAge.SelectedItem=row.Name;
                WorkspaceTabs.SelectedItem=PlanningTab;
                return;
            case OverviewTarget.Standings when active!=null:
                if(flights.FirstOrDefault(d=>d.Name==row.Name) is {} other) ShowCompetitionReport(2,[other]);
                return;
            case OverviewTarget.Draw:
                PlanningProject.SelectedIndex=reportInfo.SnowboardCross?1:0;
                if(DrawFilters.IsEnabled)
                {
                    DrawAge.SelectedItem=Age(row.Name);
                    DrawSex.SelectedItem=Sex(row.Name);
                }
                WorkspaceTabs.SelectedItem=PlanningTab;
                return;
        }
        if(active!=null && active.Id!=row.HeatId)
        {
            MessageLabel.Text=$"{active.Name} 正在进行，请先结束当前场次";
            return;
        }
        if(!row.Team && flights.Any(d=>d.Name==row.Name)) FieldFlight.SelectedItem=row.Name;
        if(row.HeatId!=null) selectedHeat=row.HeatId;
        if(row.Target==OverviewTarget.Standings)
        {
            OpenQualificationList(sender,args);
            return;
        }
        else WorkspaceTabs.SelectedItem=FieldTab;
        Refresh();
    }

    private static void SetWorkspaceText(TextBlock block, string value)
    {
        if (block.Text != value)
            block.Text = value;
    }

    private void AddFromWorkspaceRoster(object sender, RoutedEventArgs args)
    {
        WorkspaceTabs.SelectedItem = FieldTab;
        OpenAthleteEntry(sender, args);
    }

    private void PlanningProjectChanged(object sender, SelectionChangedEventArgs args)
    {
        if (PlanningDetails is not null)
            UpdatePlanningPreview();
    }

    private void UpdateDrawButtons()
    {
        if (DrawSelectedButton is null) return;
        bool individual = PlanningProject.SelectedIndex is 0 or 1;
        int selected = picks.Count(p => p.Selected);
        DrawFilters.Visibility=individual?Visibility.Visible:Visibility.Collapsed;
        int count=picks.Count(p=>InDraw(p.Athlete.Division));
        DrawPreviewButton.Content = (count==picks.Count?"全员抽签":"按筛选抽签")+$"（{count} 人）";
        DrawPreviewButton.Visibility = individual ? Visibility.Visible : Visibility.Collapsed;
        DrawPreviewButton.IsEnabled = individual && count>0 && flights.Where(d=>InDraw(d.Name)).All(d=>d.Qualifiers.Count==0);
        SaveDrawButton.Visibility = StartSheetActions.Visibility = individual ? Visibility.Visible : Visibility.Collapsed;
        DrawSelectedButton.Content = $"仅抽已勾选（{selected} 人）";
        DrawSelectedButton.Visibility = individual && picks.All(p=>p.Athlete.Division=="") && selected > 0 && selected < picks.Count
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdatePlanningPreview()
    {
        int project = PlanningProject.SelectedIndex;
        bool individual = project is 0 or 1;
        UpdateDrawButtons();
        SaveDrawButton.IsEnabled=individual && draftProject==project;
        PersonalPlanning.Visibility = individual ? Visibility.Visible : Visibility.Collapsed;
        DrawHelp.Text=individual?"":"先男后女 · 合计用时前四晋级";
        FlightBar.Visibility=individual && FlightList.Items.Count>0?Visibility.Visible:Visibility.Collapsed;
        TeamPlanning.Visibility = individual ? Visibility.Collapsed : Visibility.Visible;
        if (individual)
        {
            var rows = plannedStarts[project].Where(r=>InDraw(r.Division)).ToArray();
            DrawPreviewGrid.ItemsSource = rows;
            DrawPreviewHeading.Text = rows.Length == 0 ? "资格赛出发单预览"
                : $"资格赛出发单预览 · {rows.Length} 人";
            if(picks.Any(p=>p.Athlete.Division!=""))
            {
                var empty=RosterImport.EmptyDivisions(picks.Select(p=>p.Athlete));
                if(empty.Length>0) DrawHelp.Text+="　"+string.Join("、",empty)+"无人报名，不生成场次。";
            }
        }
        PlanningDetails.Text = project switch
        {
            0 => "双板个人赛 · 计时资格赛全员随机抽签 · ICR §7502",
            1 => "单板个人赛 · 计时资格赛全员随机抽签 · ICR §5502",
            _ => "混合团体 · Timy3 起跑，录像逐人判读。随机均分，每组默认最多 4 队。"
        };
    }

    private void DrawPreview(object sender, RoutedEventArgs args)
    {
        int project = PlanningProject.SelectedIndex;
        if (project is not (0 or 1))
            return;
        bool selectedOnly = sender == DrawSelectedButton;
        var entrants = picks.Where(pick => InDraw(pick.Athlete.Division) && (!selectedOnly || pick.Selected)).Select(pick => pick.Athlete).ToArray();
        if (entrants.Length == 0)
        {
            MessageLabel.Text = "请先在选手名单中添加参赛人员";
            return;
        }
        if(!selectedOnly && flights.Length==0 && entrants.All(a=>a.Division=="") &&
            heats.Any(h=>!h.Deleted && h.Phase==ObstacleTimer.Core.HeatPhase.Qualification))
        {
            WorkspaceTabs.SelectedItem=FieldTab;
            MessageLabel.Text="已有手动资格赛记录，请结束当前组后点击「开启自动轮转」，保留原成绩接续比赛。";
            return;
        }
        if (!selectedOnly)
        {
            if (flights.Any(d=>InDraw(d.Name) && d.Qualifiers.Count!=0)) return;
            if (entrants.Any(a=>a.Division!="") && entrants.Any(a=>a.Division=="")) { MessageLabel.Text="请核对全部选手的小项后全员抽签"; return; }
            plannedStarts[project]=entrants.GroupBy(a=>a.Division).OrderBy(g=>g.Key).SelectMany(g=>
            {
                var members=g.ToArray();
                Random.Shared.Shuffle(members);
                return members.Select((a,i)=>new PreviewStartRow(i+1,a.Bib,a.Name,a.Team,a.Division==""?"未分组":a.Division,a.Id));
            }).ToArray();
            draftProject=project;
            SaveDrawButton.IsEnabled=true;
            UpdatePlanningPreview();
            return;
        }
        draftProject=-1;
        SaveDrawButton.IsEnabled=false;
        Random.Shared.Shuffle(entrants);
        plannedStarts[project] = entrants.Select((athlete, index) =>
            new PreviewStartRow(index + 1, athlete.Bib, athlete.Name, athlete.Team,"",athlete.Id)).ToArray();
        UpdatePlanningPreview();
        MessageLabel.Text = $"已生成 {entrants.Length} 人随机出发单预览";
    }

    private sealed record PreviewStartRow(int Order, string Bib, string Name, string Team, string Division, string AthleteId);
    private sealed record PreviewBracketRow(int Heat, int Red, int Green, int? Blue, int? Yellow);
}
