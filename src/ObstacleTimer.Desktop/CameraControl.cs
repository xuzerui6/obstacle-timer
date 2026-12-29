using System.Text.Json;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public sealed partial class TimingHub
{
    private PhoneSocket? cameraPeer;
    private long cameraStamp, cameraSeen, consumedStamp;
    private sealed record Command(string Id, PhoneSocket Peer, TaskCompletionSource<string> Result);
    private Command? pendingCamera;

    // Echo a recent phone monotonic timestamp once. Never replay commands after reconnect.
    private bool CanControl(string device) =>
        Engine.OnlinePhone==device && sockets.TryGetValue(device,out var peer) && cameraPeer==peer &&
        cameraStamp>consumedStamp && Wire.NowUs()-cameraSeen is >=0 and <6_000_000 && pendingCamera==null;

    public bool CameraReady(string heatId)
    {
        lock(gate) return Engine.ActiveHeat is {} heat && heat.Id==heatId && CanControl(heat.DeviceId);
    }

    private void ReceiveCameraReply(JsonElement data,string device,PhoneSocket peer)
    {
        lock(gate)
        {
            if(pendingCamera is not {} pending || pending.Peer!=peer || Engine.OnlinePhone!=device ||
                !sockets.TryGetValue(device,out var current) || current!=peer ||
                data.GetProperty("sessionId").GetString()!=Engine.SessionId ||
                data.GetProperty("id").GetString()!=pending.Id)return;
            string error=data.GetProperty("error").GetString()??"相机未确认";
            pending.Result.TrySetResult(error.Length<=160?error:"相机拒绝操作");
        }
    }

    public async Task ControlCameraAsync(string heatId,string? captureId)
    {
        Command command;
        string payload;
        lock(gate)
        {
            var heat=Engine.ActiveHeat;
            if(heat==null || heat.Id!=heatId || heat.SessionId!=Engine.SessionId || heat.State==HeatState.Closed ||
                heat.Phase is not (HeatPhase.Knockout or HeatPhase.MixedTeam))
                throw new DomainException("请先选择当前比赛组次");
            if(!CanControl(heat.DeviceId))throw new DomainException("等待手机相机就绪");
            var take=ReadFieldStatus(heatId).ActiveCapture;
            if(captureId==null)
            {
                if(heat.RecordingLive || heat.StopRecordingRequested || heat.RecordingStopped && take?.State!="failed")
                    throw new DomainException("本组已有录像");
            }
            else if(!heat.RecordingLive || take?.CaptureId!=captureId || take.State is not ("starting" or "recording"))
                throw new DomainException("当前录像已变化");
            command=new(Wire.Id(),cameraPeer!,new(TaskCreationOptions.RunContinuationsAsynchronously));
            payload=Wire.Pack("cameraCommand",new{id=command.Id,sessionId=heat.SessionId,heatId,captureId,
                action=captureId==null?"start":"stop",stamp=cameraStamp});
            pendingCamera=command;
            consumedStamp=cameraStamp;
        }
        try
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await command.Peer.Send(payload,timeout.Token);
            var error=await command.Result.Task.WaitAsync(timeout.Token);
            if(error.Length>0)throw new DomainException(error);
        }
        catch(OperationCanceledException){throw new DomainException("手机未确认，请核对录像状态");}
        finally{lock(gate)pendingCamera=null;}
    }
}
