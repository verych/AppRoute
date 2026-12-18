using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using AppRoute.Contracts;

namespace AppRoute.Proxy;

public enum ProxyError
{
    InvalidConfiguration,
    ConnectFailed,
    ConnectTimeout,
    AuthenticationFailed,
    ProtocolError,
    TargetRejected,
    TlsFailed,
    InterfaceUnavailable
}

public sealed class ProxyConnectException(ProxyError reason, string message, Exception? inner = null)
    : IOException(message, inner)
{
    public ProxyError Reason { get; } = reason;
}

public sealed class ProxySession(Socket socket, Stream stream) : IAsyncDisposable
{
    public Socket Socket { get; } = socket;
    public Stream Stream { get; } = stream;

    public async ValueTask DisposeAsync()
    {
        await Stream.DisposeAsync();
        Socket.Dispose();
    }
}

public sealed class ProxyConnector
{
    public const int MaxHttpResponseHeaderBytes = 16 * 1024;

    public async Task<(ProxySession Session, ProxyDefinition SelectedProxy)> ConnectChainAsync(
        IReadOnlyList<ProxyDefinition> chain,
        IReadOnlyDictionary<Guid, ProxyCredentials> credentialsMap,
        DestinationEndpoint destination,
        Action<Socket, ProxyDefinition>? beforeConnect,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(chain);
        ArgumentNullException.ThrowIfNull(credentialsMap);
        if (chain.Count == 0)
            throw new ProxyConnectException(ProxyError.InvalidConfiguration, "Proxy chain is empty.");

        ProxyConnectException? lastError = null;
        foreach (var proxy in chain)
        {
            credentialsMap.TryGetValue(proxy.Id, out var creds);
            if (proxy.HasCredentials != (creds is not null))
            {
                lastError = new ProxyConnectException(ProxyError.InvalidConfiguration,
                    $"Missing DPAPI credentials for proxy '{proxy.Name}'.");
                continue;
            }
            try
            {
                var session = await ConnectAsync(
                    proxy,
                    creds,
                    destination,
                    beforeConnect is null ? null : sock => beforeConnect(sock, proxy),
                    cancellationToken);
                return (session, proxy);
            }
            catch (ProxyConnectException ex)
            {
                lastError = ex;
            }
        }
        throw lastError ?? new ProxyConnectException(ProxyError.ConnectFailed, "All proxies in failover chain failed.");
    }

