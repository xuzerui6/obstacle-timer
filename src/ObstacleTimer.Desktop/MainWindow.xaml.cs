using System.Diagnostics;
using System.ComponentModel;
using System.Windows.Data;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using ObstacleTimer.Core;
using QRCoder;
namespace ObstacleTimer.Desktop;
public partial class MainWindow : Window
{
    private readonly TimingHub hub;
    private readonly LiveRaceClock liveClock = new(smoothDisplay:true);
    private readonly SmoothedDeviceClock deviceDisplay=new();
    private readonly Func<long> displayNow;
    private readonly DispatcherTimer liveClockTimer, fieldStatusTimer;
    private TimingHub.FieldStatus? fieldStatus;
    private List<RaceRun> runs = [];
    private List<Heat> heats = [];
    private List<AthletePick> picks = [];
    private string? selectedHeat;
    private bool refreshing;
    private bool closingAfterDraft, savingClosingDraft;
    private GroupBox? enlargedPanel;
    private int simulatedNumber;
    private Heat? Current => heats.FirstOrDefault(h => h.Id == selectedHeat);
    private async void OpenCameraOptions(object sender,RoutedEventArgs e)
    {
        await OpenMonitorAsync("review", null, true);
        if(hub.DesktopPreview)return;
        try { await PhoneMonitor.ShowCameraOptionsAsync(); }
        catch(Exception error){ MessageLabel.Text="打开画面设置失败，"+error.Message; }
    }

    private async void OpenLivePreview(object sender, RoutedEventArgs e) =>
        await OpenMonitorAsync("live", null);

    private async void OpenRecordingReview(object sender, RoutedEventArgs e)
    {
        var heat = Current;
        await OpenMonitorAsync("review", archiveViewer || heat?.Phase == HeatPhase.Qualification ? null : heat?.Id, archiveViewer);
    }

