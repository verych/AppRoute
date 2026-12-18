using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using AppRoute.Contracts;

namespace AppRoute.Proxy;

// RFC 1928 SOCKS5 UDP ASSOCIATE session with live TCP control channel supervision
// and strict relay source validation (fail-closed on control channel close).
public sealed class Socks5UdpAssociateSession : IAsyncDisposable
{
    public const int MaxUdpPayloadBytes = 65000;

    private readonly Socket controlSocket;
    private readonly NetworkStream controlStream;
    private readonly Socket udpSocket;
    private readonly IPEndPoint relayEndpoint;
    private readonly CancellationTokenSource lifetimeCts = new();
    private readonly Task controlMonitorTask;
    private int closed;

    private Socks5UdpAssociateSession(
        Socket controlSocket,
        NetworkStream controlStream,
        Socket udpSocket,
        IPEndPoint relayEndpoint)
    {
        this.controlSocket = controlSocket;
        this.controlStream = controlStream;
        this.udpSocket = udpSocket;
        this.relayEndpoint = relayEndpoint;
        controlMonitorTask = MonitorControlChannelAsync();
    }

    public IPEndPoint RelayEndpoint => relayEndpoint;
    public bool IsAlive => Volatile.Read(ref closed) == 0 && !lifetimeCts.IsCancellationRequested;
    public CancellationToken ClosedToken => lifetimeCts.Token;

    public static async Task<Socks5UdpAssociateSession> OpenAsync(
        ProxyDefinition proxy,
        ProxyCredentials? credentials,
        Action<Socket>? beforeControlConnect,
        Action<Socket>? beforeUdpBind,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(proxy);
        if (proxy.Protocol != ProxyProtocol.Socks5 || !proxy.EnableUdpAssociate)
            throw new ProxyConnectException(ProxyError.InvalidConfiguration, "Proxy does not enable SOCKS5 UDP ASSOCIATE.");
        if (proxy.HasCredentials != (credentials is not null))
            throw new ProxyConnectException(ProxyError.InvalidConfiguration, "Missing credentials for SOCKS5 UDP ASSOCIATE.");

        var connectAddress = IPAddress.Parse(proxy.ConnectAddress ?? proxy.Host.Trim('[', ']'));
        var controlSocket = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp)
        {
            DualMode = true,
            NoDelay = true
        };
        NetworkStream? controlStream = null;
        Socket? udpSocket = null;

