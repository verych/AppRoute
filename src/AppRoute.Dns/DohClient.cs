using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Security.Authentication;
using AppRoute.Contracts;
using AppRoute.Proxy;

namespace AppRoute.Dns;

public sealed class DohClient(
    ProxyConnector? connector = null,
    RemoteCertificateValidationCallback? certificateValidationCallback = null,
    Action<Socket, IPAddress>? beforeProxyConnect = null) : IDisposable
{
    public const int MaxHeaderBytes = 16 * 1024;
    public const int MaxDnsMessageBytes = 65535;
    private readonly ProxyConnector proxyConnector = connector ?? new ProxyConnector();
    private readonly RemoteCertificateValidationCallback? certCallback = certificateValidationCallback;
    private readonly Action<Socket, IPAddress>? beforeProxyConnect = beforeProxyConnect;
    private readonly ConcurrentDictionary<ClientPoolKey, HttpClient> clients = new();

    private readonly record struct ClientPoolKey(
        Guid ProxyId,
        ProxyProtocol Protocol,
        string ProxyHost,
        ushort ProxyPort,
        string? ProxyConnectAddress,
        string DohHost,
        ushort DohPort,
        string? BootstrapIp);

    public static void ValidateEndpoint(DohEndpointDefinition endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (string.IsNullOrWhiteSpace(endpoint.Host) ||
            endpoint.Host.Any(static c => c is '\r' or '\n' or ' '))
            throw new ArgumentException("DoH host is invalid.", nameof(endpoint));
        if (endpoint.Port == 0)
            throw new ArgumentOutOfRangeException(nameof(endpoint), "DoH port must be nonzero.");
        if (string.IsNullOrWhiteSpace(endpoint.Path) || !endpoint.Path.StartsWith('/') ||
            endpoint.Path.Any(static c => c is '\r' or '\n' or ' '))
            throw new ArgumentException("DoH path must start with '/' without whitespace or newlines.", nameof(endpoint));
        if (!string.IsNullOrWhiteSpace(endpoint.BootstrapIp) && !IPAddress.TryParse(endpoint.BootstrapIp, out _))
            throw new ArgumentException("DoH BootstrapIp must be a valid IP literal.", nameof(endpoint));
    }

    public async Task<byte[]> QueryAsync(
        ProxyDefinition proxy,
        ProxyCredentials? credentials,
        DohEndpointDefinition endpoint,
        ReadOnlyMemory<byte> dnsQueryWire,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(proxy);
        ValidateEndpoint(endpoint);
        if (dnsQueryWire.Length is < 12 or > MaxDnsMessageBytes)
            throw new ArgumentException("Invalid DNS query wire length.", nameof(dnsQueryWire));

        var host = endpoint.Host.Trim('[', ']');
        var connectTarget = string.IsNullOrWhiteSpace(endpoint.BootstrapIp)
            ? host
            : endpoint.BootstrapIp!;
        var destination = new DestinationEndpoint(connectTarget, endpoint.Port);
        var proxyConnectIp = IPAddress.Parse(proxy.ConnectAddress ?? proxy.Host.Trim('[', ']'));

        var key = new ClientPoolKey(
            proxy.Id,
            proxy.Protocol,
            proxy.Host,
            proxy.Port,
            proxy.ConnectAddress,
            host,
            endpoint.Port,
            endpoint.BootstrapIp);

        var client = clients.GetOrAdd(key, _ => CreateHttpClient(proxy, credentials, destination, proxyConnectIp, host));

        var authority = IPAddress.TryParse(host, out var parsedHost) && parsedHost.AddressFamily == AddressFamily.InterNetworkV6
            ? $"[{host}]"
            : host;
        var uri = endpoint.Port == 443
            ? new Uri($"https://{authority}{endpoint.Path}", UriKind.Absolute)
            : new Uri($"https://{authority}:{endpoint.Port.ToString(CultureInfo.InvariantCulture)}{endpoint.Path}", UriKind.Absolute);

        using var req = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            Content = new ReadOnlyMemoryContent(dnsQueryWire)
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/dns-message"));
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/dns-message");

        HttpResponseMessage resp;
        try
        {
            resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException ex)
        {
            UnwrapAndThrowKnownExceptions(ex);
            throw new IOException($"DoH HTTP request failed: {ex.Message}", ex);
        }

        using (resp)
        {
            if (resp.StatusCode != HttpStatusCode.OK)
            {
                throw new IOException(
                    $"DoH server returned non-200 status 'HTTP/{resp.Version} {(int)resp.StatusCode} {resp.ReasonPhrase}'.");
            }

            if (resp.Content.Headers.ContentLength is { } contentLen &&
                (contentLen < 12 || contentLen > MaxDnsMessageBytes))
            {
                throw new InvalidDataException($"DoH Content-Length {contentLen} is out of bounds.");
            }

            await using var bodyStream = await resp.Content.ReadAsStreamAsync(ct);
            using var ms = new MemoryStream();
            var buf = new byte[4096];
            while (true)
            {
                var n = await bodyStream.ReadAsync(buf, ct);
                if (n == 0) break;
                if (ms.Length + n > MaxDnsMessageBytes)
                    throw new InvalidDataException("DoH response exceeded size limit.");
                ms.Write(buf, 0, n);
            }

            var body = ms.ToArray();
            if (body.Length < 12)
                throw new InvalidDataException("DoH response is shorter than a DNS header.");
            return body;
        }
    }

    public void Dispose()
    {
        foreach (var kv in clients)
        {
            if (clients.TryRemove(kv.Key, out var client))
            {
                try { client.Dispose(); } catch { }
            }
        }
    }

    private HttpClient CreateHttpClient(
        ProxyDefinition proxy,
        ProxyCredentials? credentials,
        DestinationEndpoint destination,
        IPAddress proxyConnectIp,
        string tlsTargetHost)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            EnableMultipleHttp2Connections = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(45),
            MaxResponseHeadersLength = MaxHeaderBytes / 1024,
            SslOptions = new SslClientAuthenticationOptions
            {
                TargetHost = tlsTargetHost,
                EnabledSslProtocols = SslProtocols.None,
                RemoteCertificateValidationCallback = certCallback
            },
            ConnectCallback = async (_, token) =>
            {
                var session = await proxyConnector.ConnectAsync(
                    proxy,
                    credentials,
                    destination,
                    beforeProxyConnect is null ? null : sock => beforeProxyConnect(sock, proxyConnectIp),
                    token);
                return new ProxySessionStream(session);
            }
        };

        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    private static void UnwrapAndThrowKnownExceptions(Exception ex)
    {
        for (var cur = ex.InnerException; cur is not null; cur = cur.InnerException)
        {
            if (cur is AuthenticationException or ProxyConnectException or SocketException)
                ExceptionDispatchInfo.Capture(cur).Throw();
        }
    }

    /// <summary>
    /// Wraps ProxySession.Stream so disposing the socket stream returned by SocketsHttpHandler.ConnectCallback
    /// cleanly disposes the underlying ProxySession as well.
    /// </summary>
    private sealed class ProxySessionStream(ProxySession session) : Stream
    {
        private readonly Stream inner = session.Stream;

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => inner.Read(buffer);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(buffer, cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override void Write(ReadOnlySpan<byte> buffer) => inner.Write(buffer);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            inner.WriteAsync(buffer, offset, count, cancellationToken);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.WriteAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                session.DisposeAsync().AsTask().GetAwaiter().GetResult();
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await session.DisposeAsync();
            await base.DisposeAsync();
        }
    }
}
