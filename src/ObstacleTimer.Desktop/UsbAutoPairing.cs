using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text.Json;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

// Pairing material is delivered only over the already trusted Apple USB
// documents service, never by an unauthenticated LAN discovery endpoint.
public sealed class UsbConnectionLease(string deviceId,string server,long now)
{
    public const long LifetimeUs=8_000_000;
    public string DeviceId { get; }=deviceId;
    public string Server { get; }=server;
    public string Token { get; }=Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
    public string Id { get; }=Wire.Id();
    public long SeenUs { get; private set; }=now;
    public void Seen(long at){if(at>=SeenUs)SeenUs=at;}
    public bool Allows(long at,bool usbEndpoint)=>usbEndpoint&&at>=SeenUs&&at-SeenUs<LifetimeUs;
}

public sealed partial class TimingHub
{
    private readonly Dictionary<string,UsbConnectionLease> usbConnections=[];
    private readonly Dictionary<string,UsbConnectionLease> usbTokens=[];
    private Process? usbHelper;
    private Task? usbHelperTask;
    public string UsbAutoStatus { get; private set; }="打开手机App并插入USB线，等待自动连接";

    private static bool UsbEndpoint(IPAddress? address)
    {
        if(address?.IsIPv4MappedToIPv6==true)address=address.MapToIPv4();
        return address!=null&&NetworkInterface.GetAllNetworkInterfaces().Any(n=>
            n.OperationalStatus==OperationalStatus.Up&&n.Description.Contains("Apple Mobile Device Ethernet",StringComparison.OrdinalIgnoreCase)&&
            n.GetIPProperties().UnicastAddresses.Any(a=>a.Address.Equals(address)));
    }
    private string? UsbServer()
    {
        var addresses=NetworkInterface.GetAllNetworkInterfaces().Where(n=>n.OperationalStatus==OperationalStatus.Up&&
            n.Description.Contains("Apple Mobile Device Ethernet",StringComparison.OrdinalIgnoreCase))
            .SelectMany(n=>n.GetIPProperties().UnicastAddresses).Where(a=>a.Address.AddressFamily==System.Net.Sockets.AddressFamily.InterNetwork)
            .Select(a=>a.Address.ToString()).Distinct().ToArray();
        return addresses.Length==1?$"https://{addresses[0]}:{HttpsPort}":null;
    }
    private void SetUsbStatus(string text){lock(gate){if(UsbAutoStatus==text)return;UsbAutoStatus=text;}NotifyChanged();}
    private void RevokeUsb(string device)
    {
        if(!usbConnections.Remove(device,out var entry))return;
        usbTokens.Remove(entry.Token);tokens.TryRemove(entry.Token,out _);
        if(sockets.TryGetValue(device,out var peer)&&peer.IsUsb)peer.Abort();
    }
    private object UsbBootstrap(JsonElement request)
    {
        string device=request.TryGetProperty("deviceId",out var d)?d.GetString()??"":"";
        if(!SafeId(device))return new{status="invalid-identity"};
        lock(gate)
        {
            ValidatePhoneBinding(device);
            if(Engine.OnlinePhone is {} online&&online!=device)return new{status="phone-in-use"};
            string? endpoint=UsbServer();if(endpoint==null)return new{status="waiting-network"};
            if(!usbConnections.TryGetValue(device,out var lease)||lease.Server!=endpoint)
            {
                RevokeUsb(device);lease=new(device,endpoint,Wire.NowUs());usbConnections[device]=lease;
                usbTokens[lease.Token]=lease;tokens[lease.Token]=device;
            }
            lease.Seen(Wire.NowUs());
            if(Engine.OnlinePhone==device&&sockets.TryGetValue(device,out var peer)&&peer.IsUsb)
                return new{status="connected"};
            string idPath=Path.Combine(DataDirectory,"usb-computer-id");
            if(!File.Exists(idPath))File.WriteAllText(idPath,Wire.Id());
            string computer=File.ReadAllText(idPath).Trim();if(!SafeId(computer))throw new DomainException("电脑USB连接标识损坏，请从备份恢复");
            return new{status="offer",connection=new{version=1,deviceId=device,server=endpoint,token=lease.Token,
                bootstrapId=lease.Id,computerId=computer,sessionId=Engine.SessionId,
                rootCertificate=Convert.ToBase64String(certificates.Root.RawData),
                serverCertificate=Convert.ToBase64String(certificates.Server.RawData)}};
        }
    }
    private static string UsbStatusText(string code)=>code switch{
        "connected"=>"USB有线已自动连接，无需扫码",
        "offer"=>"USB已识别，正在自动连接手机App…",
        "waiting-network"=>"USB已识别，等待苹果有线网络就绪",
        "waiting-usb"=>"等待插入USB线；手机App打开后会自动连接",
        "waiting-app"=>"USB已识别，请打开手机App0.5.5或更新版本",
        "multiple-devices"=>"检测到多台USB手机，请只保留一台终点手机",
        "phone-in-use"=>"当前已有另一台终点手机在线，保留现有连接",
        "trust-required"=>"请解锁手机，并在系统提示时信任这台电脑",
        "invalid-identity"=>"手机连接信息尚未就绪，请打开新版App",
        _=>"USB自动连接暂未就绪，正在重试；原片保留"
    };
    private async Task WatchUsbPairing(CancellationToken cancel)
    {
        string helper=Path.Combine(AppContext.BaseDirectory,"usb-pairing","ObstacleTimer.UsbPair.exe");
        if(!File.Exists(helper)){SetUsbStatus("此程序目录缺少USB自动连接组件，请使用完整安装包");return;}
        while(!cancel.IsCancellationRequested)
        {
            try
            {
                var info=new ProcessStartInfo(helper){UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden,
                    RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true};
                var worker=Process.Start(info)??throw new IOException("USB helper did not start");usbHelper=worker;
                // Suppress child diagnostics: neither pairing data nor USB pair
                // records may be emitted to the desktop log.
                var errors=Task.Run(async()=>{while(await worker.StandardError.ReadLineAsync(cancel)!=null){}},cancel);
                while(!cancel.IsCancellationRequested)
                {
                    var lineTask=worker.StandardOutput.ReadLineAsync(cancel).AsTask();
                    while(!lineTask.IsCompleted)
                    {
                        await Task.WhenAny(lineTask,Task.Delay(1000,cancel));
                        cancel.ThrowIfCancellationRequested();
                        lock(gate)foreach(var device in usbConnections.Where(x=>!x.Value.Allows(Wire.NowUs(),true)).Select(x=>x.Key).ToArray())RevokeUsb(device);
                    }
                    string? line=await lineTask;if(line==null)break;if(line.Length>65536)throw new IOException("USB helper message too large");
                    using var doc=JsonDocument.Parse(line);var message=doc.RootElement;
                    string type=message.GetProperty("type").GetString()??"";
                    if(type=="prepare")
                    {
                        object reply;try{reply=UsbBootstrap(message);}catch(DomainException){reply=new{status="phone-in-use"};}
                        var body=JsonSerializer.SerializeToElement(reply,Wire.Json);
                        await worker.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new{type="reply",id=message.GetProperty("id").GetString(),data=body},Wire.Json));
                        await worker.StandardInput.FlushAsync(cancel);
                        SetUsbStatus(UsbStatusText(body.GetProperty("status").GetString()??""));
                    }
                    else if(type=="status")
                    {
                        string code=message.GetProperty("code").GetString()??"";
                        if(code is "waiting-usb" or "multiple-devices")lock(gate)foreach(var device in usbConnections.Keys.ToArray())RevokeUsb(device);
                        SetUsbStatus(UsbStatusText(code));
                    }
                }
                await errors;
            }
            catch(Exception ex)when(ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or JsonException){SetUsbStatus(UsbStatusText("retrying"));}
            finally
            {
                var worker=usbHelper;usbHelper=null;
                try{if(worker is {HasExited:false})worker.Kill(true);}catch(InvalidOperationException){}
                worker?.Dispose();
                lock(gate)foreach(var device in usbConnections.Keys.ToArray())RevokeUsb(device);
            }
            if(!cancel.IsCancellationRequested)await Task.Delay(3000,cancel);
        }
    }
}
