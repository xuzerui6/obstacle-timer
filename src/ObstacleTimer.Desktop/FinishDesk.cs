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

    private bool cameraBusy;
    private async void CameraClick(object sender,RoutedEventArgs e)
    {
        if(cameraBusy || Current is not {} heat || CameraAction.Tag is not ValueTuple<string,string?> target ||
           target.Item1!=heat.Id || archiveViewer)return;
        cameraBusy=true;
        CameraAction.IsEnabled=false;
        try
        {
            MessageLabel.Text="";
            if(target.Item2==null)await PhoneMonitor.ShowModeAsync("live",heat.Id);
            await hub.ControlCameraAsync(heat.Id,target.Item2);
        }
        catch(Exception ex){MessageLabel.Text=ex.Message;}
        finally{cameraBusy=false;Refresh();}
    }

    private void RefreshCamera(Heat? heat,bool visible)
    {
        var take=fieldStatus?.ActiveCapture;
        bool show=visible && !archiveViewer && !hub.DesktopPreview && VideoRace(heat) &&
            heat!.Id==fieldStatus?.ActiveHeatId && heat.State!=HeatState.Closed;
        bool integrated=visible && !archiveViewer && VideoRace(heat) && !hub.DesktopPreview;
        SaveFinishFrame.Visibility=integrated?Visibility.Visible:Visibility.Collapsed;
        SaveFinishFrame.IsEnabled=integrated && PhoneMonitor.IsReview && PhoneMonitor.ViewedRecordingId!=null;
        DeskReview.Content=integrated?"本组回放":"录像回放";
        DeskReview.IsEnabled=!integrated || !show || take?.Upload?.State=="confirmed" || heat!.RecordingStopped && take?.State!="saved";
        DeskLive.IsEnabled=!integrated || PhoneMonitor.IsReview;
        DeskReview.FontWeight=integrated && PhoneMonitor.IsReview?FontWeights.Bold:FontWeights.Normal;
        DeskLive.FontWeight=integrated && !PhoneMonitor.IsReview?FontWeights.Bold:FontWeights.Normal;
        CameraAction.Visibility=show?Visibility.Visible:Visibility.Collapsed;
        if(!show || heat==null)return;
        bool stop=take?.State is "recording" or "starting";
        bool saved=take?.Upload?.State=="confirmed";
        CameraAction.Content=take?.State switch {
            "recording"=>"停止录像", "starting"=>"正在开录", "stopping" or "stop-requested"=>"正在保存",
            "saved"=>saved?"已接收":"原片回传中", "failed"=>"重新录像", _=>"开始录像"};
        CameraAction.Background=(System.Windows.Media.Brush)Application.Current.FindResource(stop?"StatusError":"StatusOk");
        CameraAction.Tag=(heat.Id,stop?take?.CaptureId:null);
        CameraAction.IsEnabled=!cameraBusy && hub.CameraReady(heat.Id) &&
            (take?.State is "recording" or "failed" || take?.State=="unknown" && !heat.RecordingLive && !heat.RecordingStopped);
    }

    private async void SaveFinishFrameClick(object sender,RoutedEventArgs e)
    {
        if(Current is not {} heat || !FinishVisible || archiveViewer)return;
        try
        {
            var (jpeg,pts)=await PhoneMonitor.FrameAsync(heat.Id);
            var name=string.Concat(heat.Name.Split(System.IO.Path.GetInvalidFileNameChars()));
            var dialog=new Microsoft.Win32.SaveFileDialog {
                Title="保存终点截图", DefaultExt=".jpg", Filter="JPEG 图片|*.jpg",
                FileName=$"{name}_终点_{pts}us_{DateTime.Now:yyyyMMdd_HHmmss}.jpg"
            };
            if(dialog.ShowDialog(this)!=true)return;
            await System.IO.File.WriteAllBytesAsync(dialog.FileName,jpeg);
            MessageLabel.Text="截图已保存 · "+System.IO.Path.GetFileName(dialog.FileName);
        }
        catch(Exception ex){MessageLabel.Text=ex.Message;}
    }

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

    private static string StageName(Match match) => match.Size switch
    {
        4 => match.IsSmallFinal ? "小决赛" : "决赛",
        5 or 6 => "QHR 资格淘汰轮",
        _ => $"{match.Size} 进 {match.Size / 2}"
    };

    internal static (string Heading,string Notice) RoundSummary(Division division, Match shown)
    {
        var matches = division.Matches;
        int index = matches.IndexOf(shown);
        bool done = shown.Order.Length > 0;
        bool sameRound(Match m) => m.Size == shown.Size && m.IsSmallFinal == shown.IsSmallFinal;
        var round = matches.Where(sameRound).ToList();
        string stage = StageName(shown);
        string position = round.Count > 1 ? $"  ·  第 {round.IndexOf(shown)+1} / {round.Count} 组" : "";
        string heading = $"{division.Name}  ·  {stage}{position}";
        if (done)
        {
            if (division.Next == null && index == matches.Count-1) return (heading, "本小项已完赛");
            return (heading, round.All(m=>m.Order.Length>0) ? $"{stage} 已结束" : "本组已结束");
        }
        if (index>0 && matches[index-1] is {} prior && prior.Order.Length>0)
            return (heading, sameRound(prior) ? $"第 {prior.Number} 组已结束" : $"{StageName(prior)} 已结束");
        return (heading,"");
    }

    private (Division? Division, Match? Match) BracketEntry(Heat heat)
    {
        var division = flights.FirstOrDefault(d=>d.Matches.Any(m=>m.HeatId==heat.Id));
        return (division,division?.Matches.FirstOrDefault(m=>m.HeatId==heat.Id));
    }

    private void RefreshRound(Heat heat)
    {
        var (division,match)=BracketEntry(heat);
        string notice = heat.State == HeatState.Closed ? "本组已结束" : "";
        if (division!=null && match!=null)
            notice = RoundSummary(division,match).Notice;
        RoundNotice.Background=(System.Windows.Media.Brush)Application.Current.FindResource("StatusOk");
        RoundNoticeText.Text = notice;
        RoundNotice.Visibility = notice.Length>0 ? Visibility.Visible : Visibility.Collapsed;
        FinishTitle.Text = heat.State==HeatState.Closed ? "已确认名次" :
            heat.RecordingLive ? "●  录像中" : !heat.RecordingStopped ? "等待开录" :
            fieldStatus?.ActiveCapture?.Upload?.State=="confirmed" ? "待判名次" : "等待原片";
        FinishTitle.Foreground = heat.RecordingLive ? (System.Windows.Media.Brush)Application.Current.FindResource("StatusError") :
            (System.Windows.Media.Brush)FindResource("WorkspaceInstrument");
    }

    private void ToggleLocalOnly(object sender, RoutedEventArgs args)
    {
        hub.LocalRecordingOnly = LocalOnly.IsChecked == true;
        PhoneMonitor.SetPreviewPaused(hub.LocalRecordingOnly);
        UpdateTimingTools();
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
        if (!video) { LocalOnly.IsChecked = false; hub.LocalRecordingOnly = false; PhoneMonitor.SetPreviewPaused(false); }
        bool visible = manualViewer || video && !finishDetails;
        FinishSwitch.Visibility = video || manualViewer ? Visibility.Visible : Visibility.Collapsed;
        FinishSwitch.Content = archiveViewer ? "返回历史" : !video ? "返回计时" : visible ? "名单与信号" : "返回判读";
        RefreshCamera(heat,visible);
        FinishDesk.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (visible)
        {
            FieldPanels.Visibility = RaceDesk.Visibility = DeskToggle.Visibility = Visibility.Collapsed;
            bool pk = heat?.OrderOnly == true;
            FinishRail.Visibility = video && !archiveViewer && hub.DesktopPreview ? Visibility.Visible : Visibility.Collapsed;
            FinishTitle.Text = archiveViewer ? "历史录像复核" : video ? "终点判读 · " + heat!.Name : "手机画面与回放";
            FinishHeading.Text = pk ? "本组选手" : "本组运动员";
            if (pk && !archiveViewer) RefreshRound(heat!);
            else
            {
                bool unstable = !archiveViewer && heat?.Phase == HeatPhase.MixedTeam &&
                    heat.Id == fieldStatus?.ActiveHeatId && !fieldStatus.Sync.StartsWith("可用",StringComparison.Ordinal);
                RoundNotice.Visibility=unstable ? Visibility.Visible : Visibility.Collapsed;
                if(unstable)
                {
                    RoundNotice.Background=(System.Windows.Media.Brush)Application.Current.FindResource("StatusError");
                    RoundNoticeText.Text="对时未就绪";
                    int stops=heat!.Finishes.Count(f=>!f.Ignored);
                    FinishTitle.Text=$"Timy3 终点 {stops} / {heat.RunIds.Count}";
                    FinishSwitch.Content="名单与信号";
                }
                FinishTitle.ClearValue(TextBlock.ForegroundProperty);
            }
            if (video && !archiveViewer)
            {
                string[] colors = ["#DC3741","#119654","#3367DC","#EAC324"];
                var match = flights.SelectMany(d=>d.Matches).FirstOrDefault(m => m.HeatId == heat!.Id);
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
                PhoneMonitor.SetRoster(heat.Id,lines,totals);
            }
        }
        UpdateTimingTools();
        PhoneMonitor.SetTimingDesk(video && !archiveViewer);
        ActivateViewer();
        if (changed && video && !hub.DesktopPreview)
        {
            bool replay = heat!.State == HeatState.Closed;
            _ = PhoneMonitor.ShowModeAsync(replay ? "review" : "live", heat.Id);
        }
    }
}