    public async Task<ProxySession> ConnectAsync(
        ProxyDefinition proxy,
        ProxyCredentials? credentials,
        DestinationEndpoint destination,
        Action<Socket>? beforeConnect,
        CancellationToken cancellationToken)
    {
        Validate(proxy, credentials, destination);
        var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp)
        {
            DualMode = true,
            NoDelay = true
        };
        Stream? stream = null;
        try
        {
            beforeConnect?.Invoke(socket);
            using (var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                connectTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    var connectAddress = IPAddress.Parse(proxy.ConnectAddress ?? proxy.Host.Trim('[', ']'));
                    await socket.ConnectAsync(new IPEndPoint(connectAddress, proxy.Port), connectTimeout.Token);
                }
                catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new ProxyConnectException(ProxyError.ConnectTimeout, "Proxy TCP connect timed out.", ex);
                }
                catch (SocketException ex)
                {
                    throw new ProxyConnectException(ProxyError.ConnectFailed, "Proxy TCP connect failed.", ex);
                }
            }

            stream = new NetworkStream(socket, ownsSocket: false);
            using (var handshakeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                handshakeTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    if (proxy.Protocol == ProxyProtocol.HttpsConnect)
                    {
                        var tls = new SslStream(stream, leaveInnerStreamOpen: false);
                        stream = tls;
                        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                        {
                            TargetHost = proxy.Host.Trim('[', ']'),
                            EnabledSslProtocols = System.Security.Authentication.SslProtocols.None
                        }, handshakeTimeout.Token);
                    }
                    if (proxy.Protocol == ProxyProtocol.Socks5)
                        await NegotiateSocks5Async(stream, credentials, destination, handshakeTimeout.Token);
                    else
                        await NegotiateHttpAsync(stream, credentials, destination, handshakeTimeout.Token);
                }
                catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new ProxyConnectException(ProxyError.ConnectTimeout, "Proxy handshake timed out.", ex);
                }
                catch (System.Security.Authentication.AuthenticationException ex)
                {
                    throw new ProxyConnectException(ProxyError.TlsFailed, "TLS validation of the proxy failed.", ex);
                }
                catch (EndOfStreamException ex)
                {
                    throw new ProxyConnectException(ProxyError.ProtocolError, "Proxy closed an incomplete handshake.", ex);
                }
            }
            return new ProxySession(socket, stream);
        }
        catch
        {
            if (stream is not null) await stream.DisposeAsync();
            socket.Dispose();
            throw;
        }
    }

    private static void Validate(ProxyDefinition proxy, ProxyCredentials? credentials, DestinationEndpoint destination)
    {
        ArgumentNullException.ThrowIfNull(proxy);
        ArgumentNullException.ThrowIfNull(destination);
        if (!Enum.IsDefined(proxy.Protocol) || proxy.Port == 0 || !SafeHost(proxy.Host) ||
            destination.Port == 0 || !SafeHost(destination.Host) ||
            proxy.HasCredentials != (credentials is not null))
            throw new ProxyConnectException(ProxyError.InvalidConfiguration, "Invalid proxy or destination configuration.");
        if (!IPAddress.TryParse(proxy.ConnectAddress ?? proxy.Host.Trim('[', ']'), out _))
            throw new ProxyConnectException(ProxyError.InvalidConfiguration,
                "A proxy hostname requires a literal connect address; implicit system DNS is disabled.");
        if (credentials is not null &&
            (string.IsNullOrEmpty(credentials.UserName) || string.IsNullOrEmpty(credentials.Password)))
            throw new ProxyConnectException(ProxyError.InvalidConfiguration, "Both proxy credential fields are required.");
    }

    private static bool SafeHost(string? host) =>
        !string.IsNullOrWhiteSpace(host) && host.Length <= 253 &&
        !host.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '/' or '\\' or '@') &&
        Uri.CheckHostName(host.Trim('[', ']')) != UriHostNameType.Unknown;

    private static async Task NegotiateSocks5Async(Stream stream, ProxyCredentials? credentials,
        DestinationEndpoint destination, CancellationToken ct)
    {
        var method = credentials is null ? (byte)0 : (byte)2;
        await stream.WriteAsync(new byte[] { 5, 1, method }, ct);
        var reply = new byte[2];
        await stream.ReadExactlyAsync(reply, ct);
        if (reply[0] != 5)
            throw new ProxyConnectException(ProxyError.ProtocolError, "Invalid SOCKS5 method response.");
        if (reply[1] != method)
            throw new ProxyConnectException(ProxyError.AuthenticationFailed, "Proxy refused the required authentication method.");

        if (credentials is not null)
        {
            var user = Encoding.UTF8.GetBytes(credentials.UserName);
            var password = Encoding.UTF8.GetBytes(credentials.Password);
            if (user.Length is < 1 or > 255 || password.Length is < 1 or > 255)
                throw new ProxyConnectException(ProxyError.InvalidConfiguration, "SOCKS5 credentials exceed 255 bytes.");
            var auth = new byte[3 + user.Length + password.Length];
            auth[0] = 1;
            auth[1] = (byte)user.Length;
            user.CopyTo(auth, 2);
            auth[2 + user.Length] = (byte)password.Length;
            password.CopyTo(auth, 3 + user.Length);
            await stream.WriteAsync(auth, ct);
            await stream.ReadExactlyAsync(reply, ct);
            if (reply[0] != 1)
                throw new ProxyConnectException(ProxyError.ProtocolError, "Invalid SOCKS5 authentication response.");
            if (reply[1] != 0)
                throw new ProxyConnectException(ProxyError.AuthenticationFailed, "SOCKS5 authentication failed.");
        }

        byte atyp;
        byte[] address;
        if (IPAddress.TryParse(destination.Host.Trim('[', ']'), out var ip))
        {
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            atyp = ip.AddressFamily == AddressFamily.InterNetwork ? (byte)1 : (byte)4;
            address = ip.GetAddressBytes();
        }
        else
        {
            var ascii = new IdnMapping().GetAscii(destination.Host);
            var host = Encoding.ASCII.GetBytes(ascii);
            if (host.Length is < 1 or > 255)
                throw new ProxyConnectException(ProxyError.InvalidConfiguration, "SOCKS5 destination name is too long.");
            atyp = 3;
            address = new byte[host.Length + 1];
            address[0] = (byte)host.Length;
            host.CopyTo(address, 1);
        }
        var request = new byte[4 + address.Length + 2];
        request[0] = 5;
        request[1] = 1;
        request[3] = atyp;
        address.CopyTo(request, 4);
        request[^2] = (byte)(destination.Port >> 8);
        request[^1] = (byte)destination.Port;
        await stream.WriteAsync(request, ct);

        var header = new byte[4];
        await stream.ReadExactlyAsync(header, ct);
        if (header[0] != 5 || header[2] != 0)
            throw new ProxyConnectException(ProxyError.ProtocolError, "Invalid SOCKS5 CONNECT response.");
        if (header[1] != 0)
            throw new ProxyConnectException(ProxyError.TargetRejected, $"SOCKS5 proxy rejected the target: {header[1]}.");
        var boundLength = header[3] switch
        {
            1 => 4,
            4 => 16,
            3 => await ReadDomainLengthAsync(stream, ct),
            _ => throw new ProxyConnectException(ProxyError.ProtocolError, "Invalid SOCKS5 bound address type.")
        };
        await stream.ReadExactlyAsync(new byte[boundLength + 2], ct);
    }

    private static async Task<int> ReadDomainLengthAsync(Stream stream, CancellationToken ct)
    {
        var length = new byte[1];
        await stream.ReadExactlyAsync(length, ct);
        if (length[0] == 0)
            throw new ProxyConnectException(ProxyError.ProtocolError, "Empty SOCKS5 bound domain.");
        return length[0];
    }

    private static async Task NegotiateHttpAsync(Stream stream, ProxyCredentials? credentials,
        DestinationEndpoint destination, CancellationToken ct)
    {
        var host = destination.Host.Trim('[', ']');
        if (!IPAddress.TryParse(host, out var ip)) host = new IdnMapping().GetAscii(host);
        if (ip?.AddressFamily == AddressFamily.InterNetworkV6) host = $"[{host}]";
        var authority = $"{host}:{destination.Port}";
        var builder = new StringBuilder(256);
        builder.Append("CONNECT ").Append(authority).Append(" HTTP/1.1\r\nHost: ")
            .Append(authority).Append("\r\nProxy-Connection: Keep-Alive\r\n");
        if (credentials is not null)
        {
            var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{credentials.UserName}:{credentials.Password}"));
            builder.Append("Proxy-Authorization: Basic ").Append(token).Append("\r\n");
        }
        builder.Append("\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(builder.ToString()), ct);

        var header = new byte[MaxHttpResponseHeaderBytes];
        var read = 0;
        while (read < header.Length)
        {
            var count = await stream.ReadAsync(header.AsMemory(read, 1), ct);
            if (count == 0) throw new EndOfStreamException();
            read++;
            if (read >= 4 && header[read - 4] == 13 && header[read - 3] == 10 &&
                header[read - 2] == 13 && header[read - 1] == 10)
                break;
        }
        if (read == header.Length && !(header[^4] == 13 && header[^3] == 10 && header[^2] == 13 && header[^1] == 10))
            throw new ProxyConnectException(ProxyError.ProtocolError, "HTTP CONNECT response header is too large.");
        var firstLineEnd = Array.IndexOf(header, (byte)13, 0, read);
        if (firstLineEnd < 0 || firstLineEnd + 1 >= read || header[firstLineEnd + 1] != 10)
            throw new ProxyConnectException(ProxyError.ProtocolError, "Invalid HTTP CONNECT status line.");
        var line = Encoding.ASCII.GetString(header, 0, firstLineEnd);
        if (!line.StartsWith("HTTP/1.", StringComparison.Ordinal) || line.Length < 12 ||
            !int.TryParse(line.AsSpan(9, 3), out var status))
            throw new ProxyConnectException(ProxyError.ProtocolError, "Invalid HTTP CONNECT response.");
        if (status == 407)
            throw new ProxyConnectException(ProxyError.AuthenticationFailed, "HTTP proxy authentication failed.");
        if (status != 200)
            throw new ProxyConnectException(ProxyError.TargetRejected, $"HTTP proxy rejected the target: {status}.");
    }
}
