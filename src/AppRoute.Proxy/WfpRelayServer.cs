using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using AppRoute.Contracts;
using AppRoute.Core;

namespace AppRoute.Proxy;

public sealed class WfpRelayServer
{
    public const int MaxActiveConnections = 32;
    public const int MaxPendingConnections = 256;

    private sealed record RelayRuntimeState(
        CompiledPolicy Policy,
        IReadOnlyDictionary<Guid, ProxyCredentials> Credentials,
        ulong ActiveGeneration);

    private sealed class ActiveConnectionEntry(
        ulong connectionId,
        uint processId,
        Guid ruleId,
        Guid proxyId,
        string destination,
        ulong generation,
        DateTimeOffset startedUtc,
        CancellationTokenSource cts)
    {
        public ulong ConnectionId { get; } = connectionId;
        public uint ProcessId { get; } = processId;
        public Guid RuleId { get; } = ruleId;
        public Guid ProxyId { get; } = proxyId;
        public string Destination { get; } = destination;
        public ulong Generation { get; } = generation;
        public DateTimeOffset StartedUtc { get; } = startedUtc;
        public CancellationTokenSource Cts { get; } = cts;
        public long BytesSent;
        public long BytesReceived;

        public ActiveConnectionDto ToDto() => new(
            ConnectionId,
            ProcessId,
            RuleId,
            ProxyId,
            Destination,
            Generation,
            StartedUtc,
            Interlocked.Read(ref BytesSent),
            Interlocked.Read(ref BytesReceived));
    }

    private readonly ProxyConnector connector = new();
    private readonly Action<string>? report;
    private readonly Func<ulong>? activeGeneration;
    private readonly ConcurrentDictionary<ulong, ActiveConnectionEntry> activeConnections = new();
    private RelayRuntimeState runtimeState;

    public WfpRelayServer(CompiledPolicy policy,
        IReadOnlyDictionary<Guid, ProxyCredentials> credentials,
        ushort port = 25080, Action<string>? report = null,
        Func<ulong>? activeGeneration = null)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(credentials);
        if (port == 0) throw new ArgumentOutOfRangeException(nameof(port));
        Port = port;
        this.report = report;
        this.activeGeneration = activeGeneration;
        runtimeState = new RelayRuntimeState(policy, credentials, policy.Generation);
    }

    public ushort Port { get; }
    public int ProcessId => Environment.ProcessId;
    public int ActiveConnectionCount => activeConnections.Count;

    public void UpdatePolicy(
        CompiledPolicy policy,
        IReadOnlyDictionary<Guid, ProxyCredentials> credentials,
        ulong? generationOverride = null)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(credentials);
        Volatile.Write(ref runtimeState,
            new RelayRuntimeState(policy, credentials, generationOverride ?? policy.Generation));
    }

    public ActiveConnectionDto[] GetActiveConnections() =>
        activeConnections.Values
            .Select(static entry => entry.ToDto())
            .OrderBy(static dto => dto.StartedUtc)
            .ToArray();

    public bool TryDisconnect(ulong connectionId)
    {
        if (!activeConnections.TryGetValue(connectionId, out var entry)) return false;
        try
        {
            entry.Cts.Cancel();
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    public int DisconnectStaleConnections(Func<ActiveConnectionDto, bool> shouldDisconnect)
    {
        ArgumentNullException.ThrowIfNull(shouldDisconnect);
        var count = 0;
        foreach (var entry in activeConnections.Values)
        {
            if (!shouldDisconnect(entry.ToDto())) continue;
            try
            {
                entry.Cts.Cancel();
                count++;
            }
            catch (ObjectDisposedException) { }
        }
        return count;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var v4 = CreateListener(IPAddress.Loopback, Port);
        using var v6 = CreateListener(IPAddress.IPv6Loopback, Port);
        var channel = Channel.CreateBounded<Socket>(new BoundedChannelOptions(MaxPendingConnections)
        {
            SingleReader = false,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });
        var workers = Enumerable.Range(0, MaxActiveConnections)
            .Select(_ => WorkerAsync(channel.Reader, cancellationToken)).ToArray();
        try
        {
            await Task.WhenAll(AcceptAsync(v4, channel.Writer, cancellationToken),
                AcceptAsync(v6, channel.Writer, cancellationToken));
        }
        finally
        {
            channel.Writer.TryComplete();
            await Task.WhenAll(workers);
        }
    }

    private static Socket CreateListener(IPAddress address, ushort port)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        if (address.AddressFamily == AddressFamily.InterNetworkV6) socket.DualMode = false;
        try
        {
            socket.Bind(new IPEndPoint(address, port));
            socket.Listen(MaxPendingConnections);
            return socket;
        }
        catch { socket.Dispose(); throw; }
    }

    private static async Task AcceptAsync(Socket listener, ChannelWriter<Socket> writer, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket accepted;
            try { accepted = await listener.AcceptAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            if (!writer.TryWrite(accepted)) accepted.Dispose();
        }
    }

    private async Task WorkerAsync(ChannelReader<Socket> reader, CancellationToken ct)
    {
        await foreach (var socket in reader.ReadAllAsync())
        {
            using (socket)
            {
                if (ct.IsCancellationRequested) continue;
                try { await HandleAsync(socket, ct); }
                catch (RedirectReadException) { report?.Invoke("InvalidRedirect"); }
                catch (ProxyConnectException ex) { report?.Invoke(ex.Reason.ToString()); }
                catch (OperationCanceledException) { }
                catch (IOException) { report?.Invoke("RelayIoError"); }
                catch (SocketException) { report?.Invoke("RelaySocketError"); }
            }
        }
    }

    private async Task HandleAsync(Socket client, CancellationToken ct)
    {
        var metadata = WfpRedirectReader.Read(client);
        var context = metadata.Context;
        var state = Volatile.Read(ref runtimeState);
        var maxGeneration = activeGeneration?.Invoke() ?? state.ActiveGeneration;
        if (context.Generation < state.ActiveGeneration ||
            context.Generation > maxGeneration ||
            !state.Policy.ContainsProxyRule(context.RuleId, context.ProxyId) ||
            !state.Policy.Proxies.TryGetValue(context.ProxyId, out var proxy))
        {
            report?.Invoke("StaleOrUnknownPolicy");
            return;
        }
        state.Credentials.TryGetValue(proxy.Id, out var secret);
        if (proxy.HasCredentials != (secret is not null))
        {
            report?.Invoke("MissingCredentials");
            return;
        }

        var destination = new DestinationEndpoint(context.OriginalAddress.ToString(), context.OriginalPort);
        using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var entry = new ActiveConnectionEntry(
            context.ConnectionId,
            context.ProcessId,
            context.RuleId,
            context.ProxyId,
            $"{destination.Host}:{destination.Port}",
            context.Generation,
            DateTimeOffset.UtcNow,
            connCts);

        activeConnections[context.ConnectionId] = entry;
        try
        {
            await using var upstream = await connector.ConnectAsync(proxy, secret, destination,
                socket => WfpRedirectReader.ApplyRecords(socket, metadata.Records), connCts.Token);
            await RelayPump.RunAsync(
                client,
                upstream,
                connCts.Token,
                sent => Interlocked.Add(ref entry.BytesSent, sent),
                received => Interlocked.Add(ref entry.BytesReceived, received));
        }
        finally
        {
            activeConnections.TryRemove(context.ConnectionId, out _);
        }
    }
}