    private async Task OpenMonitorAsync(string mode, string? heatId, bool archive = false)
    {
        FieldTab.IsSelected = true;
        archiveViewer = archive;
        manualViewer = archive || !VideoRace(Current);
        finishDetails = false;
        Refresh();
        if (hub.DesktopPreview) return;
        await PhoneMonitor.ShowModeAsync(mode, heatId);
        RefreshCamera(Current,FinishVisible);
    }
    private async void ReloadMonitor(object sender,RoutedEventArgs e)
    {
        if (!hub.DesktopPreview) await PhoneMonitor.ReloadAsync();
    }
    private void MainTabChanged(object sender,SelectionChangedEventArgs e){if(!ReferenceEquals(e.OriginalSource,sender))return;
        if (archiveViewer && FieldTab?.IsSelected != true)
        {
            manualViewer = archiveViewer = false;
            finishHeat = null;
            Refresh();
        }
        ActivateViewer();
        if(TimingSummary!=null&&fieldStatus!=null)RefreshFieldStatus();
        SyncWorkspaceNavigation();
        if (OverviewTab?.IsSelected==true) RefreshWorkspaceOverview();
        if (PrintTab?.IsSelected==true) LoadSheet();
    }
    public MainWindow(TimingHub hub, Func<long>? displayNow = null, bool showCompetitionSettings = false)
    {
        this.hub = hub; this.displayNow = displayNow ?? Wire.NowUs; InitializeComponent();Title="障碍竞速 · "+Wire.AppVersion;
        InitializeWorkspace();
        if (hub.DesktopPreview)
        {
            if (File.Exists(Path.Combine(AppContext.BaseDirectory, "fonts", "NotoSansCJKsc-Regular.otf")))
                FontFamily = new System.Windows.Media.FontFamily(new Uri(AppContext.BaseDirectory), "./fonts/#Noto Sans CJK SC");
            PhoneMonitor.Visibility = Visibility.Collapsed;
            OfflinePreviewHint.Visibility = Visibility.Visible;
            AddressList.IsEnabled = false;
            Title += " · 离线预览";
        }
        PhoneMonitor.Configure(hub.Port,hub.DataDirectory);
        PhoneMonitor.ReplayChanged += RefreshFieldStatus;
        PhoneMonitor.ReviewTodoRequested += () => ShowReviewTodo(this, new RoutedEventArgs());
        MinWidth=Math.Min(MinWidth,SystemParameters.WorkArea.Width);MinHeight=Math.Min(MinHeight,SystemParameters.WorkArea.Height);
        Width=Math.Min(Width,SystemParameters.WorkArea.Width);Height=Math.Min(Height,SystemParameters.WorkArea.Height);
        HeatPhaseList.ItemsSource = new[]
        {
            new PhaseChoice("资格赛 · Timy3", HeatPhase.Qualification),
            new PhaseChoice("PK 赛 · 只录像", HeatPhase.Knockout),
            new PhaseChoice("混合团体 · 计时＋录像", HeatPhase.MixedTeam)
        };
        HeatPhaseList.DisplayMemberPath = nameof(PhaseChoice.Name);
        HeatPhaseList.SelectedIndex = 0;
        PrecisionList.ItemsSource = new[] { new PrecisionChoice("0.01 秒", 10_000), new PrecisionChoice("0.001 秒", 1000), new PrecisionChoice("0.0001 秒", 100), new PrecisionChoice("0.1 秒", 100_000), new PrecisionChoice("1 秒", 1_000_000) };
        PrecisionList.SelectedIndex = 0; RoundingList.ItemsSource = new[]{new RoundingChoice("截取 CUT",RoundingMode.Cut),new RoundingChoice("进位 UP",RoundingMode.Up),new RoundingChoice("四舍五入",RoundingMode.Round)}; RoundingList.SelectedIndex = 0;
        if (!hub.DesktopPreview)
        {
            RefreshAddresses();
        }
        SimulationControls.Visibility = hub.Simulation ? Visibility.Visible : Visibility.Collapsed;
        liveClockTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(20) };
        liveClockTimer.Tick += (_, _) => UpdateLiveClock();
        Closing += async (_, e) =>
        {
            if (closingAfterDraft) return;
            if (savingClosingDraft) { e.Cancel = true; return; }
            if (!PhoneMonitor.BrowserCreated) return;
            e.Cancel = true;
            savingClosingDraft = true;
            try
            {
                // A WebView that is still initializing can finish SaveDraftAsync synchronously.
                // Leave this Closing event before attempting the final Close.
                await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.Normal);
                bool saved = await PhoneMonitor.SaveDraftAsync();
                if (closingAfterDraft) return;
                if (!saved && MessageBox.Show(this,"判读草稿尚未确认写入本机。原片与已保存判读仍保留。是否仍要关闭？","草稿保存未完成",MessageBoxButton.YesNo,MessageBoxImage.Warning)!=MessageBoxResult.Yes) return;
                closingAfterDraft = true;
                Close();
            }
            finally { savingClosingDraft = false; }
        };
        fieldStatusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        fieldStatusTimer.Tick += (_, _) => { RefreshFieldStatus(); RefreshCloudStatus(); };
        Loaded += RestoreCloud;
        hub.Changed += OnChanged;
        Closed += (_, _) => { fieldStatusTimer.Stop(); liveClockTimer.Stop(); hub.Changed -= OnChanged; PhoneMonitor.Dispose(); };
        InitializeCompetitionWorkspace(showCompetitionSettings);
        Refresh();
        fieldStatusTimer.Start();
        liveClockTimer.Start();
    }
    private void FilterAthletes(object sender, TextChangedEventArgs e) => ApplyAthleteFilter();
    private void ApplyAthleteFilter()
    {
        if(AthleteGrid?.ItemsSource==null)return;
        string query=AthleteSearch.Text.Trim();
        CollectionViewSource.GetDefaultView(AthleteGrid.ItemsSource).Filter=item=>item is AthletePick pick &&
            (query.Length==0 || pick.Athlete.Bib.Contains(query,StringComparison.OrdinalIgnoreCase) ||
             pick.Athlete.Name.Contains(query,StringComparison.OrdinalIgnoreCase) || pick.Athlete.Team.Contains(query,StringComparison.OrdinalIgnoreCase));
        UpdateAthleteSelectionCount();
    }
    private void SelectVisibleAthletes(object sender,RoutedEventArgs e)
    {
        foreach(var pick in AthleteGrid.Items.OfType<AthletePick>())pick.Selected=true;
        UpdateAthleteSelectionCount();
    }
    private void ClearAthleteSelection(object sender,RoutedEventArgs e)
    {
        foreach(var pick in picks)pick.Selected=false;
        UpdateAthleteSelectionCount();
    }
    private void AthletePickChanged(object sender,RoutedEventArgs e)=>UpdateAthleteSelectionCount();
    private void UpdateAthleteSelectionCount()
    {
        if(changingRosterSelection)return;
        UpdateRosterSelection();
        UpdateDrawButtons();
        if(SelectedAthleteCount!=null)SelectedAthleteCount.Text=$"已选 {picks.Count(p=>p.Selected)} 人";
    }
    private void ToggleFieldPanel(object sender,RoutedEventArgs e)
    {
        if(sender is not Button button || button.Tag is not string name || FindName(name) is not GroupBox target)return;
        SetFieldLayout(ReferenceEquals(enlargedPanel, target) ? null : target);
    }

    private void RestoreFieldLayout(object sender, RoutedEventArgs e) => SetFieldLayout(null);

    private void FieldLayoutKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Escape || enlargedPanel == null || AthleteEntryPopup.IsOpen) return;
        SetFieldLayout(null);
        e.Handled = true;
    }

    private void SetFieldLayout(GroupBox? target)
    {
        // Keep the original grid sizes, selections and bindings while switching layouts.
        enlargedPanel = target;
        RestoreFieldButton.Visibility = target == null ? Visibility.Collapsed : Visibility.Visible;
        foreach (UIElement child in FieldPanels.Children)
            child.Visibility = target == null || child == target ? Visibility.Visible : Visibility.Collapsed;

        foreach (var panel in new[] { AthletePanel, MemberPanel, FinishPanel, ResultsPanel })
        {
            bool expanded = panel == target;
            Grid.SetRow(panel, !expanded && (panel == FinishPanel || panel == ResultsPanel) ? 2 : 0);
            Grid.SetColumn(panel, !expanded && (panel == MemberPanel || panel == ResultsPanel) ? 2 : 0);
            Grid.SetRowSpan(panel, expanded ? 3 : 1);
            Grid.SetColumnSpan(panel, expanded ? 3 : 1);
            if (panel.Header is StackPanel header)
                foreach (var button in header.Children.OfType<Button>().Where(b => Equals(b.Tag, panel.Name)))
                    button.Content = expanded ? "返回四格" : "放大列表";
        }
        ArrangeFinishPanels(Current?.OrderOnly == true);
    }
    private void ArrangeFinishPanels(bool orderOnly)
    {
        bool automatic=(Current?.Mixed!=null || Flight!=null && Current?.Phase!=HeatPhase.MixedTeam) && enlargedPanel==null;
        if (enlargedPanel==null)
        {
            AthletePanel.Visibility=automatic?Visibility.Collapsed:Visibility.Visible;
            Grid.SetColumn(MemberPanel,automatic?0:2);
            Grid.SetColumnSpan(MemberPanel,automatic?3:1);
        }
        FinishPanel.Visibility = orderOnly || enlargedPanel != null && enlargedPanel != FinishPanel
            ? Visibility.Collapsed : Visibility.Visible;
        bool wide = enlargedPanel == ResultsPanel || orderOnly && enlargedPanel == null;
        Grid.SetColumn(ResultsPanel, wide ? 0 : 2);
        Grid.SetColumnSpan(ResultsPanel, wide ? 3 : 1);
        foreach (var splitter in FieldPanels.Children.OfType<GridSplitter>().Where(s => Grid.GetColumn(s) == 1))
            {
                Grid.SetRowSpan(splitter,automatic?1:orderOnly?1:3);
                Grid.SetRow(splitter,automatic?2:0);
                if (enlargedPanel==null) splitter.Visibility=automatic&&orderOnly?Visibility.Collapsed:Visibility.Visible;
            }
    }
    private void UpdateLiveClock()
    {
        long now = displayNow();
        var deviceClock = hub.GetDeviceClock(Current?.Start);
        if (fieldStatus is not { } state) return;
        var value = liveClock.Read(Current, state.SessionId, now, deviceClock, state.TimyOnline);
        bool pk = Current?.OrderOnly == true;
        LiveClockText.Text = pk ? "—" : value.Text;
        LiveClockStatus.Text = pk ? "只判名次" : value.Status;
        RefreshRunnerClock();
        var currentDevice = hub.GetDeviceClock();
        var smooth=deviceDisplay.Read(state.SessionId,now,currentDevice,state.TimyOnline);
        string deviceText=smooth.DeviceUs.HasValue?LiveRaceClock.FormatDeviceTime(smooth.DeviceUs.Value):"—";
        string deviceStatus=smooth.Status;
        var rawDevice=currentDevice??smooth.Anchor;
        string rawText=rawDevice==null?"USB原始读数：—":"USB原始读数："+LiveRaceClock.FormatDeviceTime(rawDevice.DeviceTimeUs);
        if(DeviceClockRaw.Text!=rawText)DeviceClockRaw.Text=rawText;
        if (DeviceClockText.Text != deviceText) DeviceClockText.Text = deviceText;
        if (DeviceClockStatus.Text != deviceStatus) DeviceClockStatus.Text = deviceStatus;
    }
    private void OnChanged() { if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(Refresh); }
    private void Refresh()
    {
        if (refreshing || switchingCompetition) return; refreshing = true;
        try
        {
            var (snapshot, state) = hub.DesktopRefresh(selectedHeat, ViewedRecordingId);
            ApplyFieldStatus(state);
            runs = snapshot.GetProperty("runs").Deserialize<List<RaceRun>>(Wire.Json)!; heats = snapshot.GetProperty("heats").Deserialize<List<Heat>>(Wire.Json)!;
            var athletes = snapshot.GetProperty("athletes").Deserialize<List<Athlete>>(Wire.Json)!;
            if (!athletes.SequenceEqual(picks.Select(p=>p.Athlete)))
            {
                var marked = picks.Where(p => p.Selected).Select(p => p.Athlete.Id).ToHashSet();
                picks = athletes.Select(a => new AthletePick(a) { Selected = marked.Contains(a.Id) }).ToList();
                foreach(var pick in picks)pick.PropertyChanged+=(_,_)=>UpdateAthleteSelectionCount();
                AthleteGrid.ItemsSource = picks; ApplyAthleteFilter();
                WorkspaceRoster.ItemsSource = new ListCollectionView(picks);
                SetupFilters();
                UpdateDrawButtons();
            }
            RefreshFlight(snapshot);
            // A newly selected division without a start has no current heat. Do not show the previous division's last run.
            if (!heats.Any(h=>h.Id==selectedHeat))
                selectedHeat=heats.LastOrDefault(h=>h.State!=HeatState.Closed)?.Id ?? (Flight==null?heats.LastOrDefault()?.Id:null);
            UpdateHeatList(HeatList);UpdateHeatList(VisionHeatList);
            static void DeviceState(TextBlock label, string value, bool connected)
            {
                SetWorkspaceText(label, value);
                label.Foreground = connected && value != "模拟" ? (System.Windows.Media.Brush)Application.Current.FindResource("StatusOk") :
                    value is "未连接" or "未知" or "模拟" ? (System.Windows.Media.Brush)Application.Current.FindResource("StatusIdle") : (System.Windows.Media.Brush)Application.Current.FindResource("StatusPending");
            }
            DeviceState(UsbStatus, hub.Simulation || hub.DesktopPreview ? "模拟" : state.TimyOnline ? "已连接" : "未连接", state.TimyOnline);
            DeviceState(PhoneUsbAutoStatus, state.PhoneOnline ? "已连接" : state.LostPhone && hub.UsbConnectionHint == "未连接" ? "已断开" : hub.UsbConnectionHint, state.PhoneOnline);
            string syncState = state.PhoneOnline ? state.Sync.Split('·')[0].Trim() : "未连接";
            DeviceState(DeviceSync, syncState, syncState.StartsWith("可用",StringComparison.Ordinal));
            SetWorkspaceText(UsbDetail, hub.UsbAutoStatus);
            SetWorkspaceText(SyncDetail, "时间同步 · " + state.Sync);
            RawLine.Text = hub.LastDeviceLine;
            var h = Current;
            UpdateLiveClock();
            if(h?.Mixed!=null)
            {
                ManualHeatControls.Visibility=PrepareButton.Visibility=Visibility.Collapsed;
                HeatList.Width=250;
            }
            else
            {
                HeatList.Width=104;
                if(Flight==null) ManualHeatControls.Visibility=PrepareButton.Visibility=Visibility.Visible;
            }
            bool qualification = h?.Phase == HeatPhase.Qualification;
            bool groupReview = h?.Phase is HeatPhase.Knockout or HeatPhase.MixedTeam;
            FinishPanelHeading.Text = qualification ? "Timy3 终点记录" : "光电门备份";
            Visibility videoDetail = qualification ? Visibility.Collapsed : Visibility.Visible;
            bool orderOnly = h?.OrderOnly == true;
            HeatRankColumn.Header = orderOnly ? "名次" : "用时排名";
            bool two=qualification && Flight?.TwoRuns==true;
            FieldOne.Visibility=FieldTwo.Visibility=two?Visibility.Visible:Visibility.Collapsed;
            FieldElapsedColumn.Header=two?"最佳 / 秒":"用时 / 秒";
            FieldElapsedColumn.Visibility = orderOnly ? Visibility.Collapsed : Visibility.Visible;
            ArmButton.Visibility = orderOnly ? Visibility.Collapsed : Visibility.Visible;
            if (orderOnly && enlargedPanel == FinishPanel) SetFieldLayout(null);
            ArrangeFinishPanels(orderOnly);
            HeatRankColumn.Visibility = groupReview && !orderOnly ? Visibility.Collapsed : Visibility.Visible;
            FieldSourceColumn.Visibility = videoDetail;
            FieldAdvancement.Visibility = qualification ? Visibility.Visible : Visibility.Collapsed;
            bool hasQualification = heats.Any(heat => !heat.Deleted && heat.Phase == HeatPhase.Qualification);
            ShowQualificationList.Visibility = hasQualification ? Visibility.Visible : Visibility.Collapsed;
            if (hasQualification != hadQualification)
            {
                hadQualification = hasQualification;
                QualificationOnly.IsChecked = hasQualification;
                QualifiedOnly.IsChecked = false;
            }
            var ranking = QualificationRows();
            RefreshDesk(h,ranking,athletes);
            ResultsHeading.Text = qualification ? $"资格赛总排名 · {ranking.Count(row => row.Advancement == "晋级")} 人晋级" : orderOnly ? "PK 过线名次" : "当前采用成绩";
            GroupResults.CanUserSortColumns = !qualification && !orderOnly;
            if (orderOnly) videoDetail = Visibility.Collapsed;
            CandidateColumn.Visibility = ManualColumn.Visibility =
                BackupColumn.Visibility = DeltaColumn.Visibility = ReviewCountColumn.Visibility = videoDetail;
            AssignFinishButton.Content = qualification ? "确认 Timy3 成绩" : "匹配所选号码";
            ArmButton.Content = qualification ? "进入待发令" : h?.RequireRecordingBeforeStart == true ? "录像就绪后待发令" : "进入待发令";
            QualityLabel.Text = hub.DesktopPreview ? "离线预览 · 仅模拟计时" : hub.Simulation ? "模拟模式 · 模拟数据不进入排名" :
                qualification ? "资格赛 · 电子计时" :
                orderOnly ? "录像判名次" : groupReview ? "Timy3 起跑 · 录像判读终点" : "视频精度待核验";
            var members = h == null ? [] : runs.Where(r => r.HeatId == h.Id).ToArray();
            var selectedMembers = MemberGrid.SelectedItems.Cast<ResultRow>().Select(r => r.Id).ToHashSet();
            var memberRows = Rows(members); var memberChanged=UpdateRows(MemberGrid,memberRows);
            UpdateFinishDesk(h,members,memberRows);
            if(memberChanged)foreach (var row in memberRows.Where(r => selectedMembers.Contains(r.Id))) MemberGrid.SelectedItems.Add(row);
            string? selectedEvent = (FinishGrid.SelectedItem as FinishRow)?.Id;
            var finishes = h?.Finishes.Select((f, i) => new FinishRow(f.Id, i + 1, TimeOfDay(f.Impulse.DeviceTimeUs),
                f.Ignored ? "误按（已保留）" : f.RunId != null ? "→ " + runs.First(r => r.Id == f.RunId).Athlete.Bib :
                f.ReviewNote.Length > 0 ? "已核验 · 待匹配" : f.Issue.Length > 0 ? f.Issue : h.Start != null && f.Impulse.DeviceTimeUs < h.Start.DeviceTimeUs ? "待核验跨午夜/回拨" :
                h.Phase == HeatPhase.MixedTeam && f.Impulse.Raw.TrimStart().StartsWith('?') ? "? 核对后匹配" : "待匹配")).ToArray() ?? [];
            if(UpdateRows(FinishGrid,finishes))FinishGrid.SelectedItem = finishes.FirstOrDefault(f => f.Id == selectedEvent) ?? finishes.FirstOrDefault(f => h!.Finishes.First(x => x.Id == f.Id).RunId == null && !h.Finishes.First(x => x.Id == f.Id).Ignored);
            UpdateRows(GroupResults, qualification ? ranking : orderOnly ? memberRows.OrderBy(r => int.TryParse(r.Rank,out int place) ? place : int.MaxValue).ToArray() : memberRows.OrderBy(r=>r.SortUs).ToArray());
            string? chosenRun=(VisionRunner.SelectedItem as ResultRow)?.Id;if(UpdateRows(VisionRunner,memberRows))VisionRunner.SelectedItem=memberRows.FirstOrDefault(r=>r.Id==chosenRun)??memberRows.FirstOrDefault();
            string? chosenVision=(VisionGrid.SelectedItem as VisionRow)?.Id;
            var visionRows=h?.VisionEvents.Select(v=>new VisionRow(v.Id,v.Submission.TrackId.Split('-').Last(),v.RunId==null?"待匹配":runs.First(r=>r.Id==v.RunId).Athlete.Bib,
                v.EstimatedElapsedUs.HasValue?(v.EstimatedElapsedUs.Value/1_000_000m).ToString("F4"):"—",v.Ignored?"已忽略":v.Eligible?"已通过核验":(v.Submission.Origin=="live"?"实时候选 · ":"原片/人工候选 · ")+string.Join("；",v.Reasons),v.Revision)).ToArray()??[];
            if(UpdateRows(VisionGrid,visionRows))VisionGrid.SelectedItem=visionRows.FirstOrDefault(v=>v.Id==chosenVision)??visionRows.FirstOrDefault();
            var diagnostic=snapshot.GetProperty("visionDiagnostics").Deserialize<List<VisionDiagnostic>>(Wire.Json)?.FirstOrDefault(d=>d.HeatId==h?.Id);
            VisionPipelineStatus.Text=h==null?"尚无组次，请配对手机并创建组次":$"{h.Name} · {(h.ClosedWithPending?"已结束，保留待复核":HeatNameOf(h.State))} · 电脑已收候选 {visionRows.Length}";
            if(diagnostic!=null)VisionPipelineStatus.Text+=$"\n{diagnostic.Status} · 采集 {diagnostic.Captured} 帧 / 分析 {diagnostic.Analyzed} 帧 · 可见目标 {diagnostic.People} / 躯干像素 {diagnostic.TorsoPixels} · 本机候选 {diagnostic.Generated} / 已保存 {diagnostic.Saved} · 排队 {diagnostic.Queued}"+(diagnostic.LastError.Length>0?"\n检测错误："+diagnostic.LastError:"");
            VisionEmptyState.Visibility=visionRows.Length==0?Visibility.Visible:Visibility.Collapsed;
            VisionEmptyState.Text="手动复核无需检测躯干。点上方“打开原片手动复核”，选择已同步录像 → 拖动/逐帧 → 选择号码 → 保存人工判读。下方列表仅保留可选的自动检测候选；列表为空不影响手动复核。";
            ExportDraftButton.IsEnabled=visionRows.Length>0;
            int profiles=snapshot.GetProperty("validationProfiles").GetArrayLength();
            ValidationLabel.Text=$"本机 USB 配置标识：{snapshot.GetProperty("rigFingerprint").GetString()}\n已审核配置：{profiles}。完整配置≥100次、最大绝对误差≤10ms；每个事件仍需同步、帧对应、画面和证据核验。";
            string? selectedResult = (ResultsGrid.SelectedItem as ResultRow)?.Id;
            var all = HistoryRows(ranking);
            bool replaced=UpdateRows(ResultsGrid,all);
            UpdateQualificationSheet(all,replaced);
            if(replaced) ResultsGrid.SelectedItem = all.FirstOrDefault(r => r.Id == selectedResult);
            RefreshWorkspaceOverview();
            if(PrintTab.IsSelected) LoadSheet();
            UpdateActionButtons();VisionSelected(this,new SelectionChangedEventArgs(Selector.SelectionChangedEvent,Array.Empty<object>(),Array.Empty<object>()));
            if (hub.LastError.Length > 0) MessageLabel.Text = hub.LastError;
        }
        finally { refreshing = false; }
    }
    private string? ViewedRecordingId => FinishVisible ? PhoneMonitor.ViewedRecordingId : null;

    private void RefreshFieldStatus()
    {
        if (switchingCompetition) return;
        try { ApplyFieldStatus(hub.ReadFieldStatus(selectedHeat, ViewedRecordingId)); }
        catch (Microsoft.Data.Sqlite.SqliteException ex) { MessageLabel.Text = "读取现场状态失败：" + ex.Message; }
    }

    private bool phoneSeen;
    private void ShowPhoneAlert(TimingHub.FieldStatus state)
    {
        phoneSeen |= state.PhoneOnline;
        bool offline = !state.PhoneOnline && (phoneSeen || state.LostPhone);
        var take=state.InterruptedCapture;
        if (!offline && take==null)
        {
            PhoneAlert.Visibility=Visibility.Collapsed;
            return;
        }
        var upload=take?.Upload;
        bool failed=take?.State=="failed";
        PhoneAlert.Background=offline || failed ? (System.Windows.Media.Brush)Application.Current.FindResource("StatusError") : (System.Windows.Media.Brush)Application.Current.FindResource("StatusPending");
        PhoneAlertTitle.Text=offline ? "终点手机已断开" : failed ? "录像需要核查" : "手机已重连 · 录像待确认";
        PhoneAlertDetail.Text=offline ? "请检查 USB 线，解锁手机并保持录像 App 在前台。正在录像时请勿退出 App。"
            : failed ? "请在手机检查原片和补传状态，保留原片。"
            : take?.State=="saved" && upload!=null ? $"电脑已确认 {upload.ConfirmedFiles.Count}/{upload.RequiredFiles} 个文件。请保持连接，勿删除手机原片。"
            : "请在手机上核对录像状态，保留原片。断线期间的计时需复核。";
        PhoneAlert.Visibility=Visibility.Visible;
    }

    private void ApplyFieldStatus(TimingHub.FieldStatus state)
    {
        var previousUpload=fieldStatus?.ActiveCapture?.Upload?.State;
        fieldStatus = state;
        if(!refreshing)RefreshCamera(Current,FinishVisible);
        if(!refreshing && previousUpload!=state.ActiveCapture?.Upload?.State) RefreshWorkspaceOverview();
        ShowPhoneAlert(state);
        string connections = hub.DesktopPreview ? "Timy3 模拟 · 手机未连接" : hub.Simulation ? $"Timy3 模拟 · 手机 {(state.PhoneOnline ? "在线" : "离线")}" :
            $"Timy3 {(state.TimyOnline ? "在线" : "离线")} · 手机 {(state.PhoneOnline ? "在线" : "离线")}";
        string active = state.ActiveHeatId == null ? "采集组 无" : $"采集组 {state.ActiveHeatName}";
        bool showViewed = state.ViewedCapture != null && (state.ViewedHeatId != state.ActiveHeatId || ViewedRecordingId != null);
        string viewed = $"查看 {state.ViewedHeatName ?? "未关联录像"}";
        bool armed = state.ActiveHeatState == HeatState.Armed && state.TimyOnline;
        string arm = heats.Any(h => h.Id == state.ActiveHeatId && h.OrderOnly) ? "PK 只录像" : armed ? "等待发令" : state.ActiveHeatState == HeatState.Running ? "已起跑"
            : state.ArmBlock == null ? "可进入待发令" : "发令受限";
        if (state.ActiveHeatId != null && heats.Any(h=>h.Id==state.ActiveHeatId && h.Phase==HeatPhase.MixedTeam))
        {
            if (state.ActiveCapture?.State is null or "unknown" or "starting" or "failed")
            {
                if (armed) arm = "等待开录后发令";
                if (state.ActiveHeatState == HeatState.Running) arm = "已起跑 · 未确认开录";
            }
        }

        string queue = state.QueuedCaptures is int count ? $"{count} 段" : "未知";
        string tooltip = $"{connections} · 配对凭据 {(state.Paired ? "已签发" : "未签发")}\n同步 {state.Sync} · 队列 {queue}\n{active} · {arm}";
        if (state.ActiveCapture != null) tooltip += $" · {CaptureText(state.ActiveCapture)}";
        if (showViewed) tooltip += $"\n{viewed} · {CaptureText(state.ViewedCapture)}";
        string armDetail = state.ArmBlock ?? "可以进入待发令";
        if (armed) armDetail = "已进入待发令";
        tooltip += $"\n发令准备：{armDetail}\nTimy3 模式、小数位和取整请人工核对";

        string todo = $"待判 {state.PendingReview} ／ 待采用 {state.PendingAdoption}";
        if (!Equals(FieldStatusText.ToolTip, tooltip)) FieldStatusText.ToolTip = tooltip;
        if (!Equals(ReviewTodoButton.Content, todo)) ReviewTodoButton.Content = todo;
        ReviewTodoButton.IsEnabled = state.ReviewList.Count > 0;
        ArmButton.IsEnabled = state.SelectedArmBlock == null;
        ArmButton.ToolTip = state.SelectedArmBlock;
        UpdateTimingTools();
        PhoneMonitor.SetFieldSummary(FieldStatusText.Text, tooltip, todo, ReviewTodoButton.IsEnabled);
    }

    private static string CaptureText(TimingHub.CaptureStatus? capture)
    {
        string label = capture?.State switch
        {
            "starting" => "启动录像", "recording" => "录制中", "stopping" => "手机正在保存",
            "stop-requested" => "已请求停录，等待手机保存确认", "saved" => "手机已保存", "failed" => "录像失败",
            _ => "录像状态未知"
        };
        if (capture?.Upload is not { } upload) return label;
        string receipt = upload.State switch
        {
            "confirmed" => "电脑确认", "verifying" => "已收齐校验中",
            "queued" => "电脑接收未齐", _ => "等待文件回执"
        };
        string? queue = upload.Queue switch { "queued" => "排队", "uploading" => "上传中", "paused" => "已暂停", _ => null };
        return $"{label} · {receipt} {upload.ConfirmedFiles.Count}/{upload.RequiredFiles} · 上传队列 {queue ?? "未知"}";
    }

    private void ShowReviewTodo(object sender, RoutedEventArgs args)
    {
        if (fieldStatus is not { ReviewList.Count: > 0 } state) return;
        var items = new ListBox
        {
            Margin = new Thickness(12),
            ItemsSource = state.ReviewList.Select(row => $"{row.State} · {row.Bib} {row.Name}").ToArray()
        };
        new Window
        {
            Owner = this, Title = $"{state.ViewedHeatName} · 判读待办", Width = 420, Height = 360,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = items
        }.ShowDialog();
    }

    private static bool UpdateRows<T>(ItemsControl control,T[] rows){
        if(control.ItemsSource is IEnumerable<T> current&&current.SequenceEqual(rows))return false;
        control.ItemsSource=rows;return true;
    }
    private void ActionSelectionChanged(object sender,SelectionChangedEventArgs e){if(!refreshing)UpdateActionButtons();}
    private void UpdateActionButtons(){
        if(UseCameraButton==null)return;
        var h=Current;bool reviewable=h is {Deleted:false, ReplacedByHeatId:null};bool editable=reviewable&&h!.State!=HeatState.Closed;
        var member=runs.FirstOrDefault(r=>r.Id==(MemberGrid.SelectedItem as ResultRow)?.Id);
        var runner=runs.FirstOrDefault(r=>r.Id==(VisionRunner.SelectedItem as ResultRow)?.Id);
        var finish=h?.Finishes.FirstOrDefault(f=>f.Id==(FinishGrid.SelectedItem as FinishRow)?.Id);
        var visual=h?.VisionEvents.FirstOrDefault(v=>v.Id==(VisionGrid.SelectedItem as VisionRow)?.Id);
        bool available=runner!=null&&runner.State is not (RunState.Dns or RunState.Dnf or RunState.Dsq or RunState.Cancelled);
        bool qualification = h?.Phase == HeatPhase.Qualification;
        var finishMember = qualification ? runs.Single(r => r.HeatId == h!.Id) : member;
        AutoQualification.Visibility=flights.Length==0 && picks.Count>0 && h?.Mixed==null &&
            HeatPhaseList.SelectedItem is PhaseChoice {Phase:HeatPhase.Qualification} ? Visibility.Visible : Visibility.Collapsed;
        AutoQualification.IsEnabled=fieldStatus?.ActiveHeatId==null;
        AutoQualification.Content=picks.All(p=>p.Athlete.Division=="")?"开启自动轮转":"去抽签开启轮转";
        PrepareButton.IsEnabled=fieldStatus?.ActiveHeatId == null;
        HeatPhaseList.IsEnabled=PrepareButton.IsEnabled;
        bool pkSelected = (HeatPhaseList.SelectedItem as PhaseChoice)?.Phase == HeatPhase.Knockout;
        PrecisionList.IsEnabled = RoundingList.IsEnabled = ProfileConfirmed.IsEnabled = !pkSelected;
        PrepareButton.Content = pkSelected ? "准备本组" : "准备出发";
        RepeatMixedButton.Visibility=h?.Mixed!=null && h.Start!=null && (!FinishVisible||timingToolsOpen) ? Visibility.Visible : Visibility.Collapsed;
        RepeatMixedButton.Content=h?.ReplacedByHeatId!=null ? "原组只读" : "本组重跑";
        RepeatMixedButton.IsEnabled=reviewable && h is {Mixed:not null, Start:not null, RecordingLive:false, RecordingStopped:true}
            && (fieldStatus?.ActiveHeatId==null || fieldStatus.ActiveHeatId==h.Id);
        CloseGroupButton.IsEnabled=CloseGroupButton2.IsEnabled=editable && Flight?.Next?.HeatId!=h?.Id;
        CancelGroupButton.IsEnabled=Flight==null&&editable&&h!.Start==null&&(!h.OrderOnly||!h.RecordingLive&&!h.RecordingStopped);
        BindVisionButton.IsEnabled=editable&&available&&visual is {Ignored:false,RunId:null}&&runner!.VisionEventId==null;
        UndoVisionButton.IsEnabled=editable&&visual?.RunId!=null;
        IgnoreVisionButton.IsEnabled=editable&&visual is {Ignored:false};
        UseBackupButton.IsEnabled=reviewable&&available&&runner!.BackupElapsedUs.HasValue;
        UseCameraButton.IsEnabled=reviewable&&available&&runner!.VisionEventId is {} id&&h!.VisionEvents.Any(v=>v.Id==id&&v.Eligible);
        AssignFinishButton.IsEnabled=reviewable&&finish is {Ignored:false,RunId:null}&&finishMember!=null&&finishMember.FinishEventId==null&&finishMember.State is not (RunState.Dns or RunState.Dnf or RunState.Dsq or RunState.Cancelled);
        UndoFinishButton.IsEnabled=reviewable&&finish?.RunId!=null;
        IgnoreFinishButton.IsEnabled=reviewable&&finish is {RunId:null};
        ReviewFinishButton.IsEnabled=reviewable&&finish is {RunId:null,Ignored:false};
        DnsButton.IsEnabled=DnfButton.IsEnabled=DsqButton.IsEnabled=reviewable&&(qualification||member!=null);
        RestoreButton.IsEnabled=reviewable&&member!=null&&member.State is RunState.Dns or RunState.Dnf or RunState.Dsq or RunState.Cancelled;
        SwapButton.IsEnabled=reviewable&&MemberGrid.SelectedItems.Count==2;
        ReopenButton.IsEnabled=reviewable&&h?.State==HeatState.Closed&&fieldStatus?.ActiveHeatId == null;
        RecordingLostButton.IsEnabled=editable&&!qualification;
        UpdateTimingGuide(h, finishMember, finish);
    }
    private void UpdateHeatList(ComboBox box){
        var options = box == VisionHeatList ? heats.Where(h => h.Phase != HeatPhase.Qualification).ToList() : heats;
        if(!box.Items.OfType<Heat>().Select(h=>(h.Id,h.Name)).SequenceEqual(options.Select(h=>(h.Id,h.Name))))box.ItemsSource=options;
        var target=box.Items.OfType<Heat>().FirstOrDefault(h=>h.Id==selectedHeat);if(!ReferenceEquals(box.SelectedItem,target))box.SelectedItem=target;
    }
    private void ChangeStandings(object sender, RoutedEventArgs e)
    {
        if (IsLoaded) Refresh();
    }

    private bool hadQualification;

    private void OpenQualificationList(object sender, RoutedEventArgs e)
    {
        QualificationOnly.IsChecked = true;
        QualifiedOnly.IsChecked = false;
        WorkspaceTabs.SelectedItem = HistoryTab;
        Refresh();
    }

    private ResultRow[] HistoryRows(ResultRow[] ranking)
    {
        bool qualification = QualificationOnly.IsChecked == true;
        QualificationColumn.Visibility = QualificationOptions.Visibility =
            qualification ? Visibility.Visible : Visibility.Collapsed;
        ResultsGrid.CanUserSortColumns = !qualification;
        if (!qualification)
        {
            HistoryHint.Text = "旧版估算记录保留来源，不进入硬件计时排名。模拟成绩不进入排名。";
            return Rows(runs);
        }

        HistoryHint.Text = ranking.Length == 0
            ? "暂无已确认的 Timy3 资格赛成绩。模拟成绩不进入排名。"
            : Flight!=null ? $"{Flight.Name} · 按已确认的 Timy3 用时排名，晋级名单以赛事方确认为准。" : "当前赛事全部资格赛按已确认的 Timy3 用时排名，同号码取最好成绩。取消勾选资格赛排名可查看全部记录。";
        return QualifiedOnly.IsChecked == true ? ranking.Where(row => row.Advancement == "晋级").ToArray() : ranking;
    }

    private ResultRow[] QualificationRows()
    {
        int quota = int.Parse(((ComboBoxItem)QualificationQuota.SelectedItem).Content.ToString()!, CultureInfo.InvariantCulture);
        var division=Flight;
        QuotaLabel.Visibility=QualificationQuota.Visibility=division==null?Visibility.Visible:Visibility.Collapsed;
        if (division!=null) quota=division.Quota;
        var standings = QualificationPlace.Calculate(heats.Where(h=>division==null || division.Qualifiers.Contains(h.Id)), runs, quota, division);
        bool interim=division!=null && !RoundsClosed(division);
        bool pending=division!=null && !interim && standings.Length<3;
        if(division!=null && !interim && !pending)
        {
            quota=division.Places(standings.Length);
            if(quota!=division.Quota)
                standings=QualificationPlace.Calculate(heats.Where(h=>division.Qualifiers.Contains(h.Id)),runs,quota,division);
        }
        int qualified = standings.Count(p => p.Status == QualificationStatus.Qualified);
        int tied = standings.Count(p => p.Status == QualificationStatus.CutoffTie);
        if (division?.Seeds.Length>0) { qualified=division.Seeds.Length; tied=0; }
        QualificationSummary.Text = (division==null?"":division.Name+" · ")+(pending?$"可编排 {standings.Length} 人 · 待赛事方裁定":interim?$"暂列 {standings.Length} 人":$"可编排 {standings.Length} 人 · {(division!=null && division.Seeds.Length==0?"预计晋级":"当前晋级")} {qualified} 人") +
            (division!=null && !interim && !pending?" · "+Division.Describe(division.Format(standings.Length),standings.Length):"") +
            (tied > 0 ? $" · {tied} 人并列争夺 {quota - qualified} 个名额，待裁定" : "");

        var rows = Rows(standings.Select(p => p.Run), standings);
        var ranked=rows.Select((row, i) => row with
        {

            RoundOne=QualificationPlace.Display(standings[i].First),RoundTwo=QualificationPlace.Display(standings[i].Second),
            Team=standings[i].Run.Athlete.Team,
            FisCode=standings[i].Run.Athlete.FisCode,
            Year=standings[i].Run.Athlete.BirthYear?.ToString()??"",
            Time=QualificationPlace.Display(standings[i].Run),
            Gap=i==0 || standings[i].Run.State==RunState.Dnf?"—":"+"+new TimingProfile(Math.Min(standings[0].Run.Profile!.UnitUs,standings[i].Run.Profile!.UnitUs)).Display(row.SortUs-rows[0].SortUs),
            Advancement = pending?"待裁定":interim?"暂列":division?.Seeds.Length>0 ? (division.Seeds.Contains(standings[i].Run.Athlete.Id)?"晋级":"未晋级") : standings[i].Status switch
            {
                QualificationStatus.Qualified => "晋级",
                QualificationStatus.CutoffTie => "并列待裁定",
                _ => "未晋级"
            }
        }).ToArray();
        if(division?.TwoRuns!=true || interim) return ranked;

        var valid=standings.Select(p=>p.Run.Athlete.Id).ToHashSet();
        var slots=division.Qualifiers.ToHashSet();
        var unranked=runs.Where(r=>r.HeatId!=null && slots.Contains(r.HeatId) && !valid.Contains(r.Athlete.Id))
            .GroupBy(r=>r.Athlete.Id).Where(g=>g.Count()==2 && g.All(r=>r.Start?.Source!="simulation"))
            .Select(g=>
            {
                var legs=g.OrderBy(r=>division.Qualifiers.IndexOf(r.HeatId!)).ToArray();
                var a=legs[0].Athlete;
                return Rows([legs[0]])[0] with { Rank="—",Time="—",Team=a.Team,FisCode=a.FisCode,
                    Year=a.BirthYear?.ToString()??"",Advancement="无有效成绩",
                    RoundOne=QualificationPlace.Display(legs[0]),RoundTwo=QualificationPlace.Display(legs[1]) };
            });
        return ranked.Concat(unranked).ToArray();
    }

    private ResultRow[] Rows(IEnumerable<RaceRun> source, QualificationPlace[]? standings = null)
    {
        var data = source.ToArray();
        var archived = heats.Where(h=>h.ReplacedByHeatId!=null).Select(h=>h.Id).ToHashSet();
        var scoring = archived.Count==0 ? data : data.Where(r=>r.HeatId==null || !archived.Contains(r.HeatId)).ToArray();
        return data.Select((r, index) =>
        {
            var heat=heats.FirstOrDefault(h=>h.Id==r.HeatId);
            bool mixed=heat?.Mixed!=null;
            long? score = mixed ? r.ElapsedUs : r.ElapsedUs.HasValue ? r.Profile?.Round(r.ElapsedUs.Value) ?? r.ElapsedUs.Value : null;
            var nativeReview=hub.LatestNativeReview(r.Id);
            string rank = (standings?[index].Rank ?? RaceEngine.RankOf(r, scoring))?.ToString(CultureInfo.InvariantCulture) ?? "—";
            return new ResultRow(r.Id, heat == null ? "旧版估算" : heat.Name + (heat.ReplacedByHeatId!=null ? "（重跑前）" : ""), heat?.ReplacedByHeatId!=null ? "—" : rank, r.Athlete.Bib, r.Athlete.Name,
                StateName(r.State), mixed && r.ElapsedUs is long raw ? ScoreDisplay.Seconds(raw) : r.ElapsedUs.HasValue ? r.Profile?.Display(r.ElapsedUs.Value) ?? (r.ElapsedUs.Value / 1_000_000m).ToString("F2") : "—",
                r.Revision, r.Quality, (r.Reviews.Count+hub.NativeReviewCount(r.Id)).ToString(), score ?? long.MaxValue,
                VideoTime(r), r.BackupElapsedUs.HasValue?(r.BackupElapsedUs.Value/1_000_000m).ToString("F4"):"—", DeltaTime(r),
                r.OfficialSource=="manual-entry"?"手动补录":r.TimingMethod=="video-order"?"录像判名次":r.OfficialSource switch { "manual-video"=>r.Revisions.LastOrDefault()?.ManualVideo?.SyncBounds is {} bounds ? $"人工视频 · 对时{bounds.Grade}级":"人工视频／精度未验收", "camera"=>"视频主成绩", "photocell-backup"=>"裁判确认备份", _=>r.TimingMethod=="timy-device"?"Timy3 电子计时":"待核验" },
                (nativeReview?.ElapsedUs??r.Reviews.LastOrDefault()?.Timing?.ElapsedUs) is { } manual ? mixed ? ScoreDisplay.Seconds(manual) : r.Profile?.Display(manual) ?? (manual/1_000_000m).ToString("F2") : "—");
        }).ToArray();
    }
    private VisionEvent? VisionOf(RaceRun r)=>heats.SelectMany(h=>h.VisionEvents).FirstOrDefault(v=>v.Id==r.VisionEventId);
    private string VideoTime(RaceRun r)=>VisionOf(r)?.EstimatedElapsedUs is long us?(us/1_000_000m).ToString("F4"):"—";
    private string DeltaTime(RaceRun r)=>VisionOf(r)?.EstimatedElapsedUs is long us&&r.BackupElapsedUs is long b?((us-b)/1_000_000m).ToString("+0.0000;-0.0000;0.0000"):"—";
    private void VisionSelected(object s,SelectionChangedEventArgs e){var v=Current?.VisionEvents.FirstOrDefault(v=>v.Id==(VisionGrid.SelectedItem as VisionRow)?.Id);VisionDetails.Text=v==null?"":$"事件 {v.Id} · 帧时钟 {v.Submission.Clock?.Source??"无采集时钟"} · 截图/掩膜接收={v.EvidenceReceived} · 原片接收={v.OriginalReceived} · 帧核验={v.FileVerificationState} · {v.VerificationNote} · {string.Join("；",v.Reasons)}";if(!refreshing)UpdateActionButtons();}
    private string ChosenVision()=>(VisionGrid.SelectedItem as VisionRow)?.Id??throw new DomainException("请选择视频候选");
    private string ChosenRunner()=>(VisionRunner.SelectedItem as ResultRow)?.Id??throw new DomainException("请选择选手号码");
    private void BindVision(object s,RoutedEventArgs e)=>Act(()=>{var h=RequireHeat();hub.AssignVision(h.Id,ChosenVision(),ChosenRunner(),h.Version,VisionNote.Text);});
    private void UndoVision(object s,RoutedEventArgs e)=>Act(()=>{var h=RequireHeat();hub.UnassignVision(h.Id,ChosenVision(),h.Version,VisionNote.Text);});
    private void IgnoreVision(object s,RoutedEventArgs e)=>Act(()=>{var h=RequireHeat();hub.UnassignVision(h.Id,ChosenVision(),h.Version,VisionNote.Text,true);});
    private void UseBackup(object s,RoutedEventArgs e)=>Act(()=>{var h=RequireHeat();var run=runs.Single(r=>r.Id==ChosenRunner());hub.SelectOfficial(h.Id,run.Id,h.Version,"photocell-backup",VisionNote.Text,run.Revision);});
    private void UseCamera(object s,RoutedEventArgs e)=>Act(()=>{var h=RequireHeat();var run=runs.Single(r=>r.Id==ChosenRunner());hub.SelectOfficial(h.Id,run.Id,h.Version,"camera",VisionNote.Text,run.Revision);});
    private void ImportValidation(object s,RoutedEventArgs e){var dialog=new OpenFileDialog{Filter="已审核配置 JSON|*.json"};if(dialog.ShowDialog()==true)Act(()=>hub.ImportValidation(dialog.FileName));}
    private void ExportValidationDraft(object s,RoutedEventArgs e)=>Act(()=>{
        var v=RequireHeat().VisionEvents.Single(x=>x.Id==ChosenVision());
        var draft=new CameraValidationProfile{RigFingerprint=hub.Engine.RigFingerprint,CaptureFingerprint=v.Submission.CaptureFingerprint,
            ModelVersion=v.Submission.ModelVersion,ClockSource=v.Submission.Clock?.Source??"无采集时钟",SettingsJson=JsonSerializer.Serialize(v.Submission.Settings,Wire.Json),
            ReferenceDescription="待填写独立参考测量方法；本草稿未经验证，不能启用自动确认"};
        var dialog=new SaveFileDialog{Filter="配置草稿 JSON|*.json",FileName="camera-validation-DRAFT.json"};
        if(dialog.ShowDialog()==true)File.WriteAllText(dialog.FileName,JsonSerializer.Serialize(draft,new JsonSerializerOptions(Wire.Json){WriteIndented=true}));
    });
    private static string TimeOfDay(long us) => TimeSpan.FromTicks(us * 10).ToString(@"hh\:mm\:ss\.ffff", CultureInfo.InvariantCulture);
    private static string RoundingName(RoundingMode mode)=>mode switch{RoundingMode.Cut=>"直接截取",RoundingMode.Up=>"向上取整",_=>"四舍五入"};
    private static string HeatNameOf(HeatState s) => s switch { HeatState.Preparing => "组次已建", HeatState.Ready => "已有录像", HeatState.Armed => "待发令", HeatState.Running => "正在比赛", HeatState.Pending => "待核查", _ => "已结束" };
    private static string StateName(RunState s) => s switch { RunState.Preparing or RunState.Ready => "待起跑", RunState.Running => "在赛", RunState.Confirmed => "已完成", RunState.Dns => "未出发", RunState.Dnf => "未完成", RunState.Dsq => "取消资格", RunState.Pending => "待处理", RunState.Cancelled => "已取消", _ => s.ToString() };
    private Heat RequireHeat() => Current ?? throw new DomainException("请选择组次");
    private string RequireMember() => (MemberGrid.SelectedItem as ResultRow)?.Id ?? throw new DomainException("请在本组人员中选择选手");
    private string RequireFinish() => (FinishGrid.SelectedItem as FinishRow)?.Id ?? throw new DomainException("请选择终点事件");
    private void Act(Action action)
    {
        try { action(); }
        catch (Exception ex) { MessageLabel.Text = ex.Message; return; }
        try { Refresh(); MessageLabel.Text = "已保存"; }
        catch (Exception ex) { MessageLabel.Text = "已保存，界面刷新失败：" + ex.Message; }
    }
    private void ManageGroups(object sender,RoutedEventArgs e) => new HeatManagementWindow(hub,selectedHeat,id=>{selectedHeat=id;Refresh();}) { Owner=this }.ShowDialog();
    private void OpenAthleteEntry(object sender,RoutedEventArgs e)
    {
        var previous=EntryDivision.Text;
        EntryDivision.ItemsSource=new[]{"未分组"}.Concat(picks.Select(p=>p.Athlete.Division).Where(d=>d!=""))
            .Concat(new[]{"甲组男子","甲组女子","乙组男子","乙组女子","丙组男子","丙组女子"}).Distinct().ToArray();
        EntryDivision.SelectedItem=EntryDivision.Items.Contains(previous)?previous:"未分组";
        SuggestBib(EntryDivision.Text,picks.Select(p=>p.Athlete));
        AthleteEntryPopup.IsOpen=true;NameInput.Focus();
    }
    private void EntryDivisionChanged(object sender,SelectionChangedEventArgs e)
    {
        if(BibInput!=null && EntryDivision.SelectedItem is string division)
            SuggestBib(division,picks.Select(p=>p.Athlete));
    }
    private void SuggestBib(string division,IEnumerable<Athlete> people)
    {
        var used=people.Where(a=>RosterImport.BibPool(a.Division)==RosterImport.BibPool(division)).Select(a=>a.Bib).ToHashSet();
        int next=1;
        while(used.Contains(next.ToString()))next++;
        BibInput.Text=next.ToString();
    }
    private void AthleteEntryOpened(object sender,EventArgs e)=>NameInput.Focus();
    private void CloseAthleteEntry(object sender,RoutedEventArgs e)=>AthleteEntryPopup.IsOpen=false;
    private void AthleteEntryKeyDown(object sender,System.Windows.Input.KeyEventArgs e)
    {
        if(e.Key==System.Windows.Input.Key.Escape){AthleteEntryPopup.IsOpen=false;e.Handled=true;}
        else if(e.Key==System.Windows.Input.Key.Enter){AddAthlete(sender,e);e.Handled=true;}
    }
    private void AddAthlete(object sender,RoutedEventArgs e) => Act(() =>
    {
        try
        {
            var athlete=hub.AddAthlete(BibInput.Text,NameInput.Text,TeamInput.Text,EntryDivision.Text=="未分组"?"":EntryDivision.Text);
            AthleteEntryStatus.Text=$"{athlete.Bib}号 · {athlete.Name} 已添加";
            AthleteEntryStatus.Foreground=(System.Windows.Media.Brush)Application.Current.FindResource("StatusOk");
            NameInput.Clear();
            SuggestBib(athlete.Division,hub.Snapshot().GetProperty("athletes").Deserialize<List<Athlete>>(Wire.Json)!);
            NameInput.Focus();
        }
        catch(Exception error){AthleteEntryStatus.Text=error.Message;AthleteEntryStatus.Foreground=(System.Windows.Media.Brush)Application.Current.FindResource("StatusError");throw;}
    });
    private void PrepareGroup(object s, RoutedEventArgs e) => Act(() => { selectedHeat = hub.PrepareHeat(picks.Where(p => p.Selected).Select(p => p.Athlete.Id).ToArray(), HeatName.Text,
        new TimingProfile(((PrecisionChoice)PrecisionList.SelectedItem).Unit, ((RoundingChoice)RoundingList.SelectedItem).Mode, ProfileConfirmed.IsChecked == true),
        phase: ((PhaseChoice)HeatPhaseList.SelectedItem).Phase).Id; detailedTiming=false; });
    private void HeatSelected(object s, SelectionChangedEventArgs e) { if (!refreshing && HeatList.SelectedItem is Heat h) { selectedHeat = h.Id; Refresh(); } }
    private void VisionHeatSelected(object s,SelectionChangedEventArgs e){if(!refreshing&&VisionHeatList.SelectedItem is Heat h){selectedHeat=h.Id;Refresh();}}
    private void ArmGroup(object s, RoutedEventArgs e) => Act(() => hub.ArmHeat(RequireHeat().Id));
    private void RepeatMixedGroup(object sender, RoutedEventArgs args) => Act(() =>
    {
        var h = RequireHeat();
        var names = string.Join("、", runs.Where(r=>r.HeatId==h.Id).Select(r=>$"{r.Athlete.Bib} {r.Athlete.Name}"));
        var version=h.Version;
        bool retry=sender==RetryCapture;
        if(retry && (h.Start!=null || h.Id!=fieldStatus?.ActiveHeatId))return;
        var text = retry ? $"{h.Name}\n{names}\n\n尚未起跑。保留原片，按原名单准备重新录像？" : $"{h.Name}\n{names}\n\n保留本组原录像、计时记录和已有成绩，原组转为只读。仅本场重新计时，团体排名和直播改用新组，其他场次保持不变。\n\n确认准备重跑？";
        if (MessageBox.Show(this, text, "混合团体 · 本组重跑", MessageBoxButton.YesNo,
            MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        selectedHeat = hub.RepeatMixed(h.Id, version);
    });
    private void CloseGroup(object s, RoutedEventArgs e) => Act(() => {
        var h=RequireHeat();if(h.State==HeatState.Closed){MessageLabel.Text="本组已经结束";return;}
        int athletes=runs.Count(r=>r.HeatId==h.Id&&!r.IsTerminal),optical=h.Finishes.Count(f=>!f.Ignored&&f.RunId==null),visual=h.VisionEvents.Count(v=>!v.Ignored&&v.RunId==null);
        if(athletes==0&&optical==0&&visual==0&&(h.Phase == HeatPhase.Qualification || h.RecordingStopped)){
            hub.CloseHeat(h.Id,h.Version);
            if(h.Mixed is {} slot)
            {
                Refresh();
                if(heats.LastOrDefault(x=>x.State!=HeatState.Closed && x.Mixed!=null) is {} next)
                {
                    selectedHeat=next.Id;
                    WorkspaceTabs.SelectedItem=FieldTab;
                }
                else
                {
                    PlanningProject.SelectedIndex=2;
                    TeamAge.SelectedItem=slot.Age;
                    WorkspaceTabs.SelectedItem=PlanningTab;
                }
            }
            return;
        }
        string summary=$"本组还有待处理选手 {athletes} 人、光电事件 {optical} 条、视频候选 {visual} 条。\n\n确认结束后，这些记录全部保留待复核，不自动匹配号码、不生成有效成绩；已有成绩与录像保留，可以开始下一组。录像若仍在进行，将请求手机停止并保留原片。\n\n是否结束本组并保留待复核？";
        if (h.OrderOnly)
            summary = $"还有 {athletes} 人未判名次。结束本组后可继续回放判读，录像若仍在进行将请求停止。是否结束本组？";
        if (h.Phase == HeatPhase.Qualification)
            summary = $"本次有待处理选手 {athletes} 人、Timy3 终点 {optical} 条。结束后保留原始记录供复核。是否结束本次资格赛？";
        if(h.Mixed!=null && optical>0 && athletes==0 && visual==0)
            summary=$"本组已完成判读，另有 {optical} 条未匹配的光电备份。\n\n结束后保留备份供复核，不计入团体总用时。是否结束本组？";
        if(MessageBox.Show(this,summary,"结束本组并保留待复核",MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes)return;
        hub.CloseHeatForReview(h.Id,h.Version,string.IsNullOrWhiteSpace(StatusNote.Text)?"裁判确认结束，未处理记录保留待复核":StatusNote.Text);
    });
    private void CancelGroup(object s, RoutedEventArgs e) => Act(() =>
    {
        var h = RequireHeat(); if (h.Start != null) throw new DomainException("已经起跑，请逐人选择“未完成”等状态");
        int version = h.Version;
        foreach (var run in runs.Where(r => r.HeatId == h.Id && !r.IsTerminal).ToArray())
        {
            hub.SetStatus(run.Id, RunState.Cancelled, StatusNote.Text, version, run.Revision);
            version++;
        }
        var fresh = hub.Snapshot().GetProperty("heats").Deserialize<List<Heat>>(Wire.Json)!.First(x => x.Id == h.Id);
        if (h.Phase == HeatPhase.Qualification) { if (fresh.State!=HeatState.Closed) hub.CloseHeat(h.Id, fresh.Version); }
        else hub.DeclareRecordingLost(h.Id, fresh.Version, StatusNote.Text);
    });
    private void AssignEvent(object s, RoutedEventArgs e) => Act(() =>
    {
        var h = RequireHeat();
        string runner = h.Phase == HeatPhase.Qualification ? h.RunIds.Single() : RequireMember();
        hub.AssignFinish(h.Id, RequireFinish(), runner, h.Version, StatusNote.Text);
    });
    private void UnassignEvent(object s, RoutedEventArgs e) => Act(() => { var h = RequireHeat(); hub.UnassignFinish(h.Id, RequireFinish(), h.Version, StatusNote.Text); });
    private void IgnoreEvent(object s, RoutedEventArgs e) => Act(() => { var h = RequireHeat(); string id = RequireFinish(); hub.IgnoreFinish(h.Id, id, h.Version, !h.Finishes.First(f => f.Id == id).Ignored, StatusNote.Text); });
    private void ReviewEvent(object s, RoutedEventArgs e) => Act(() => { var h = RequireHeat(); hub.ReviewEvent(h.Id, RequireFinish(), h.Version, MidnightCheck.IsChecked == true, StatusNote.Text); });
    private void SwapRuns(object s, RoutedEventArgs e) => Act(() => { var h = RequireHeat(); var selected = MemberGrid.SelectedItems.Cast<ResultRow>().ToArray(); if (selected.Length != 2) throw new DomainException("按住 Ctrl 选择两个已匹配选手"); hub.SwapFinishes(h.Id, selected[0].Id, selected[1].Id, h.Version, StatusNote.Text); });
    private void DnsRun(object s, RoutedEventArgs e) => Status(RunState.Dns);
    private void DnfRun(object s, RoutedEventArgs e) => Status(RunState.Dnf);
    private void DsqRun(object s, RoutedEventArgs e) => Status(RunState.Dsq);
    private void Status(RunState state) => Act(() => { var heat=RequireHeat(); var run=runs.Single(r=>r.Id==(heat.Phase==HeatPhase.Qualification ? heat.RunIds.Single() : RequireMember())); hub.SetStatus(run.Id,state,StatusNote.Text,heat.Version,run.Revision); });
    private void RestoreRun(object s, RoutedEventArgs e) => Act(() => { var h = RequireHeat(); var run = runs.Single(r => r.Id == RequireMember()); hub.RestoreRunner(h.Id, run.Id, h.Version, StatusNote.Text, run.Revision); });
    private void ReopenGroup(object s, RoutedEventArgs e) => Act(() => { var h = RequireHeat(); hub.ReopenHeat(h.Id, h.Version, StatusNote.Text); });
    private void RecordingLost(object s, RoutedEventArgs e) => Act(() => { var h = RequireHeat(); hub.DeclareRecordingLost(h.Id, h.Version, StatusNote.Text); });
    private void SimulateStart(object s, RoutedEventArgs e) => Act(() => hub.Inject($"{++simulatedNumber:0000} C0 {DateTime.Now:HH:mm:ss.ffff} 00"));
    private void SimulateFinish(object s, RoutedEventArgs e) => Act(() => hub.Inject($"{++simulatedNumber:0000} C1 {DateTime.Now:HH:mm:ss.ffff} 00"));
    private void Export(object s, RoutedEventArgs e) { var dialog = new SaveFileDialog { FileName = "Timy3多人计时.csv", Filter = "CSV|*.csv" }; if (dialog.ShowDialog() == true) Act(() => hub.ExportCsv(dialog.FileName)); }
    private void ExportAudit(object s,RoutedEventArgs e){var dialog=new SaveFileDialog{FileName="计时判读完整历史.json",Filter="JSON|*.json"};if(dialog.ShowDialog()==true)Act(()=>hub.ExportAudit(dialog.FileName));}
    private void BackupWorkspace(object s,RoutedEventArgs e){try{string folder=hub.BackupWorkspace();MessageLabel.Text="比赛数据备份已保存："+folder+"；录像仍在原文件夹，请一起备份。";Process.Start(new ProcessStartInfo(folder){UseShellExecute=true});}catch(Exception ex){MessageLabel.Text=ex.Message;}}
    public static byte[] LiveQr(ObstacleTimer.Live.CloudPublisher publisher)
    {
        using var generator=new QRCodeGenerator();
        using var data=generator.CreateQrCode(publisher.Url,QRCodeGenerator.ECCLevel.M);
        using var qr=new PngByteQRCode(data);
        return qr.GetGraphic(8);
    }

    private bool cloudBusy;
    private string cloudIdle="未开启";
    private async void RestoreCloud(object sender,RoutedEventArgs args)
    {
        Loaded -= RestoreCloud;
        keyReady=ObstacleTimer.Live.CloudPublisher.ValidKey(CloudKey());
        RefreshCloudStatus();
        if(hub.Simulation) return;
        cloudBusy=true;RefreshCloudStatus();
        try
        {
            if(hub.Publication.Enabled)
            {
                cloudIdle="恢复中";
                RefreshCloudStatus();
                await hub.StartCloud(CloudKey());
            }
            else if(hub.Publication.LastUpload!=null) cloudIdle="已暂停";
        }
        catch(Exception ex){cloudIdle="恢复失败";MessageLabel.Text=ex.Message;}
        finally{cloudBusy=false;RefreshCloudStatus();}
    }

    private void RefreshCloudStatus()
    {
        var cloud=hub.Cloud;
        var state=cloud?.Status ?? cloudIdle;
        CloudSummary.Text="微信观赛 · "+state;
        CloudSummary.Foreground=state=="已同步" ? (System.Windows.Media.Brush)Application.Current.FindResource("StatusOk") :
            state is "未开启" or "已暂停" or "同步中" or "正在连接" or "恢复中" ?
            (System.Windows.Media.Brush)Application.Current.FindResource("StatusIdle") : (System.Windows.Media.Brush)Application.Current.FindResource("StatusError");
        CloudDetail.Text=cloud?.UploadedThisSession==true && cloud.LastAck is {} time ? $"上次成功 {time.LocalDateTime:HH:mm:ss}" :
            cloud!=null ? (state=="发布凭据无效" ? "暂停同步后更换密钥" : "等待首次上传") :
            hub.Simulation ? "模拟模式 · 仅本机" : keyReady ? "已配置密钥" : "未配置密钥";
        CloudStatusButton.Content=cloud==null ? "启动公网成绩" : "观赛与同步";
        CloudStatusButton.IsEnabled = !hub.Simulation && !cloudBusy;
        KeyButton.IsEnabled = !cloudBusy && cloud==null;
        CloudStatusButton.ToolTip=cloud==null ? "微信扫码观赛" : "观赛二维码 · 同步管理";
    }

    private async void OpenCloud(object sender,RoutedEventArgs args)
    {
        bool showing=false;
        if(!CloudStatusButton.IsEnabled)return;
        cloudBusy=true;RefreshCloudStatus();
        try
        {
            var currentHub=hub;
            if(currentHub.Cloud==null)
            {
                if(currentHub.Simulation)throw new InvalidOperationException("模拟模式仅供本机预览");
                if(currentHub.Publication.Enabled && MessageBox.Show(this,"上次自动恢复失败。是否立即重试？选择“否”将暂停同步。","恢复观赛",MessageBoxButton.YesNoCancel) is var choice && choice!=MessageBoxResult.Yes)
                {
                    if(choice==MessageBoxResult.No){await currentHub.StopCloud();cloudIdle="已暂停";}
                    return;
                }
                if(!ObstacleTimer.Live.CloudPublisher.ValidKey(CloudKey()) && !ConfigureKey()) return;
                var key=CloudKey();
                bool? publishNames=null;
                if(!currentHub.Publication.Enabled)
                {
                    publishNames=ChoosePublicFields(this);
                    if(publishNames==null)return;
                }
                await currentHub.StartCloud(key,publishNames);
            }
            var cloud=currentHub.Cloud!;
            RefreshCloudStatus();
            using var stream=new MemoryStream(LiveQr(cloud));
            var image=new BitmapImage();
            image.BeginInit();image.CacheOption=BitmapCacheOption.OnLoad;image.StreamSource=stream;image.EndInit();
            var panel=new StackPanel{Margin=new Thickness(20)};
            var dialog=new Window{Owner=this,Title="微信扫一扫 · 现场成绩",Content=panel,SizeToContent=SizeToContent.WidthAndHeight,WindowStartupLocation=WindowStartupLocation.CenterOwner};
            var status=new TextBlock{HorizontalAlignment=HorizontalAlignment.Center};
            var code=new Image{Width=280,Height=280,Source=image};
            var link=new TextBox{IsReadOnly=true,Text=cloud.Url};
            var stop=new Button{Content="暂停同步（保留最后成绩）"};
            var retry=new Button{Content="立即重试"};
            retry.Click+=(_,_)=>cloud.Retry();
            var save=new Button{Content="保存固定二维码"};
            save.Click+=(_,_)=>{
                var picker=new SaveFileDialog{Filter="PNG 图片|*.png",FileName="观赛二维码.png"};
                if(picker.ShowDialog(dialog)==true)
                    try{File.WriteAllBytes(picker.FileName,LiveQr(cloud));}
                    catch(Exception ex){MessageBox.Show(dialog,ex.Message);}
            };
            string FieldLabel() => "公开范围 · " + (currentHub.Publication.ShowTeams ? "号码、姓名、单位" :
                currentHub.Publication.ShowNames ? "号码、姓名" : "仅号码");
            var names=new Button{Content=FieldLabel(),Margin=new Thickness(0,8,0,8)};
            names.Click+=(_,_)=>{
                try
                {
                    if(ChoosePublicFields(dialog,true) is bool show) currentHub.ShowCloudNames(show);
                }
                catch(Exception ex){MessageBox.Show(dialog,ex.Message);}
                finally{names.Content=FieldLabel();}
            };
            panel.Children.Add(names);
            panel.Children.Add(status);panel.Children.Add(code);panel.Children.Add(link);panel.Children.Add(save);panel.Children.Add(retry);panel.Children.Add(stop);
            panel.Children.Add(new TextBlock{Text="关闭窗口继续同步 · 重开本赛事自动续传",HorizontalAlignment=HorizontalAlignment.Center});
            var timer=new DispatcherTimer{Interval=TimeSpan.FromSeconds(1)};
            void Refresh()
            {
                status.Text=cloud.Status;
                var ack=cloud.UploadedThisSession ? cloud.LastAck : null;
                if(ack!=null)status.Text+=$" · 上次成功 {ack.Value.LocalDateTime:MM-dd HH:mm:ss}";
                else status.Text+=" · 首次上传后显示二维码";
                retry.Visibility=cloud.Status=="已同步"?Visibility.Collapsed:Visibility.Visible;
                code.Visibility=link.Visibility=save.Visibility=ack!=null?Visibility.Visible:Visibility.Collapsed;
            }
            code.Visibility=link.Visibility=Visibility.Hidden;
            timer.Tick+=(_,_)=>Refresh();

            Refresh();timer.Start();
            // Keep the scoring window usable while the operator displays the QR.
            bool stopping=false;
            stop.Click+=(_,_)=>{stopping=true;dialog.Close();};
            dialog.Closed+=async (_,_)=>{
                timer.Stop();
                try
                {
                    if(stopping){await currentHub.StopCloud();cloudIdle="已暂停";}
                }
                catch(Exception ex){MessageLabel.Text=ex.Message;}
                finally{cloudBusy=false;RefreshCloudStatus();}
            };
            try{showing=true;dialog.Show();}
            catch{showing=false;timer.Stop();throw;}
        }
        catch(Exception ex){MessageBox.Show(this,ex.Message,"启动公网成绩失败");}
        finally{if(!showing)cloudBusy=false;RefreshCloudStatus();}
    }

    private async void OpenLiveResults(object sender, RoutedEventArgs args)
    {
        var button = (Button)sender;
        button.IsEnabled = false;
        try
        {
            var url = await hub.ResultsUrl();
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            MessageLabel.Text = "实时成绩已打开 · 仅本机可见";
        }
        catch (Exception ex) { MessageLabel.Text = "打开实时成绩失败：" + ex.Message; }
        finally { button.IsEnabled = true; }
    }
    private void OpenData(object s, RoutedEventArgs e) => Process.Start(new ProcessStartInfo(hub.DataDirectory) { UseShellExecute = true });
    private void ResultSelected(object s, SelectionChangedEventArgs e)
    {
        var r = runs.FirstOrDefault(r => r.Id == (ResultsGrid.SelectedItem as ResultRow)?.Id);
        RevisionDetails.Text = r == null ? "" : string.Join("\n", r.Revisions.Select(v => $"成绩 v{v.Revision} · {v.CreatedAt.LocalDateTime:g} · {v.ElapsedUs?.ToString() ?? "—"} μs · {v.Note} · 来源 {v.TimingMethod}"+(v.ManualVideo is {} proof?$" · 原片 {proof.RecordingId} · 判读 {proof.ReviewId} · 基准v{proof.ZeroVersion}":""))) + $"\n已保存的录像判读：{r.Reviews.Count+hub.NativeReviewCount(r.Id)}；原始起终点、绑定与修改均保留。";
    }
    private void AddressChanged(object s, SelectionChangedEventArgs e)
    {
        if (PairText == null || AddressList.SelectedItem == null) return;
        string payload = $"http://{AddressList.SelectedItem}:{hub.Port}/setup#secret={hub.PairSecret}"; PairText.Text = payload;
        using var generator = new QRCodeGenerator(); using var data = generator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.M);
        using var qr = new PngByteQRCode(data); using var stream = new MemoryStream(qr.GetGraphic(8));
        var image = new BitmapImage(); image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad; image.StreamSource = stream; image.EndInit(); image.Freeze(); PairQr.Source = image;
    }
    private sealed class AthletePick(Athlete athlete) : INotifyPropertyChanged
    {
        public Athlete Athlete { get; } = athlete;
        private bool selected;
        public bool Selected { get=>selected; set{if(selected==value)return;selected=value;PropertyChanged?.Invoke(this,new(nameof(Selected)));} }
        public event PropertyChangedEventHandler? PropertyChanged;
    }
    private sealed record RoundingChoice(string Name,RoundingMode Mode);
    private sealed record PhaseChoice(string Name, HeatPhase Phase);
    private sealed record PrecisionChoice(string Name, long Unit);
    private sealed record ResultRow(string Id, string Heat, string Rank, string Bib, string Name, string Status, string Time, int Revision, string Quality, string Reviews, long SortUs, string Video, string Backup, string Delta, string Source, string Manual, string Advancement = "",string Team="",string FisCode="",string Year="",string Gap="",string RoundOne="",string RoundTwo="") { public string Label => Bib+" · "+Name; }
    private sealed record VisionRow(string Id,string Track,string Bib,string Time,string Status,int Revision);
    private sealed record FinishRow(string Id, int Number, string DeviceTime, string Status);
}
