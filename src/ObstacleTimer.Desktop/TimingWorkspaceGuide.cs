using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public partial class MainWindow
{
    private void TimingPhaseChanged(object sender, SelectionChangedEventArgs args)
    {
        if (UseCameraButton is not null && !refreshing)
            UpdateActionButtons();
    }

    private void UpdateTimingGuide(Heat? heat, RaceRun? selectedRunner, FinishEvent? selectedFinish)
    {
        var phase = heat?.Phase ?? (HeatPhaseList.SelectedItem as PhaseChoice)?.Phase ?? HeatPhase.Qualification;
        string phaseText = phase switch
        {
            HeatPhase.Qualification => "资格赛 · Timy3",
            HeatPhase.Knockout => heat?.OrderOnly == false ? "PK 赛 · 历史计时" : "PK 赛 · 只录像",
            HeatPhase.MixedTeam => "混合团体 · 计时＋录像",
            _ => heat?.FinishAuthority == "timy-device" ? "电子计时" : "视频判读"
        };
        SetWorkspaceText(TimingPhaseLabel, phaseText);
        bool qualification = phase == HeatPhase.Qualification;
        string heading = heat is null ? "准备新组次" :
            qualification && selectedRunner is { } runner
                ? $"{heat.Name} / {runner.Athlete.Bib} {runner.Athlete.Name}"
                : $"{heat.Name} / {heat.RunIds.Count} 人";
        SetWorkspaceText(HeatLabel, heading);

        bool confirmedQualification = qualification && selectedRunner is { State: RunState.Confirmed, ElapsedUs: long };
        string result = confirmedQualification && selectedRunner!.Profile is { } profile
            ? profile.Format(selectedRunner.ElapsedUs!.Value) : "";
        QualificationResultPanel.Visibility = result.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        SetWorkspaceText(QualificationResultTime, result);

        Button? next = null;
        string hint;
        if (heat is null)
        {
            next = PrepareButton.IsEnabled ? PrepareButton : null;
            hint = qualification ? "勾选一名选手，核对精度后准备出发。" : "勾选本组人员并连接终点手机，再准备出发。";
        }
        else if (heat.State == HeatState.Closed)
        {
            next = PrepareButton.IsEnabled ? PrepareButton : null;
            hint = heat.ClosedWithPending ? "本组已结束，仍有记录待复核。"
                : PrepareButton.IsEnabled ? "本组已结束，可以准备下一组。" : "另有组次正在采集，切换组次可查看进度。";
        }
        else if (heat.OrderOnly)
        {
            hint = heat.RecordingLive ? "正在录像，过线后请在手机停止录像。"
                : heat.RecordingStopped ? "在终点判读页选择选手和撞线帧，保存名次。"
                : "请在手机开始录像，无需 Timy3 发令。";
        }
        else if (heat.State is HeatState.Preparing or HeatState.Ready)
        {
            bool online = fieldStatus?.TimyOnline == true;
            next = online && ArmButton.IsEnabled ? ArmButton : null;
            hint = next is not null ? "准备就绪，进入待发令。"
                : fieldStatus?.SelectedArmBlock ?? "检查 Timy3 连接和发令条件。";
        }
        else if (heat.State == HeatState.Armed)
        {
            hint = "已进入待发令，等待 Timy3 起跑信号。";
        }
        else if (qualification)
        {
            bool pendingFinish = heat.Finishes.Any(finish => !finish.Ignored && finish.RunId == null);
            bool needsReview = selectedFinish is { Ignored: false, RunId: null } finish &&
                (finish.Issue.Length > 0 && finish.ReviewNote.Length == 0 ||
                 heat.Start is { } start && finish.Impulse.DeviceTimeUs < start.DeviceTimeUs && !finish.MidnightConfirmed);
            if (confirmedQualification && !pendingFinish)
            {
                next = CloseGroupButton;
                hint = "Timy3 成绩已确认，可以结束本次计时。";
            }
            else if (confirmedQualification)
                hint = "成绩已确认，请处理剩余的终点信号。";
            else if (needsReview)
                hint = "终点记录有异常，请先核验，再确认成绩。";
            else if (AssignFinishButton.IsEnabled)
            {
                next = AssignFinishButton;
                hint = "已选中终点记录，请确认 Timy3 成绩。";
            }
            else
                hint = pendingFinish ? "已有终点记录，请选中记录核对。" : "已起跑，等待 Timy3 终点信号。";
        }
        else
        {
            hint = heat.State == HeatState.Pending ? "本组待复核，请核对录像和终点记录。"
                : "已起跑，在终点判读页核对视频，光电记录保留为备份。";
        }

        if (Flight is {} flight && heat?.Phase!=HeatPhase.MixedTeam)
        {
            if (flight.Seeds.Length>0)
                hint=flight.Next==null?"本小项决赛已完成。":heat?.RecordingLive==true?"录像中，过线后停止录像。":
                    heat?.RecordingStopped==true?"原片接收完成后自动回放，按过线顺序点击选手。":"连接终点手机，按当前对阵录像。";
            else if (heat==null || heat.State==HeatState.Closed)
                hint=flight.Qualifiers.Count==flight.Starts.Length?"资格赛完成，请核对晋级名单。":"核对精度，点击开始资格赛。";
            else if (flight.Paused) hint="轮转已暂停，原始计时信号仍会记录。";
        }

        string details = heat is null || heat.OrderOnly ? "" :
            $"计时精度 {heat.Profile.UnitUs / 1_000_000m:0.####} 秒 / {RoundingName(heat.Profile.Rounding)}";
        if (heat?.Start is { } impulse)
            details += $"\n起跑 {TimeOfDay(impulse.DeviceTimeUs)} / 设备号 {impulse.DeviceNumber}";
        string? warning = heat is { Warning.Length: > 0 } ? heat.Warning
            : heat?.EvidenceIncomplete == true ? "录像证据不完整，请复核。"
            : null;
        if (warning is not null)
            hint = $"{warning} {hint}";
        string tooltip = details.Length == 0 ? hint : $"{hint}\n{details}";
        if (!Equals(RunStatus.ToolTip, tooltip))
            RunStatus.ToolTip = tooltip;
        if (RunStatus.Text != hint)
        {
            RunStatus.Text = hint;
            UIElementAutomationPeer.FromElement(RunStatus)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }

        var primary = (Style)FindResource("WorkspacePrimaryButton");
        var secondary = (Style)FindResource("WorkspaceSecondaryButton");
        SetTimingButtonStyle(PrepareButton, next, primary, secondary);
        SetTimingButtonStyle(ArmButton, next, primary, secondary);
        SetTimingButtonStyle(AssignFinishButton, next, primary, secondary);
        SetTimingButtonStyle(CloseGroupButton, next, primary, secondary);
    }

    private static void SetTimingButtonStyle(Button button, Button? next, Style primary, Style secondary)
    {
        Style style = button == next ? primary : secondary;
        if (button.Style != style)
            button.Style = style;
    }
}
