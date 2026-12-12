using System.Media;
using System.Windows;
using System.Windows.Media;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public sealed partial class TimingHub
{
    private sealed record CameraReport(long ClientUs,string State,string? CaptureId,string? HeatId);
    private ReceivedStatus<CameraReport>? remoteCamera;
    private PhoneSocket? cameraPeer;

    private CameraReport? CurrentCamera()
    {
        var report = FreshStatus(remoteCamera, Wire.NowUs(), 5_000_000);
        return report != null && Engine.OnlinePhone is string device &&
            sockets.TryGetValue(device,out var peer) && ReferenceEquals(peer,cameraPeer) ? report : null;
    }

    public string? CameraMode { get { lock(gate) return CurrentCamera()?.State; } }

    public Task CameraCommand(string action, string heatId, string? captureId)
    {
        lock(gate)
        {
            var camera=CurrentCamera() ?? throw new DomainException("等待手机遥控就绪，旧版请在手机操作");
            var heat=Engine.ActiveHeat;
            if (heat==null || heat.Id!=heatId || heat.SessionId!=Engine.SessionId ||
                heat.DeviceId!=Engine.OnlinePhone || heat.StopRecordingRequested)
                throw new DomainException("采集组已改变，请核对组次");
            bool valid=action switch
            {
                "preview"=>camera.State=="idle" && !heat.RecordingLive,
                "close"=>camera.State is ("preview" or "waiting") && !heat.RecordingLive,
                "start"=>camera.State=="preview" && !heat.RecordingLive && heat.Start!=null,
                "stop"=>camera.State=="recording" && camera.HeatId==heat.Id &&
                        captureId!=null && camera.CaptureId==captureId && heat.RecordingLive,
                _=>false
            };
            if(!valid) throw new DomainException("相机状态已改变，请检查手机与当前组次");
            return cameraPeer!.Send(Wire.Pack("cameraCommand",new {
                action, heatId, captureId, sessionId=Engine.SessionId, computerId=ComputerId,
                deviceId=heat.DeviceId, clientUs=camera.ClientUs
            }),lifetime.Token);
        }
    }
}

public partial class MainWindow
{
    private string? requesting, previousRecording, previousSaved, cameraWarning;
    private long requestTime;
    private bool disconnectedCapture;
    private void OpenCameraClick(object sender,RoutedEventArgs args)
    {
        if (requesting==null && fieldStatus?.ActiveHeatId!=null && hub.CameraMode=="idle")
            SendCamera(sender,args);
        else OpenLivePreview(sender,args);
    }
    private void WarnCamera(string text)
    {
        if(cameraWarning!=text) SystemSounds.Hand.Play();
        cameraWarning=text;
        CameraAlarm.Text=text;
        CameraAlarm.Visibility=Visibility.Visible;
    }
    private async void SendCamera(object sender,RoutedEventArgs args)
    {
        if(requesting!=null || fieldStatus?.ActiveHeatId is not string heatId) return;
        var action=(string)((System.Windows.Controls.Button)sender).Tag;
        requesting=action;
        requestTime=Wire.NowUs();
        try
        {
            var send=hub.CameraCommand(action,heatId,action=="stop"?fieldStatus.ActiveCapture?.CaptureId:null);
            if(action=="preview") OpenLivePreview(sender,args);
            RefreshFieldStatus();
            await send;
        }
        catch(Exception ex) { requesting=null; WarnCamera(ex.Message); }
    }
    private void UpdateCamera(TimingHub.FieldStatus status)
    {
        var mode=hub.CameraMode;
        var clip=status.ActiveCapture;
        bool preview=mode is "preview" or "waiting";
        bool live=clip?.State=="recording";
        bool saved=clip?.State=="saved";
        if (requesting!=null)
        {
            bool done=requesting switch {
                "preview"=>preview,"close"=>mode=="idle",
                "start"=>live && mode=="recording","stop"=>saved,_=>false
            };
            if(done) { requesting=null; cameraWarning=null; CameraAlarm.Visibility=Visibility.Collapsed; }
            else if(Wire.NowUs()-requestTime>8_000_000)
            {
                requesting=null;
                WarnCamera("未收到相机确认，请检查手机");
            }
        }
        if (clip?.State=="failed") previousRecording=null;
        if (live && previousRecording!=clip!.CaptureId)
        {
            previousRecording=clip.CaptureId;
            SystemSounds.Asterisk.Play();
        }
        if (saved && previousSaved!=clip!.CaptureId)
        {
            previousSaved=clip.CaptureId;
            if (previousRecording==clip.CaptureId) SystemSounds.Exclamation.Play();
        }
        if ((!status.PhoneOnline && previousRecording!=null && previousSaved!=previousRecording) ||
            (!status.PhoneOnline && requesting is "start" or "stop"))
        {
            disconnectedCapture=true;
            WarnCamera("手机连接中断 · 请检查手机录像状态");
        }
        else if (disconnectedCapture && status.PhoneOnline && (live || saved))
        {
            disconnectedCapture=false; cameraWarning=null; CameraAlarm.Visibility=Visibility.Collapsed;
        }
        if(clip?.State=="failed" && requesting==null && !preview && mode!="busy") WarnCamera("录像异常，请检查手机原片");
        OpenCamera.Content=mode=="idle" && status.ActiveHeatId!=null ? "打开相机" : "手机实时画面";
        CameraAction.Tag=live?"stop":preview?"start":"preview";
        CameraAction.Content=requesting!=null?"等待手机确认…":live?"停止录像":preview?"开始录像":"打开相机";
        CameraAction.IsEnabled=requesting==null && status.ActiveHeatId!=null &&
            (live ? mode=="recording" : mode=="idle" || mode=="preview" && status.ActiveHeatState==HeatState.Running);
        CameraClose.Visibility=preview && requesting==null ? Visibility.Visible:Visibility.Collapsed;
        CameraState.Text=mode=="busy"?"相机处理中…":live?"● 录像中":mode=="waiting"?"取景中 · 等待对时":preview?"取景中":mode==null?"请检查连接或在手机操作":saved?"手机已保存":"";
        CameraState.Foreground=live?Brushes.Salmon:Brushes.LightGreen;
    }
}
