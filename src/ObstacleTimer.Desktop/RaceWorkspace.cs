using System.Windows;
using System.Windows.Controls;

namespace ObstacleTimer.Desktop;

public partial class MainWindow
{
    private readonly PreviewStartRow[][] plannedStarts = [[], []];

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

    private void OpenWorkspace(object sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: string name } && FindName(name) is TabItem tab)
            WorkspaceTabs.SelectedItem = tab;
    }

    private void WorkspaceNavigationChanged(object sender, SelectionChangedEventArgs args)
    {
        if (WorkspaceTabs is not null && WorkspaceNavigation?.SelectedValue is string name &&
            FindName(name) is TabItem tab && WorkspaceTabs.SelectedItem != tab)
        {
            if (tab == MonitorTab) OpenRecordingReview(sender, args);
            else WorkspaceTabs.SelectedItem = tab;
        }
    }

    private void SyncWorkspaceNavigation()
    {
        if (WorkspaceTabs?.SelectedItem is not TabItem tab || WorkspaceNavigation is null || TitleHeading is null)
            return;
        string title = tab.Header?.ToString() ?? tab.Name;
        TitleHeading.Text = title;
        if (!Equals(WorkspaceNavigation.SelectedValue, tab.Name))
            WorkspaceNavigation.SelectedValue = tab.Name;
    }

    private void RefreshWorkspaceOverview()
    {
        SetWorkspaceText(OverviewAthletes, picks.Count.ToString());
        SetWorkspaceText(OverviewGroups, heats.Count.ToString());
        string? chosen = (OverviewHeats.SelectedItem as WorkspaceHeatRow)?.Id;
        var rows = heats.Select(h => new WorkspaceHeatRow(h.Id, h.Name, h.RunIds.Count, HeatNameOf(h.State))).ToArray();
        if (UpdateRows(OverviewHeats, rows) && chosen is not null)
            OverviewHeats.SelectedItem = rows.FirstOrDefault(row => row.Id == chosen);
    }

    private void RefreshWorkspaceDevices(TimingHub.FieldStatus state)
    {
        SetWorkspaceText(OverviewHeat, state.ActiveHeatName ?? "尚无采集组");
        SetWorkspaceText(OverviewDevices, $"Timy3 {(state.TimyOnline ? "在线" : "离线")}  ·  手机 {(state.PhoneOnline ? "在线" : "离线")}");
        SetWorkspaceText(OverviewPending, $"{state.PendingReview} / {state.PendingAdoption}");
    }

    private static void SetWorkspaceText(TextBlock block, string value)
    {
        if (block.Text != value)
            block.Text = value;
    }

    private void OpenOverviewHeat(object sender, RoutedEventArgs args)
    {
        if (OverviewHeats.SelectedItem is not WorkspaceHeatRow row)
        {
            MessageLabel.Text = "请先选中一个比赛组次";
            return;
        }
        selectedHeat = row.Id;
        WorkspaceTabs.SelectedItem = FieldTab;
        Refresh();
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
        DrawPreviewButton.Content = $"全员抽签（{picks.Count} 人）";
        DrawPreviewButton.Visibility = individual ? Visibility.Visible : Visibility.Collapsed;
        DrawPreviewButton.IsEnabled = individual && picks.Count > 0 && flights.All(d=>d.Qualifiers.Count==0);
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
        PersonalPlanning.Visibility = individual ? Visibility.Visible : Visibility.Collapsed;
        DrawHelp.Text=individual?"资格赛随机抽签，由 Timy3 逐人计时。PK 签位依据资格赛排名。":"先男子后女子，按相同组次出发。男女用时相加，各组统一排名，前四队晋级，不足四队留空。";
        FlightBar.Visibility=individual && flights.Length>0?Visibility.Visible:Visibility.Collapsed;
        TeamPlanning.Visibility = individual ? Visibility.Collapsed : Visibility.Visible;
        if (individual)
        {
            var rows = plannedStarts[project];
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
        var entrants = picks.Where(pick => !selectedOnly || pick.Selected).Select(pick => pick.Athlete).ToArray();
        if (entrants.Length == 0)
        {
            MessageLabel.Text = "请先在选手名单中添加参赛人员";
            return;
        }
        if (entrants.Any(a=>a.Division!=""))
        {
            if (flights.Any(d=>d.Qualifiers.Count!=0)) return;
            if (selectedOnly || entrants.Any(a=>a.Division=="")) { MessageLabel.Text="请核对全部选手的小项后全员抽签"; return; }
            plannedStarts[project]=entrants.GroupBy(a=>a.Division).OrderBy(g=>g.Key).SelectMany(g=>
            {
                var members=g.ToArray();
                Random.Shared.Shuffle(members);
                return members.Select((a,i)=>new PreviewStartRow(i+1,a.Bib,a.Name,a.Team,a.Division));
            }).ToArray();
            SaveDrawButton.IsEnabled=true;
            UpdatePlanningPreview();
            return;
        }
        Random.Shared.Shuffle(entrants);
        plannedStarts[project] = entrants.Select((athlete, index) =>
            new PreviewStartRow(index + 1, athlete.Bib, athlete.Name, athlete.Team)).ToArray();
        UpdatePlanningPreview();
        MessageLabel.Text = $"已生成 {entrants.Length} 人随机出发单预览";
    }

    private sealed record WorkspaceHeatRow(string Id, string Name, int Members, string Status);
    private sealed record PreviewStartRow(int Order, string Bib, string Name, string Team, string Division = "");
    private sealed record PreviewBracketRow(int Heat, int Red, int Green, int? Blue, int? Yellow);
}
