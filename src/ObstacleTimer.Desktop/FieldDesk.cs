using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public sealed partial class TimingHub
{
    // Never add device diagnostics to the public spectator snapshot.
    internal TimingImpulse[] UnlinkedTimingSignals()
    {
        lock(gate)
        {
            var used=Engine.Heats.SelectMany(h=>h.Finishes.Select(f=>f.Id)).ToHashSet();
            foreach(var r in Engine.Runs) if(r.Start!=null) used.Add(r.Start.EventId);
            foreach(var h in Engine.Heats) if(h.Start!=null) used.Add(h.Start.EventId);
            return Engine.DeviceImpulses.Where(i=>i.Channel is "C0" or "C0M" or "C1" or "C1M")
                .Where(i=>!used.Contains(i.EventId)).Reverse().ToArray();
        }
    }
}

public partial class MainWindow
{
    private sealed record StartLine(string Slot,string Bib,string Name,string Team,string Status,string Ink);
    private sealed record SignalLine(string HeatId,string Id,string Heat,string Time,string Status,string Note,string Ink);
    private bool detailedTiming;
    private string? deskKey;
    private RaceRun? deskRunner;
    private bool hasStarter;

    private void ToggleDesk(object sender,RoutedEventArgs args)
    {
        detailedTiming=!detailedTiming;
        if(!detailedTiming && fieldStatus?.ActiveHeatId is string active) selectedHeat=active;
        if(enlargedPanel!=null) SetFieldLayout(null);
        Refresh();
    }

    private static string DeskStatus(RaceRun? run) => run?.State switch
    {
        null=>"待出发",RunState.Armed=>"待发令",RunState.Review=>"待复核",
        RunState.Running=>"计时中",RunState.Confirmed=>"已完赛",_=>StateName(run.State)
    };

    private bool timingToolsOpen;

    private void ToggleTimingTools(object sender, RoutedEventArgs args)
    {
        timingToolsOpen = !timingToolsOpen;
        UpdateTimingTools();
    }

