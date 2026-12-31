using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using Microsoft.AspNetCore.Http;
using System.Text.Json;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

// Pairing material is delivered only over the already trusted Apple USB
// documents service, never by an unauthenticated LAN discovery endpoint.
public sealed class UsbConnectionLease(string deviceId,string server,long now,string? interfaceId=null)
{
    public const long LifetimeUs=8_000_000;
    private readonly CancellationTokenSource revoked = new(TimeSpan.FromMilliseconds(LifetimeUs / 1000));
    public CancellationToken Cancellation => revoked.Token;
    public string? InterfaceId { get; } = interfaceId;
    private IPAddress? peerAddress;

    // Called under the hub gate after validating the interface and local endpoint.
    internal bool AllowsPeer(IPAddress address, bool mainSocket)
    {
        if (peerAddress == null && mainSocket) peerAddress = address;
        return address.Equals(peerAddress);
    }
    public void Revoke() => revoked.Cancel();
    public CancellationTokenSource Link(CancellationToken request) =>
        CancellationTokenSource.CreateLinkedTokenSource(request, Cancellation);
    public string DeviceId { get; }=deviceId;
    public string Server { get; }=server;
    public string Token { get; }=Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
    public string Id { get; }=Wire.Id();
    public long SeenUs { get; private set; }=now;
    public void Seen(long at){if(at>=SeenUs && !Cancellation.IsCancellationRequested){SeenUs=at;revoked.CancelAfter(TimeSpan.FromMilliseconds(LifetimeUs / 1000));}}
    public bool Allows(long at,bool usbEndpoint)=>!Cancellation.IsCancellationRequested&&usbEndpoint&&at>=SeenUs&&at-SeenUs<LifetimeUs;
}

public sealed partial class TimingHub
{
    private readonly Dictionary<string,UsbConnectionLease> usbConnections=[];
    private readonly Dictionary<string,UsbConnectionLease> usbTokens=[];
    private Process? usbHelper;
    private Task? usbHelperTask;
    public string UsbAutoStatus { get; private set; }="打开手机App并插入USB线，等待自动连接";

    private static IPAddress? Ipv4(IPAddress? address) =>
        address?.IsIPv4MappedToIPv6 == true ? address.MapToIPv4() : address;