        try
        {
            beforeControlConnect?.Invoke(controlSocket);
            using (var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                connectTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                await controlSocket.ConnectAsync(new IPEndPoint(connectAddress, proxy.Port), connectTimeout.Token);
            }

            controlStream = new NetworkStream(controlSocket, ownsSocket: false);
            using (var hsTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                hsTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                var method = credentials is null ? (byte)0 : (byte)2;
                await controlStream.WriteAsync(new byte[] { 5, 1, method }, hsTimeout.Token);
                var reply = new byte[2];
                await controlStream.ReadExactlyAsync(reply, hsTimeout.Token);
                if (reply[0] != 5)
                    throw new ProxyConnectException(ProxyError.ProtocolError, "Invalid SOCKS5 UDP ASSOCIATE greeting.");
                if (reply[1] != method)
                    throw new ProxyConnectException(ProxyError.AuthenticationFailed, "SOCKS5 proxy rejected authentication method.");

                if (credentials is not null)
                {
                    var u = Encoding.UTF8.GetBytes(credentials.UserName);
                    var p = Encoding.UTF8.GetBytes(credentials.Password);
                    if (u.Length is < 1 or > 255 || p.Length is < 1 or > 255)
                        throw new ProxyConnectException(ProxyError.InvalidConfiguration, "SOCKS5 credentials exceed 255 bytes.");
                    var auth = new byte[3 + u.Length + p.Length];
                    auth[0] = 1;
                    auth[1] = (byte)u.Length;
                    u.CopyTo(auth, 2);
                    auth[2 + u.Length] = (byte)p.Length;
                    p.CopyTo(auth, 3 + u.Length);
                    await controlStream.WriteAsync(auth, hsTimeout.Token);
                    await controlStream.ReadExactlyAsync(reply, hsTimeout.Token);
                    if (reply[0] != 1 || reply[1] != 0)
                        throw new ProxyConnectException(ProxyError.AuthenticationFailed, "SOCKS5 UDP ASSOCIATE authentication failed.");
                }

                // CMD = 0x03 (UDP ASSOCIATE), DST.ADDR = 0.0.0.0:0 (or [::]:0)
                var assocReq = connectAddress.AddressFamily == AddressFamily.InterNetworkV6
                    ? new byte[] { 5, 3, 0, 4, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }
                    : new byte[] { 5, 3, 0, 1, 0, 0, 0, 0, 0, 0 };
                await controlStream.WriteAsync(assocReq, hsTimeout.Token);

                var hdr = new byte[4];
                await controlStream.ReadExactlyAsync(hdr, hsTimeout.Token);
                if (hdr[0] != 5 || hdr[2] != 0)
                    throw new ProxyConnectException(ProxyError.ProtocolError, "Invalid SOCKS5 UDP ASSOCIATE response.");
                if (hdr[1] != 0)
                    throw new ProxyConnectException(ProxyError.TargetRejected, $"SOCKS5 UDP ASSOCIATE rejected: {hdr[1]}.");

                IPAddress bndAddr;
                if (hdr[3] == 1)
                {
                    var b = new byte[4];
                    await controlStream.ReadExactlyAsync(b, hsTimeout.Token);
                    bndAddr = new IPAddress(b);
                }
                else if (hdr[3] == 4)
                {
                    var b = new byte[16];
                    await controlStream.ReadExactlyAsync(b, hsTimeout.Token);
                    bndAddr = new IPAddress(b);
                }
                else
                {
                    throw new ProxyConnectException(ProxyError.ProtocolError, "SOCKS5 UDP ASSOCIATE returned unsupported BND.ATYP.");
                }
                var portBytes = new byte[2];
                await controlStream.ReadExactlyAsync(portBytes, hsTimeout.Token);
                var bndPort = BinaryPrimitives.ReadUInt16BigEndian(portBytes);
                if (bndPort == 0)
                    throw new ProxyConnectException(ProxyError.ProtocolError, "SOCKS5 UDP ASSOCIATE returned port 0.");

                // RFC 1928: unspecified 0.0.0.0 / :: means use the proxy server's own IP.
                if (bndAddr.Equals(IPAddress.Any) || bndAddr.Equals(IPAddress.IPv6Any))
                    bndAddr = connectAddress;

                var relayEp = new IPEndPoint(bndAddr, bndPort);
                udpSocket = new Socket(bndAddr.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
                udpSocket.Bind(new IPEndPoint(bndAddr.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
                beforeUdpBind?.Invoke(udpSocket);

                return new Socks5UdpAssociateSession(controlSocket, controlStream, udpSocket, relayEp);
            }
        }
        catch (ProxyConnectException)
        {
            udpSocket?.Dispose();
            if (controlStream is not null) await controlStream.DisposeAsync();
            controlSocket.Dispose();
            throw;
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException)
        {
            udpSocket?.Dispose();
            if (controlStream is not null) await controlStream.DisposeAsync();
            controlSocket.Dispose();
            throw new ProxyConnectException(ProxyError.ConnectFailed, $"SOCKS5 UDP ASSOCIATE failed: {ex.Message}", ex);
        }
    }

    public int SendDatagram(IPAddress destinationAddress, ushort destinationPort, ReadOnlySpan<byte> payload)
    {
        if (!IsAlive || payload.Length > MaxUdpPayloadBytes) return 0;
        var packet = EncodeUdpDatagram(destinationAddress, destinationPort, payload);
        return udpSocket.SendTo(packet, SocketFlags.None, relayEndpoint);
    }

    public async Task<(IPAddress SourceAddress, ushort SourcePort, byte[] Payload)?> ReceiveDatagramAsync(
        byte[] receiveBuffer,
        CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetimeCts.Token);
        EndPoint anyRemote = new IPEndPoint(
            relayEndpoint.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);

        while (!linked.IsCancellationRequested)
        {
            var result = await udpSocket.ReceiveFromAsync(receiveBuffer, SocketFlags.None, anyRemote, linked.Token);
            if (result.ReceivedBytes <= 0 || result.RemoteEndPoint is not IPEndPoint sender)
                continue;

            // Reject spoofed UDP packets not originating from the negotiated SOCKS5 UDP relay endpoint.
            var senderIp = sender.Address.IsIPv4MappedToIPv6 ? sender.Address.MapToIPv4() : sender.Address;
            var expectedIp = relayEndpoint.Address.IsIPv4MappedToIPv6 ? relayEndpoint.Address.MapToIPv4() : relayEndpoint.Address;
            if (!senderIp.Equals(expectedIp) || sender.Port != relayEndpoint.Port)
                continue;

            if (TryDecodeUdpDatagram(receiveBuffer.AsSpan(0, result.ReceivedBytes), out var srcAddr, out var srcPort, out var payloadSpan))
                return (srcAddr, srcPort, payloadSpan.ToArray());
        }
        return null;
    }

    public static byte[] EncodeUdpDatagram(IPAddress destinationAddress, ushort destinationPort, ReadOnlySpan<byte> payload)
    {
        if (destinationAddress.IsIPv4MappedToIPv6)
            destinationAddress = destinationAddress.MapToIPv4();

        var isV6 = destinationAddress.AddressFamily == AddressFamily.InterNetworkV6;
        var addrBytes = destinationAddress.GetAddressBytes();
        var headerLen = 4 + addrBytes.Length + 2;
        var frame = new byte[headerLen + payload.Length];
        frame[0] = 0; // RSV
        frame[1] = 0; // RSV
        frame[2] = 0; // FRAG = 0 (unfragmented)
        frame[3] = isV6 ? (byte)4 : (byte)1;
        addrBytes.CopyTo(frame, 4);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4 + addrBytes.Length, 2), destinationPort);
        payload.CopyTo(frame.AsSpan(headerLen));
        return frame;
    }

    public static bool TryDecodeUdpDatagram(
        ReadOnlySpan<byte> frame,
        out IPAddress sourceAddress,
        out ushort sourcePort,
        out ReadOnlySpan<byte> payload)
    {
        sourceAddress = IPAddress.None;
        sourcePort = 0;
        payload = default;

        // RSV(2) + FRAG(1) + ATYP(1) + min addr(4) + port(2) = 10
        if (frame.Length < 10 || frame[0] != 0 || frame[1] != 0 || frame[2] != 0)
            return false;

        int addrLen;
        if (frame[3] == 1)
        {
            addrLen = 4;
            if (frame.Length < 4 + addrLen + 2) return false;
            sourceAddress = new IPAddress(frame.Slice(4, 4));
        }
        else if (frame[3] == 4)
        {
            addrLen = 16;
            if (frame.Length < 4 + addrLen + 2) return false;
            sourceAddress = new IPAddress(frame.Slice(4, 16));
        }
        else
        {
            return false;
        }

        sourcePort = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(4 + addrLen, 2));
        if (sourcePort == 0) return false;
        payload = frame[(4 + addrLen + 2)..];
        return true;
    }

    private async Task MonitorControlChannelAsync()
    {
        var probe = new byte[1];
        try
        {
            while (!lifetimeCts.IsCancellationRequested)
            {
                var n = await controlStream.ReadAsync(probe, lifetimeCts.Token);
                if (n == 0) break; // Control TCP closed by proxy -> tear down UDP immediately (RFC 1928).
            }
        }
        catch { }
        finally
        {
            TerminateCore();
        }
    }

    private void TerminateCore()
    {
        if (Interlocked.Exchange(ref closed, 1) != 0) return;
        try { lifetimeCts.Cancel(); } catch { }
        try { udpSocket.Dispose(); } catch { }
        try { controlStream.Dispose(); } catch { }
        try { controlSocket.Dispose(); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        TerminateCore();
        try { await controlMonitorTask; } catch { }
        lifetimeCts.Dispose();
    }
}