    private void UpdateTimingTools()
    {
        if (RaceDesk == null || MoreTiming == null) return;
        bool field = WorkspaceTabs.SelectedItem == FieldTab;
        bool desk = field && RaceDesk.Visibility == Visibility.Visible;
        bool rotating = FlowControls.Visibility == Visibility.Visible && PauseRotation.Visibility == Visibility.Visible;
        bool finish = FinishVisible;
        bool compact = (desk || finish) && !timingToolsOpen;
        // The current PK replay already has an interactive roster. Retain the
        // native roster in live mode, on mismatched clips and after confirmation.
        if (finish && !archiveViewer && Current is { OrderOnly: true } pk)
        {
            bool sameClip = PhoneMonitor.ViewedRecordingId is {Length: >0} id &&
                id == fieldStatus?.ViewedCapture?.CaptureId && fieldStatus.ViewedHeatId == pk.Id;
            FinishRail.Visibility = sameClip && pk.State != HeatState.Closed ? Visibility.Collapsed : Visibility.Visible;
        }
        bool compactPk = finish && compact && !archiveViewer && Current?.OrderOnly == true;
        LocalOnly.Visibility = finish && !archiveViewer && (timingToolsOpen || hub.LocalRecordingOnly)
            ? Visibility.Visible : Visibility.Collapsed;
        DeskReconnect.Visibility = DetectionExtras.Visibility = compactPk ? Visibility.Collapsed : Visibility.Visible;
        if (finish && !archiveViewer && VideoRace(Current))
            FinishSwitch.Visibility = compactPk ? Visibility.Collapsed : Visibility.Visible;
        // Keep the timing profile and start / advancement actions available between flights.
        bool hideSetup = compact && (finish || rotating || Flight == null && Current != null);
        HeatActions.Visibility = archiveViewer ? Visibility.Collapsed : Visibility.Visible;
        MoreTiming.Visibility = !archiveViewer && (desk || finish) ? Visibility.Visible : Visibility.Collapsed;
        MoreTiming.Content = timingToolsOpen ? "收起操作  ▴" : "更多操作  ▾";
        bool overview=WorkspaceTabs.SelectedItem==OverviewTab;
        BroadcastTools.Visibility = compact || overview ? Visibility.Collapsed : Visibility.Visible;
        TimingSummary.Visibility = overview ? Visibility.Collapsed : Visibility.Visible;
        QualityLabel.Visibility = overview && !hub.Simulation && !hub.DesktopPreview ? Visibility.Collapsed : Visibility.Visible;
        FieldActions.Visibility = field && !compact ? Visibility.Visible : Visibility.Collapsed;
        TimingTools.Visibility = hideSetup ? Visibility.Collapsed : Visibility.Visible;
        QualificationAction.Visibility = compact && (rotating || finish) ? Visibility.Collapsed : Visibility.Visible;
        GroupTools.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        CancelAction.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        ArmAction.Visibility = compact && !ArmButton.IsEnabled ? Visibility.Collapsed : Visibility.Visible;
        CloseGroupButton.Visibility = compact && (rotating || !CloseGroupButton.IsEnabled) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RefreshDesk(Heat? heat,ResultRow[] ranking,List<Athlete> athletes)
    {
        var d=Flight;
        bool manual=d==null;
        bool empty=manual && heat==null && HeatPhaseList.SelectedItem is PhaseChoice {Phase:HeatPhase.Qualification};
        bool ready=manual ? empty || heat is {Phase:HeatPhase.Qualification,Deleted:false} :
            d!.Seeds.Length==0 && d.Starts.Length>0 &&
            (heat==null || heat.State==HeatState.Closed || d.Qualifiers.Contains(heat.Id));
        if(ready && fieldStatus?.ActiveHeatId is string active && active!=heat?.Id) detailedTiming=true;
        if(!ready) detailedTiming=false;
        bool show=ready && !detailedTiming && enlargedPanel==null;
        DeskToggle.Visibility=ready?Visibility.Visible:Visibility.Collapsed;
        DeskToggle.Content=show?(manual?"手动编组与信号":"名单与信号"):"返回实时计时";
        RaceDesk.Visibility=show?Visibility.Visible:Visibility.Collapsed;
        FieldPanels.Visibility=show?Visibility.Collapsed:Visibility.Visible;
        FlightStatus.Visibility=show?Visibility.Collapsed:Visibility.Visible;
        if(manual && heat?.Mixed==null) PrepareButton.Visibility=show?Visibility.Collapsed:Visibility.Visible;

        if (!show && !VideoRace(heat) && !manualViewer) timingToolsOpen = false;
        UpdateTimingTools();
        if(!show){deskKey=null;deskRunner=null;return;}

        var pool=heats.Where(h=>h.Phase==HeatPhase.Qualification&&!h.Deleted).ToArray();
        var ids=d?.Qualifiers.ToArray()??pool.Select(h=>h.Id).ToArray();
        var slots=ids.ToHashSet();
        var byHeat=runs.Where(r=>r.HeatId!=null&&slots.Contains(r.HeatId)).ToDictionary(r=>r.HeatId!);
        var roster=athletes.ToDictionary(a=>a.Id);
        var starts=d?.Starts??ids.Select(id=>byHeat.GetValueOrDefault(id)?.Athlete.Id??"").ToArray();
        // The highlighted slot is independent of the selection in the history grid.
        // Use slot indices, not athlete IDs: the second round may use reverse order.
        var open=pool.Where(h=>h.State!=HeatState.Closed).Select(h=>h.Id).ToHashSet();
        int index=Array.FindIndex(ids,id=>open.Contains(id)&&byHeat.TryGetValue(id,out var r)&&!r.IsTerminal);
        if(index<0) index=ids.Length;
        hasStarter=index<starts.Length;
        deskRunner=index<ids.Length?byHeat.GetValueOrDefault(ids[index]):null;
        var current=deskRunner?.Athlete??(hasStarter?roster.GetValueOrDefault(starts[index]):null);
        int perRound=d?.TwoRuns==true?Math.Max(1,d.OriginalStarts.Length):Math.Max(1,starts.Length);
        int end=Math.Min(starts.Length,(index/perRound+1)*perRound);
        var lines=new List<StartLine>();
        for(int i=Math.Max(index+1,ids.Length);i<end;i++)
        {
            var a=roster.GetValueOrDefault(starts[i]);
            bool next=lines.Count==0;
            lines.Add(new((i%perRound+1).ToString(),a?.Bib??"—",a?.Name??"名单缺失",a?.Team??"—",
                next?"下一位":"待出发",next?"#075BB7":"#475F78"));
        }
        UpdateRows(StartOrder,lines.ToArray());
        string key=$"{d?.Name}/{index}/{heat?.Id}";
        if(deskKey!=key)
        {
            deskKey=key;
            StartOrder.UnselectAll();
            if(lines.Count>0) StartOrder.ScrollIntoView(lines[0]);
        }
        StartProgress.Text=hasStarter?$"第 {index%perRound+1} 位 / {perRound}":starts.Length==0||manual?"":"已结束";
        QueueCount.Text=$"本轮剩余 {lines.Count} 人";
        QueueEmpty.Visibility=lines.Count==0?Visibility.Visible:Visibility.Collapsed;
        QueueEmpty.Text=empty?"请导入选手并开启轮转，或手动编组":manual?"手动编组后显示下一位选手":hasStarter?"当前是本轮最后一位":"本轮已结束";
        RunnerName.Text=current!=null?$"#{current.Bib}   {current.Name}":hasStarter?"名单缺失":empty||manual?"等待出发":"本轮已结束";
        RunnerPosition.Text=!hasStarter?"":d?.TwoRuns==true?d.StartLabel(index):$"第 {index+1} 位";
        RunnerTeam.Text=string.Join("   /   ",new[]{d?.Name,current?.Team,d?.Paused==true?"自动轮转暂停":null}.Where(x=>!string.IsNullOrWhiteSpace(x)));
        var last=pool.LastOrDefault(h=>slots.Contains(h.Id)&&byHeat.GetValueOrDefault(h.Id)?.State==RunState.Confirmed);
        var previous=last==null?null:byHeat[last.Id];
        LastTime.Text=previous is {Profile:not null,ElapsedUs:long us}
            ?$"上次确认    #{previous.Athlete.Bib}  {previous.Athlete.Name}   {previous.Profile.Display(us)} 秒":"暂无已确认成绩";
        RefreshRunnerClock();

        var ranked=ranking.Where(row=>row.Rank!="—"&&row.Time!="—").ToArray();
        UpdateRows(DeskRanks,ranked);
        DeskBest.Header=d?.TwoRuns==true?"最佳 / 秒":"用时 / 秒";
        RankCount.Text=$"{(d?.TwoRuns==true?"两轮取最佳   ·   ":"")}{ranked.Length} 人有成绩";
        RanksEmpty.Visibility=ranked.Length==0?Visibility.Visible:Visibility.Collapsed;

        var signals=pool.Where(h=>slots.Contains(h.Id)).Reverse().SelectMany(h=>h.Finishes.AsEnumerable().Reverse()
            .Where(f=>f.Ignored||f.RunId==null)
            .Select(f=>new SignalLine(h.Id,f.Id,h.Name,TimeOfDay(f.Impulse.DeviceTimeUs),
                f.Ignored?"已标记误触":f.Issue.Length>0?"待核验":"待匹配",
                f.Ignored?"保留原始记录，不计入成绩":f.Issue.Length>0?f.Issue:"尚未关联成绩，请核对终点信号",
                f.Ignored?"#B12736":"#914700"))).ToArray();
        var raw=hub.UnlinkedTimingSignals();
        int pending=signals.Count(x=>x.Status!="已标记误触");
        int ignored=signals.Length-pending;
        signals=signals.Concat(raw.Select(x=>new SignalLine("",x.EventId,"全场未关联",
            TimeOfDay(x.DeviceTimeUs),x.Channel+" 未关联","未计入成绩，仅供查验","#914700"))).ToArray();
        var selected=DeskSignals.SelectedItem as SignalLine;
        if(UpdateRows(DeskSignals,signals))
            DeskSignals.SelectedItem=signals.FirstOrDefault(x=>selected!=null&&x.Id==selected.Id&&x.HeatId==selected.HeatId);
        SignalHeight.Height=new GridLength(signals.Length==0?78:signals.Length==1?112:138);
        SignalCount.Text=$"误触 {ignored}     待处理 {pending}     全场未关联 {raw.Length}";
        SignalCount.Foreground=signals.Length==0?(System.Windows.Media.Brush)Application.Current.FindResource("StatusIdle"):(System.Windows.Media.Brush)Application.Current.FindResource("StatusError");
        SignalsEmpty.Visibility=signals.Length==0?Visibility.Visible:Visibility.Collapsed;
        DeskSignals.Visibility=signals.Length==0?Visibility.Collapsed:Visibility.Visible;
    }

    private void RefreshRunnerClock()
    {
        if(RaceDesk?.Visibility!=Visibility.Visible)return;
        var r=deskRunner;
        if(!hasStarter)
        {
            RunnerTime.Text="—";
            RunnerState.Text="空闲";
            RunnerBadge.Background=Brushes.LightSteelBlue;
            RunnerTime.Foreground=Brushes.White;
            RunnerHint.Text="无正在计时的选手";
            return;
        }
        bool running=r is {State:RunState.Running} && r.HeatId==Current?.Id;
        string status=LiveClockStatus.Text;
        bool held=running && !liveClock.IsAdvancing;
        bool pending=running&&Current!.Finishes.Any(f=>!f.Ignored&&f.RunId==null);
        RunnerState.Text=held?"走时待核验":pending?"终点待核验":DeskStatus(r);
        RunnerBadge.Background=held||pending||r?.State is RunState.Dnf or RunState.Dsq or RunState.Dns or RunState.Pending
            ? Brushes.LightSalmon : (Brush)FindResource("RaceGold");
        RunnerTime.Text=running?LiveClockText.Text:
            r==null||r.State is RunState.Armed or RunState.Preparing or RunState.Ready?"00:00.00":"—";
        RunnerTime.Foreground=held?Brushes.LightSalmon:(Brush)FindResource("RaceGold");
        RunnerHint.Text=pending&&!held?"走时仅供参考":running?status:
            r==null?"等待出发":r.IsTerminal?"本次无有效成绩":r.State==RunState.Armed?"等待起跑":"等待裁判操作";
    }

    private void DeskSignalSelected(object sender,SelectionChangedEventArgs args)
    {
        InspectSignal.IsEnabled=DeskSignals.SelectedItem is SignalLine {HeatId.Length:>0};
    }
    private void InspectDeskSignal(object sender,RoutedEventArgs args)
    {
        if(DeskSignals.SelectedItem is not SignalLine line||line.HeatId.Length==0)return;
        if(fieldStatus?.ActiveHeatId is string active && active!=line.HeatId)
        { MessageLabel.Text="正在计时，请在本组结束后核对其他组次。";return; }
        selectedHeat=line.HeatId;
        detailedTiming=true;
        Refresh();
        FinishGrid.SelectedItem=Current?.Id==line.HeatId?FinishGrid.Items.OfType<FinishRow>().FirstOrDefault(x=>x.Id==line.Id):null;
        if(FinishGrid.SelectedItem!=null)FinishGrid.ScrollIntoView(FinishGrid.SelectedItem);
    }
}