    private static IEnumerable<NetworkInterface> UsbInterfaces() =>
        NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up &&
            n.Description.Contains("Apple Mobile Device Ethernet", StringComparison.OrdinalIgnoreCase));

    [DllImport("iphlpapi.dll")]
    private static extern uint GetBestInterface(uint destination, out uint index);

    // Only the physical USB helper dials this destination. Keep the public
    // LAN, desktop monitor and direct USB credential domains disjoint.
    private static readonly IPAddress CableAddress = IPAddress.Parse("127.0.0.33");
    private static bool IsCable(HttpContext c) => CableAddress.Equals(Ipv4(c.Connection.LocalIpAddress));
    private bool UsbEndpoint(HttpContext context, UsbConnectionLease lease)
    {
        var local = Ipv4(context.Connection.LocalIpAddress);
        var remote = Ipv4(context.Connection.RemoteIpAddress);
        var server = new Uri(lease.Server);
        if (lease.InterfaceId == "usbmux")
            return IsCable(context) && context.Request.IsHttps && context.Connection.LocalPort == HttpsPort &&
                remote != null && IPAddress.IsLoopback(remote);
        if (!context.Request.IsHttps || local == null || local.ToString() != server.Host || context.Connection.LocalPort != server.Port ||
            remote?.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            return false;
        // A simulated loopback host has no USB courier. Tests can inject a
        // lease explicitly to exercise revocation through the real endpoints.
        if (Simulation && lease.InterfaceId == null && IPAddress.IsLoopback(remote) && IPAddress.IsLoopback(local))
            return true;
        if (remote.Equals(local) || !OperatingSystem.IsWindows()) return false;
        var nic = UsbInterfaces().SingleOrDefault(n => n.Id == lease.InterfaceId);
        var properties = nic?.GetIPProperties();
        if (properties?.GetIPv4Properties() is not { } ipv4) return false;
        uint peer = BitConverter.ToUInt32(remote.GetAddressBytes());
        // Kestrel's accepted TCP socket exposes addresses but no ingress ifIndex.
        // Require the leased local address/port, a directly attached peer subnet
        // and Windows' return route on that same adapter. This cannot attest
        // ingress for a host configured to forward/spoof traffic across interfaces.
        return properties.UnicastAddresses.Any(a => a.Address.Equals(local) && a.IPv4Mask != null &&
            ((peer ^ BitConverter.ToUInt32(a.Address.GetAddressBytes())) & BitConverter.ToUInt32(a.IPv4Mask.GetAddressBytes())) == 0) &&
            GetBestInterface(peer, out uint index) == 0 && index == (uint)ipv4.Index;
    }

    private (string Server, string InterfaceId)? UsbServer()
    {
        var endpoints = UsbInterfaces().SelectMany(n => n.GetIPProperties().UnicastAddresses
            .Where(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            .Select(a => ($"https://{a.Address}:{HttpsPort}", n.Id))).Distinct().ToArray();
        return endpoints.Length == 1 ? endpoints[0] : null;
    }

    private static void CheckRequestLease(HttpContext context)
    {
        context.RequestAborted.ThrowIfCancellationRequested();
        if (context.Items.TryGetValue(typeof(UsbConnectionLease), out var value) && value is UsbConnectionLease lease &&
            !lease.Allows(Wire.NowUs(), true))
            throw new OperationCanceledException(lease.Cancellation);
    }
    public string UsbConnectionHint { get; private set; } = "未连接";
    private void SetUsbStatus(string code)
    {
        string text=UsbStatusText(code);
        lock(gate){
            UsbConnectionHint=code switch
            {
                "connected" or "offer" => "连接中",
                "waiting-network" => "等待有线网络",
                "waiting-usb" => "未连接",
                "waiting-app" => "请打开手机 App",
                "multiple-devices" => "请只连接一台手机",
                "phone-in-use" => "其他手机占用",
                "trust-required" => "请解锁并信任电脑",
                "invalid-identity" => "请更新手机 App",
                "missing-helper" => "缺少连接组件",
                _ => "重连中"
            };
            if(UsbAutoStatus==text)return;
            UsbAutoStatus=text;
        }
        NotifyChanged();
    }
    private void RevokeUsb(string device)
    {
        if(!usbConnections.Remove(device,out var entry))return;
        usbTokens.Remove(entry.Token);tokens.TryRemove(entry.Token,out _);
        entry.Revoke();
        if(sockets.TryGetValue(device,out var peer)&&peer.IsUsb)peer.Abort();
    }
    private object UsbBootstrap(JsonElement request)
    {
        var tls = certificates ?? throw new InvalidOperationException("USB 自动配对需要本机 HTTPS 证书");
        string device=request.TryGetProperty("deviceId",out var d)?d.GetString()??"":"";
        if(!SafeId(device))return new{status="invalid-identity"};
        lock(gate)
        {
            ValidatePhoneBinding(device);
            if(Engine.OnlinePhone is {} online&&online!=device)return new{status="phone-in-use"};
            bool direct=request.TryGetProperty("directApi",out var api) && api.ValueKind==JsonValueKind.Number &&
                api.TryGetInt32(out _) && api.GetInt32() is >=1024 and <=65535;
            (string Server,string InterfaceId)? target=direct ? ($"https://127.0.0.1:{api.GetInt32()}", "usbmux") : UsbServer();
            if(target is not { } endpoint)
            {
                RevokeUsb(device);
                return new{status="waiting-network"};
            }
            if(!usbConnections.TryGetValue(device,out var lease)||lease.Server!=endpoint.Server||lease.InterfaceId!=endpoint.InterfaceId||!lease.Allows(Wire.NowUs(),true))
            {
                RevokeUsb(device);lease=new(device,endpoint.Server,Wire.NowUs(),endpoint.InterfaceId);usbConnections[device]=lease;
                usbTokens[lease.Token]=lease;tokens[lease.Token]=device;
            }
            lease.Seen(Wire.NowUs());
            int? directPort=direct?HttpsPort:null;
            if(Engine.OnlinePhone==device&&sockets.TryGetValue(device,out var peer)&&peer.IsUsb)
                return new{status="connected",directPort};
            return new{status="offer",directPort,connection=new{version=direct?2:1,deviceId=device,server=lease.Server,token=lease.Token,
                bootstrapId=lease.Id,computerId=ComputerId,sessionId=Engine.SessionId,
                rootCertificate=Convert.ToBase64String(tls.Root.RawData),
                serverCertificate=Convert.ToBase64String(tls.Server.RawData)}};
        }
    }
    private static string UsbStatusText(string code)=>code switch{
        "missing-helper"=>"此程序目录缺少USB自动连接组件，请使用完整安装包",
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
        if(!File.Exists(helper)){SetUsbStatus("missing-helper");return;}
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
                        SetUsbStatus(body.GetProperty("status").GetString()??"");
                    }
                    else if(type=="status")
                    {
                        string code=message.GetProperty("code").GetString()??"";
                        if(code is "waiting-usb" or "multiple-devices" or "trust-required" or "waiting-app" or "invalid-identity")lock(gate)foreach(var device in usbConnections.Keys.ToArray())RevokeUsb(device);
                        SetUsbStatus(code);
                    }
                }
                await errors;
            }
            catch(Exception ex)when(ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or JsonException){SetUsbStatus("retrying");}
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
