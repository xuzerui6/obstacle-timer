using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public sealed partial class TimingHub
{
    private ManualTimingResult? CalculateManualTiming(ReviewSubmission submission)
    {
        if (submission.TimingEvidence is not { } evidence) return null;
        ManualTimingResult Missing(string message) => new(null, null, "时间对应待核验", [message]);
        var heat = Engine.GetHeat(submission.HeatId);
        var frame = evidence.ReferenceFrame;
        if (heat.Start is not { } start) return Missing("本组缺少 Timy3 起跑事件");
        if (frame == null || frame.Samples is not { Length: >= 5 and <= 120 } ||
            string.IsNullOrWhiteSpace(frame.PageClockId) || string.IsNullOrWhiteSpace(evidence.DeviceClockId) || frame.SessionId != heat.SessionId ||
            frame.Source is not ("rvfc-captureTime" or "rvfc-presentationTime" or "rvfc-callback-estimate") ||
            evidence.Mapping != "preview-origin-estimate-v1") return Missing("采集帧或同步会话无效");
        var anchor = store.FindDeviceClock(evidence.DeviceClockId);
        if (anchor == null || anchor.SessionId != heat.SessionId || anchor.DeviceId != start.DeviceId ||
            anchor.ConnectionId != start.ConnectionId || anchor.Source != start.Source) return Missing("设备时间锚点与本组起跑不属于同一连接/会话");
        if(anchor.HostUs>=start.HostUs&&anchor.DeviceTimeUs<start.DeviceTimeUs||anchor.HostUs<start.HostUs&&anchor.DeviceTimeUs-start.DeviceTimeUs>3_000_000)
            return Missing("设备时钟回拨或跨午夜，不能自动展开日期");
        if (frame.Samples.Any(s => s == null || s.T1 < 0 || s.T2 < 0 || s.T3 < s.T2 || s.T4 < s.T1 || s.Proof != SyncProofFor(frame.SessionId, submission.DeviceId, s.Id, s.T1, s.T2, s.T3)))
            return Missing("网络时间样本不能验证");
        try
        {
            var map = SyncEstimator.Estimate(frame.SessionId, frame.Samples.Select(s => new SyncSample(s.T1, s.T2, s.T3, s.T4)));
            long hostUs = checked((long)Math.Round(frame.ClientUs + map.OffsetUs, MidpointRounding.AwayFromZero));
            long delta = checked(submission.FramePtsUs - evidence.OriginalOriginPtsUs - (frame.MediaUs - evidence.LiveOriginMediaUs));
            if (frame.ClientUs <= 0 || frame.MediaUs < evidence.LiveOriginMediaUs || evidence.LiveOriginMediaUs < 0 || evidence.OriginalOriginPtsUs < 0 ||
                submission.FramePtsUs < evidence.OriginalOriginPtsUs || frame.CallbackClientUs < frame.ClientUs ||
                frame.CallbackClientUs - frame.ClientUs > 2_000_000 || Math.Abs(frame.ClientUs - map.SampledClientUs) > 60_000_000 ||
                Math.Abs(hostUs - anchor.HostUs) > 3_000_000 || Math.Abs(delta) > 60_000_000)
                return Missing("帧、USB或网络时间对应已过期/超出可估算范围");
            if(evidence.DelayCorrectionUs is < -2_000_000 or > 2_000_000)return Missing("试验校正超出允许范围（±2000ms）");
            long uncorrected = checked(anchor.DeviceTimeUs + hostUs - anchor.HostUs + delta);
            long finish = checked(uncorrected - evidence.DelayCorrectionUs);
            if (finish < start.DeviceTimeUs) return Missing("所选画面在起跑前，请选择起跑后的撞线画面");
            if (finish >= 86_400_000_000) return Missing("起止时间跨午夜，需要人工核验");
            return new(finish, finish - start.DeviceTimeUs, "人工视频估算 · 待核验",
                ["USB接收延迟未校准", "录像首帧与预览帧对应未验证", $"试验固定校正{evidence.DelayCorrectionUs/1000d:F3}ms；未经精度验收", frame.Source == "rvfc-captureTime" ? "采集时间来源尚未实测验证" : frame.Source == "rvfc-presentationTime" ? "使用浏览器呈现时间，含相机链路延迟" : "使用帧回调时间估算，含浏览器与相机链路延迟"],uncorrected,evidence.DelayCorrectionUs);
        }
        catch (Exception ex) when (ex is DomainException or OverflowException or ArgumentException)
        { return Missing("时间映射不能计算：" + ex.Message); }
    }
}
