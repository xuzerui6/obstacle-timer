using System.Windows;
using System.Windows.Controls;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public partial class MainWindow
{
    private sealed record FinishLine(string Id, string Identity, string Detail, string Ink);
    private string? finishHeat;
    private bool finishDetails, manualViewer, archiveViewer, viewerActive;
    private bool FinishVisible => FinishDesk?.Visibility == Visibility.Visible && FieldTab?.IsSelected == true;
    private static bool VideoRace(Heat? h) => h?.Phase is HeatPhase.Knockout or HeatPhase.MixedTeam;

    private void ActivateViewer()
    {
        bool active = FinishVisible && !hub.DesktopPreview;
        if (viewerActive == active) return;
        viewerActive = active;
        PhoneMonitor.SetActive(active);
    }

    private void SwitchFinish(object sender, RoutedEventArgs e)
    {
        if (archiveViewer)
        {
            HistoryTab.IsSelected = true;
            return;
        }
        else if (VideoRace(Current)) finishDetails = !finishDetails;
        else manualViewer = false;
        Refresh();
    }

    private async void OpenArchive(object sender, RoutedEventArgs e) =>
        await OpenMonitorAsync("review", null, true);

    private async void PickFinishRunner(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string run } || Current is not {} h || !FinishVisible || archiveViewer) return;
        try
        {
            bool picked = await PhoneMonitor.PickMemberAsync(h.Id, run);
            if (Current?.Id == h.Id) MessageLabel.Text = picked ? "" : "请在本组录像中选择尚未判读的选手。";
        }
        catch (Exception error) { MessageLabel.Text = error.Message; }
    }

    private void UpdateFinishDesk(Heat? heat, RaceRun[] members, ResultRow[] rows)
    {
        bool changed = finishHeat != heat?.Id;
        if (changed)
        {
            finishHeat = heat?.Id;
            finishDetails = manualViewer = archiveViewer = timingToolsOpen = false;
        }
        bool video = VideoRace(heat);
        bool visible = manualViewer || video && !finishDetails;
        FinishSwitch.Visibility = video || manualViewer ? Visibility.Visible : Visibility.Collapsed;
        FinishSwitch.Content = archiveViewer ? "返回历史" : !video ? "返回计时" : visible ? "名单与信号" : "返回判读";
        FinishDesk.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (visible)
        {
            FieldPanels.Visibility = RaceDesk.Visibility = DeskToggle.Visibility = Visibility.Collapsed;
            bool pk = heat?.OrderOnly == true;
            FinishRail.Visibility = video && !archiveViewer ? Visibility.Visible : Visibility.Collapsed;
            FinishTitle.Text = archiveViewer ? "历史录像复核" : video ? "终点判读 · " + heat!.Name : "手机画面与回放";
            FinishHeading.Text = pk ? "PK 本组选手" : "本组运动员";
            if (video && !archiveViewer)
            {
                string[] colors = ["#DC3741","#119654","#3367DC","#EAC324"];
                var match = Flight?.Matches.FirstOrDefault(m => m.HeatId == heat!.Id);
                var lines = rows.Select((r,i) =>
                {
                    int place = int.TryParse(r.Rank, out int n) ? n : 0;
                    string detail = pk ? place > 0 ? $"第 {place} 名" : r.Status :
                        $"{members[i].Athlete.Team}   {(r.Time=="—" ? r.Status : r.Time+" 秒")}";
                    if (pk && match is { Size: > 4 } && place is 1 or 2)
                        detail += match.Order.Length == 0 ? " · 暂列前二" : " · 晋级";
                    return new FinishLine(r.Id, $"#{r.Bib}  {r.Name}", detail, colors[i % colors.Length]);
                }).ToArray();
                if (pk) lines = lines.Zip(rows).OrderBy(pair=>int.TryParse(pair.Second.Rank,out int rank)?rank:int.MaxValue)
                    .Select(pair=>pair.First).ToArray();
                UpdateRows(FinishEntries, lines);
                FinishLine[] totals = [];
                if (heat!.Mixed is {} leg)
                {
                    var entries = mixedEntries.Where(t=>t.Age==leg.Age).ToArray();
                    if (entries.Length > 0)
                        totals = MixedRace.Results(entries,heats,runs)
                            .OrderBy(r=>(leg.Final?r.Overall:r.Rank)??int.MaxValue)
                            .Where(r=>!leg.Final || r.Final!=null).Select(r=>{
                                var score = leg.Final ? r.Final! : r.Qualifying;
                                int? rank = leg.Final ? r.Overall : r.Rank;
                                bool tie = leg.Final ? r.FinalTie : r.Tie;
                                return new FinishLine("",$"{rank?.ToString()??"—"}{(tie?" 并列":"")}  {r.Entry.Unit}  {score.Total}",
                                    $"男 {score.Man}   女 {score.Woman}", "");
                            }).ToArray();
                }
                TeamTotalsHeading.Visibility = totals.Length>0 ? Visibility.Visible : Visibility.Collapsed;
                UpdateRows(FinishTeams,totals);
            }
        }
        UpdateTimingTools();
        ActivateViewer();
        if (changed && video && !hub.DesktopPreview)
        {
            bool replay = heat!.RecordingStopped || heat.State == HeatState.Closed;
            _ = PhoneMonitor.ShowModeAsync(replay ? "review" : "live", heat.Id);
        }
    }
}
