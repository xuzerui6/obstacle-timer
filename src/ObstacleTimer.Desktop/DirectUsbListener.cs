using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using System.Xml.Linq;
using ObstacleTimer.Core;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.Logging.Abstractions;

namespace ObstacleTimer.Desktop;

// A virtual Kestrel listener. Only already connected usbmux sockets can
// enter it. No second TCP hop or Python scheduling in the sync path.
internal sealed class DirectUsbListener : IConnectionListenerFactory,
    IConnectionListenerFactorySelector, IConnectionListener
{
    internal sealed class Endpoint : EndPoint
    {
        public override string ToString() => "usb-direct";
    }
    public EndPoint EndPoint { get; } = new Endpoint();
    public bool CanBind(EndPoint endpoint) => ReferenceEquals(endpoint, EndPoint);
    public ValueTask<IConnectionListener> BindAsync(EndPoint endpoint, CancellationToken cancellationToken = default)
        => CanBind(endpoint) ? ValueTask.FromResult<IConnectionListener>(this) : throw new NotSupportedException();

    private readonly Channel<(Socket Socket, UsbConnectionLease Lease)> incoming =
        Channel.CreateBounded<(Socket, UsbConnectionLease)>(8);
    private readonly SocketConnectionContextFactory factory = new(new SocketConnectionFactoryOptions
        { IOQueueCount = 0 }, NullLogger.Instance);
    private readonly CancellationTokenSource stopping = new();
    private readonly SemaphoreSlim capacity = new(16);

    internal void Start(UsbConnectionLease lease, int device, int mux, byte[] proof,
        Func<string,string,string,long,long,byte[]?> sign)
    {
        // Keep two cable lanes ready for new TLS clients (control, preview,
        // original upload). An idle lane doesn't own any Kestrel connection.
        for (int i = 0; i < 2; i++) _ = Task.Run(async () =>
        {
            using var lifetime = lease.Link(stopping.Token);
            var token = lifetime.Token;
            while (!token.IsCancellationRequested)
            {
                Socket? socket = null;
                try
                {
                    socket = new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp) { NoDelay = true };
                    using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        timeout.CancelAfter(4000);
                        await OpenLane(socket,device,mux,proof,timeout.Token);
                    }
                    byte[] ready = new byte[1];
                    await Read(socket, ready, token);
                    if (ready[0] == 2)
                    {
                        if (!capacity.Wait(0)) throw new IOException("USB lane limit");
                        _ = ServeClock(socket,lease,sign);
                        socket = null;
                        continue;
                    }
                    if (ready[0] != 1) throw new IOException("USB channel not ready");
                    await incoming.Writer.WriteAsync((socket,lease), token);
                    socket = null;
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException
                    or System.Xml.XmlException or ChannelClosedException or ObjectDisposedException)
                {
                    if (token.IsCancellationRequested) break;
                    await Task.Delay(400);
                }
                finally { socket?.Dispose(); }
            }
        });
    }

    // Measure the actual receive boundary before any parsing or application
    // dispatch. Each request and reply is authenticated with the live cable
    // lease. The archived clock proof is identical to the HTTPS/WSS path.
    private Task ServeClock(Socket socket, UsbConnectionLease lease,
        Func<string,string,string,long,long,byte[]?> sign)
        => Task.Factory.StartNew(() =>
    {
        try
        {
            // A bounded, blocking reader avoids thread pool queuing behind video
            // uploads. Closing the lease must also unblock an idle USB read.
            Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;
            using var lifetime = lease.Link(stopping.Token);
            using var interrupt = lifetime.Token.Register(socket.Dispose);
            socket.Blocking = true;
            socket.ReceiveTimeout = socket.SendTimeout = 6000;
            using var stream = new NetworkStream(socket, ownsSocket:false);
            byte[] key=Encoding.UTF8.GetBytes(lease.Token);
            byte[] request=new byte[288], reply=new byte[544];
            while (!lifetime.IsCancellationRequested)
            {
                stream.ReadExactly(request);
                long t2=Wire.NowUs();
                if (!CryptographicOperations.FixedTimeEquals(
                        HMACSHA256.HashData(key, request.AsSpan(0,256)),request.AsSpan(256))) break;
                var parts=Encoding.ASCII.GetString(request,0,256).TrimEnd(' ').Split('|');
                if (parts.Length!=4 || !long.TryParse(parts[3],out long t1) || t1<=0) break;
                var data=sign(parts[0],parts[1],parts[2],t1,t2);
                if(data==null || data.Length>512) break;
                reply.AsSpan(0,512).Fill(32);
                data.CopyTo(reply,0);
                HMACSHA256.HashData(key,reply.AsSpan(0,512),reply.AsSpan(512));
                stream.Write(reply);
            }
        }
        catch(Exception ex) when(ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException) {}
        finally { socket.Dispose(); capacity.Release(); }
    }, CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);

    private static async Task Read(Socket socket, Memory<byte> buffer, CancellationToken token)
    {
        while (!buffer.IsEmpty)
        {
            int n = await socket.ReceiveAsync(buffer, SocketFlags.None, token);
            if (n == 0) throw new EndOfStreamException();
            buffer = buffer[n..];
        }
    }
    private static async Task Write(Socket socket, ReadOnlyMemory<byte> buffer, CancellationToken token)
    {
        while (!buffer.IsEmpty)
        {
            int n = await socket.SendAsync(buffer, SocketFlags.None, token);
            if (n == 0) throw new EndOfStreamException();
            buffer = buffer[n..];
        }
    }

    private static async Task OpenLane(Socket socket, int device, int mux, byte[] proof, CancellationToken token)
    {
        await socket.ConnectAsync(IPAddress.Loopback,27015,token);
        // Apple's local Windows USB service uses a little-endian usbmux
        // header. The port number inside its plist is in network byte order.
        var body = Encoding.UTF8.GetBytes($"""
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0"><dict>
            <key>MessageType</key><string>Connect</string>
            <key>ProgName</key><string>ObstacleTimer</string>
            <key>ClientVersionString</key><string>1.0</string>
            <key>kLibUSBMuxVersion</key><integer>3</integer>
            <key>DeviceID</key><integer>{device}</integer>
            <key>PortNumber</key><integer>{BinaryPrimitives.ReverseEndianness((ushort)mux)}</integer>
            </dict></plist>
            """);
        var header = new byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(header,body.Length + 16);
        header[4]=1; header[8]=8; header[12]=1;
        await Write(socket,header,token);
        await Write(socket,body,token);
        await Read(socket,header,token);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is < 17 or > 65536 || BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8))!=8)
            throw new IOException("Unexpected Apple USB reply");
        byte[] response = new byte[length-16];
        await Read(socket,response,token);
        var dictionary = XDocument.Parse(Encoding.UTF8.GetString(response)).Root?.Element("dict");
        if (dictionary?.Elements("key").FirstOrDefault(k=>k.Value=="Number")?.NextNode is not XElement result ||
            result.Name!="integer" || result.Value!="0") throw new IOException("USB app unavailable");
        var challenge = new byte[32];
        await Read(socket,challenge,token);
        await Write(socket,HMACSHA256.HashData(proof,challenge),token);
    }

    public async ValueTask<ConnectionContext?> AcceptAsync(CancellationToken cancellationToken = default)
    {
        while (await incoming.Reader.WaitToReadAsync(cancellationToken))
        {
            if (!incoming.Reader.TryRead(out var item)) continue;
            if (!item.Lease.Allows(ObstacleTimer.Core.Wire.NowUs(),true) || !capacity.Wait(0))
            { item.Socket.Dispose(); continue; }
            var connection = factory.Create(item.Socket);
            connection.Items[typeof(UsbConnectionLease)] = item.Lease;
            var registration = item.Lease.Cancellation.Register(()=>connection.Abort());
            connection.ConnectionClosed.Register(()=>{registration.Dispose();capacity.Release();});
            return connection;
        }
        return null;
    }
    public ValueTask UnbindAsync(CancellationToken cancellationToken = default)
    {
        stopping.Cancel();
        incoming.Writer.TryComplete();
        while(incoming.Reader.TryRead(out var item))item.Socket.Dispose();
        return ValueTask.CompletedTask;
    }
    public async ValueTask DisposeAsync()
    {
        await UnbindAsync();
        factory.Dispose();
    }
}
