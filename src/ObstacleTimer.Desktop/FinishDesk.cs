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

    private (string Session,string Heat,string Clip)? pendingReplay;

    private void FollowRecording(Heat? heat,bool active,TimingHub.CaptureStatus? take)
    {
        // Only follow a take observed on this desk. Opening an old heat or returning
        // manually to the camera must not replay an already confirmed recording.
        if(!active || heat==null || !FinishVisible || fieldStatus==null ||
           heat.SessionId!=fieldStatus.SessionId || take?.CaptureId is not {Length:>0} clip)
        {
            pendingReplay=null;
            return;
        }
        var key=(heat.SessionId,heat.Id,clip);
        if(take.State is "starting" or "recording" or "stopping" or "stop-requested" ||
           take.State=="saved" && take.Upload?.State!="confirmed")
        {
            pendingReplay=key;
            return;
        }
        if(take.State=="unknown")return;
        bool open=pendingReplay==key && take.State=="saved" && take.Upload?.State=="confirmed";
        pendingReplay=null;
        if(open && !PhoneMonitor.IsReview)
            _=PhoneMonitor.ShowModeAsync("review",heat.Id,clip);
    }

    private void RefreshCamera(Heat? heat,bool visible)
    {
        var take=fieldStatus?.ActiveCapture;
        bool show=visible && !archiveViewer && !hub.DesktopPreview && VideoRace(heat) &&
            heat!.Id==fieldStatus?.ActiveHeatId && heat.State!=HeatState.Closed;
        bool integrated=visible && !archiveViewer && VideoRace(heat) && !hub.DesktopPreview;
        FollowRecording(heat,show,take);
        SaveFinishFrame.Visibility=integrated?Visibility.Visible:Visibility.Collapsed;
        SaveFinishFrame.IsEnabled=integrated && PhoneMonitor.IsReview && PhoneMonitor.ViewedRecordingId!=null;
        DeskReview.Content=integrated?(heat!.OrderOnly?"回放判名次":"回放判成绩"):"录像回放";
        if(integrated && heat!=null)ShowCaptureStep(heat,show?take:fieldStatus?.ViewedCapture);
        DeskReview.IsEnabled=!integrated || !show || take?.Upload?.State=="confirmed" || heat!.RecordingStopped && take?.State!="saved";
        DeskLive.IsEnabled=!integrated || PhoneMonitor.IsReview;
        DeskReview.Style=(Style)FindResource(integrated && DeskReview.IsEnabled && !PhoneMonitor.IsReview?"WorkspacePrimaryButton":"WorkspaceSecondaryButton");
        DeskReview.FontWeight=integrated && PhoneMonitor.IsReview?FontWeights.Bold:FontWeights.Normal;
        DeskLive.FontWeight=integrated && !PhoneMonitor.IsReview?FontWeights.Bold:FontWeights.Normal;
        bool retry=show && heat is {Mixed:not null,Start:null,RecordingStopped:true,RecordingLive:false,RecordingSaveConfirmed:true}
            && take?.Upload?.State=="confirmed";
        RetryCapture.Visibility=retry?Visibility.Visible:Visibility.Collapsed;
        CameraAction.Visibility=show && !retry?Visibility.Visible:Visibility.Collapsed;
        if(!show || heat==null)return;
        bool stop=take?.State is "recording" or "starting";
        bool saved=take?.Upload?.State=="confirmed";
        CameraAction.Content=take?.State=="unknown" && heat.RecordingStopped?"录制结束":take?.State switch {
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
        int n when Division.UsesQhr(n) => "QHR 资格淘汰轮",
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

    private void ShowVideoStage(Heat heat)
    {
        var (division,match)=BracketEntry(heat);
        VideoDiscipline.Text=heat.Phase==HeatPhase.MixedTeam?"混合团体":"PK 赛";
        VideoRound.Text="";
        if(heat.Mixed is {} leg)
        {
            int groups=leg.Final?1:Math.Max(leg.Group,mixedEntries.Where(t=>t.Age==leg.Age).Select(t=>t.Group).DefaultIfEmpty().Max());
            VideoDivision.Text=leg.Age;
            VideoRound.Text=leg.Final?"决赛":"预赛";
            VideoStage.Text=leg.Women?"第 2 棒 · 女子棒":"第 1 棒 · 男子棒";
            VideoGroup.Text=$"第 {leg.Group} / {groups} 组";
        }
        else if(division!=null && match!=null)
        {
            var rounds=division.Matches.Where(m=>m.Size==match.Size&&m.IsSmallFinal==match.IsSmallFinal).ToList();
            VideoDivision.Text=division.Name;
            var sizes=division.Matches.Select(m=>m.Size).Distinct().ToList();
            VideoRound.Text=$"第 {sizes.IndexOf(match.Size)+1} 轮";
            VideoStage.Text=match.Size switch {
                4=>match.Label,8=>"半决赛 · 8 进 4",16=>"1/4 决赛 · 16 进 8",_=>StageName(match)};
            VideoGroup.Text=$"第 {rounds.IndexOf(match)+1} / {rounds.Count} 组";
        }
        else
        {
            VideoDivision.Text=heat.Name;
            VideoStage.Text="自选组次";
            VideoGroup.Text=$"本组 {heat.RunIds.Count} 人";
        }
    }

    private void ShowCaptureStep(Heat heat,TimingHub.CaptureStatus? take)
    {
        bool pk=heat.OrderOnly;
        bool closed=heat.State==HeatState.Closed;
        bool recording=take?.State=="recording";
        bool ready=take?.Upload?.State=="confirmed";
        string state=closed?"本组已结束":take?.State switch {
            "failed"=>"录像失败","starting"=>"正在开录","recording"=>"●  录像中",
            "stopping" or "stop-requested"=>"保存中","saved" when !ready=>"原片回传中",
            _ when ready=>PhoneMonitor.IsReview?(pk?"名次判读":"成绩判读"):"原片已就绪",
            _ when heat.RecordingLive=>"核对录像状态",_ when heat.RecordingStopped=>"等待原片",_=>"待录像"};
        string action=pk ? (BracketEntry(heat).Match is {Size:>4}?"前 2 名晋级":"按过线顺序判名次")
            : $"终点 {heat.Finishes.Count(f=>!f.Ignored)} / {heat.RunIds.Count}";
        if(closed)action=heat.ClosedWithPending?"仍有待复核记录":pk?"名次已确认":"成绩已确认";
        if(heat.Warning.Length>0 || heat.EvidenceIncomplete)
            action=heat.Warning.Length>0?heat.Warning:"录像证据不完整";
        FinishTitle.Text=state+"    ·    "+action;
        FinishTitle.ToolTip=FinishTitle.Text;
        FinishTitle.Foreground=(System.Windows.Media.Brush)FindResource(
            recording||take?.State=="failed"||heat.EvidenceIncomplete||heat.Warning.Length>0?"StatusError":ready||closed?"StatusOk":"WorkspaceInstrument");
        if(heat.Phase==HeatPhase.MixedTeam)
        {
            bool unstable=!closed && heat.Id==fieldStatus?.ActiveHeatId && !fieldStatus.Sync.StartsWith("可用",StringComparison.Ordinal);
            RoundNotice.Visibility=unstable?Visibility.Visible:Visibility.Collapsed;
            RoundNoticeText.Text=unstable?"对时未就绪":"";
            RoundNotice.Background=(System.Windows.Media.Brush)FindResource("StatusError");
        }
    }

    private sealed record TeamCard(string Team,string Legs,string Total,string Place,string Ink);
    private void ShowTeamCards(Heat heat,MixedSlot leg,MixedResult[] results,RaceRun[] members)
    {
        // Official totals always come from MixedRace. A confirmed leg in an open heat
        // may contribute to a provisional display only, never to seeding or ranking.
        var cards=new List<TeamCard>();
        foreach(var member in members)
        {
            var row=results.FirstOrDefault(r=>(leg.Women?r.Entry.Woman:r.Entry.Man)==member.Athlete.Id);
            if(row==null)continue;
            var time=leg.Final?row.Final:row.Qualifying;
            if(time==null)continue;
            string man=time.Man,woman=time.Woman;
            long? total=time.TotalUs;
            bool interim=false;
            if(heat.State!=HeatState.Closed && !heat.Deleted && heat.ReplacedByHeatId==null)
            {
                string current=member.State is RunState.Dns or RunState.Dnf or RunState.Dsq ?
                    member.State.ToString().ToUpperInvariant():"待确认";
                if(member.State==RunState.Confirmed && member.ElapsedUs is long us && member.Start?.Source!="simulation" &&
                   (member.Start!=null || member.OfficialSource=="manual-entry"))
                {
                    current=MixedRace.Seconds(us);
                    if((leg.Women?time.ManUs:time.WomanUs) is long previous)
                    {
                        total=us+previous;
                        interim=true;
                    }
                }
                if(leg.Women)woman=current;else man=current;
            }
            int? rank=leg.Final?row.Overall:row.Rank;
            string place=rank.HasValue?((leg.Final?row.FinalTie:row.Tie)?"并列 ":"")+$"第 {rank} 名":"";
            bool abnormal=man is "DNS" or "DNF" or "DSQ" || woman is "DNS" or "DNF" or "DSQ";
            string label=total.HasValue?(interim?"暂计 ":"")+MixedRace.Seconds(total.Value)+" 秒":
                time.Total!="—"?time.Total:abnormal?"待裁定":man=="—"||man=="待确认"?"待男子成绩":woman=="—"||woman=="待确认"?"待女子成绩":"待裁定";
            cards.Add(new(row.Entry.Unit,$"男 {man}    女 {woman}",label,place,
                interim?"#945100":total.HasValue?"#006849":"#395677"));
        }
        LegCaption.Text=leg.Final?"决赛 · 秒":"预赛 · 秒";
        UpdateRows(TeamCards,cards.ToArray());
        TeamStrip.Visibility=cards.Count>0?Visibility.Visible:Visibility.Collapsed;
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
        bool competition=visible && video && !archiveViewer;
        StandardHeatHeader.Visibility=competition?Visibility.Collapsed:Visibility.Visible;
        VideoStageBar.Visibility=competition?Visibility.Visible:Visibility.Collapsed;
        TeamStrip.Visibility=Visibility.Collapsed;
        if(competition)ShowVideoStage(heat!);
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
                RoundNotice.Visibility=Visibility.Collapsed;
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
                    if(heat!.Mixed!=null && members[i] is {State:RunState.Confirmed,ElapsedUs:long legUs} member)
                        detail=$"{member.Athlete.Team}   {MixedRace.Seconds(legUs)} 秒";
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
                    var scores=MixedRace.Results(entries,heats,runs);
                    ShowTeamCards(heat,leg,scores,members);
                    if (entries.Length > 0)
                        totals = scores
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
                ShowCaptureStep(heat,heat.Id==fieldStatus?.ActiveHeatId?fieldStatus.ActiveCapture:fieldStatus?.ViewedCapture);
                PhoneMonitor.SetRoster(heat.Id,lines,Array.Empty<FinishLine>());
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
