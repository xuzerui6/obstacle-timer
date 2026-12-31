using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ObstacleTimer.Core;
using ObstacleTimer.Desktop;

internal static class UsbLeaseTests
{
    private sealed class PausedChunk : HttpContent
    {
        public TaskCompletionSource FinishedWritingPrefix { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override bool TryComputeLength(out long length) { length = 131072; return true; }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(new byte[70_000]);
            await stream.FlushAsync();
            FinishedWritingPrefix.TrySetResult();
            await Release.Task;
            await stream.WriteAsync(new byte[61_072]);
        }
    }

    public static async Task Run(Action<bool,string> check)
    {
        const string device = "leased-phone", id = "lease-original";
        int port = TestPorts.Pair();
        string folder = Path.Combine(Path.GetTempPath(), "usb-lease-" + Wire.Id());
        await using var hub = new TimingHub(folder, port, true);
        string origin = $"https://127.0.0.1:{port+1}";
        var lease = new UsbConnectionLease(device, origin, Wire.NowUs());
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var tokens = (ConcurrentDictionary<string,string>)typeof(TimingHub).GetField("tokens",fields)!.GetValue(hub)!;
        var usbTokens = (Dictionary<string,UsbConnectionLease>)typeof(TimingHub).GetField("usbTokens",fields)!.GetValue(hub)!;
        tokens[lease.Token] = device; usbTokens[lease.Token] = lease;
        await hub.StartAsync();
        var cable = new UsbConnectionLease("usb33", "https://127.0.0.1:49999", Wire.NowUs(), "usbmux");
        bool Accepts(string local, string remote, string scheme, int target)
        {
            var c = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            c.Request.Scheme=scheme;
            c.Connection.LocalIpAddress=IPAddress.Parse(local);
            c.Connection.RemoteIpAddress=IPAddress.Parse(remote);
            c.Connection.LocalPort=target;
            return (bool)typeof(TimingHub).GetMethod("UsbEndpoint",fields)!.Invoke(hub,[c,cable])!;
        }
        check(Accepts("::ffff:127.0.0.33", "127.0.0.1", "https", port+1), "dedicated cable HTTPS endpoint");
        check(!Accepts("127.0.0.1", "127.0.0.1", "https", port+1) &&
              !Accepts("127.0.0.33", "10.0.0.1", "https", port+1) &&
              !Accepts("127.0.0.33", "127.0.0.1", "http", port+1) &&
              !Accepts("127.0.0.33", "127.0.0.1", "https", port),
              "direct USB admission rejects ordinary loopback, LAN peers, HTTP and wrong port");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var http = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_,_,_,_) => true })
            { BaseAddress = new Uri(origin) };
        http.DefaultRequestHeaders.Authorization = new("Bearer",lease.Token);
        using (var wrongEndpoint = await http.GetAsync($"http://127.0.0.1:{port}/api/native/session",timeout.Token))
            check(wrongEndpoint.StatusCode==HttpStatusCode.Unauthorized,"a lease cannot admit a request on the other listener");
        using (var noSocket = await http.GetAsync("/api/native/session",timeout.Token))
            check(noSocket.StatusCode==HttpStatusCode.Unauthorized,"an unbound USB lease cannot admit an HTTP request before its main socket");

        async Task<ClientWebSocket> Connect(string path)
        {
            var socket = new ClientWebSocket();
            socket.Options.RemoteCertificateValidationCallback = (_,_,_,_) => true;
            socket.Options.SetRequestHeader("Authorization","Bearer "+lease.Token);
            await socket.ConnectAsync(new Uri(origin.Replace("https:","wss:")+path),timeout.Token);
            return socket;
        }

        using var main = await Connect("/api/ws");
        while (hub.Engine.OnlinePhone != device) await Task.Delay(10,timeout.Token);
        using var hfr = await Connect("/api/native/hfr/ws?sessionId="+hub.Engine.SessionId);
        var manifest = new TimingHub.NativeRecording(id,device,hub.Engine.SessionId,null,"2026-12-09T00:00:00Z",hub.ComputerId);
        using (var response = await http.PostAsync("/api/native/recordings",
            new StringContent(JsonSerializer.Serialize(manifest,Wire.Json),Encoding.UTF8,"application/json"),timeout.Token))
            response.EnsureSuccessStatusCode();
        using var chunk = new PausedChunk();
        string hash = Convert.ToHexString(SHA256.HashData(new byte[131072])).ToLowerInvariant();
        var upload = http.PostAsync($"/api/native/recordings/{id}/video?offset=0&length=131072&sha256={hash}",chunk,timeout.Token);
        string partial = Path.Combine(folder,"native-recordings",id,"video.mp4.part");
        try
        {
            await chunk.FinishedWritingPrefix.Task.WaitAsync(timeout.Token);
            while (!File.Exists(partial) || new FileInfo(partial).Length == 0)
                await Task.Delay(10,timeout.Token);
            var receive = hfr.ReceiveAsync(new ArraySegment<byte>(new byte[32]),timeout.Token);
            lease.Revoke();
            bool closed;
            try { closed = (await receive).MessageType == WebSocketMessageType.Close; }
            catch (WebSocketException) { closed = true; }
            check(closed,"revoking the main USB lease aborts the already-admitted HFR socket");
            while (new FileInfo(partial).Length != 0) await Task.Delay(10,timeout.Token);
            check(!File.Exists(Path.ChangeExtension(partial,null)),"revoked in-flight chunk rolls back without promoting an original or issuing a receipt");
        }
        finally { chunk.Release.TrySetResult(); }
        try
        {
            using var response = await upload;
            check(!response.IsSuccessStatusCode,"revoked USB request cannot acknowledge the in-flight chunk");
        }
        catch (HttpRequestException) { check(!timeout.IsCancellationRequested,"revoked upload connection closes before the client times out"); }
        using var after = await http.GetAsync($"/api/native/recordings/{id}/video",timeout.Token);
        check(after.StatusCode==HttpStatusCode.Unauthorized,"a revoked token cannot query or finish a receipt");
    }
}
