using System.Buffers;
using System.Net.Sockets;

namespace AppRoute.Proxy;

public static class RelayPump
{
    public const int BufferSize = 16 * 1024;

    public static async Task RunAsync(
        Socket client,
        ProxySession upstream,
        CancellationToken cancellationToken,
        Action<long>? onClientToUpstream = null,
        Action<long>? onUpstreamToClient = null,
        ReadOnlyMemory<byte> initialClientBytes = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(upstream);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await using var clientStream = new NetworkStream(client, ownsSocket: false);

        if (!initialClientBytes.IsEmpty)
        {
            await upstream.Stream.WriteAsync(initialClientBytes, linked.Token);
            onClientToUpstream?.Invoke(initialClientBytes.Length);
        }

        var clientToProxy = CopyAsync(clientStream, upstream.Stream,
            () => { if (upstream.Stream is NetworkStream) TryShutdown(upstream.Socket); },
            onClientToUpstream, linked.Token);
        var proxyToClient = CopyAsync(upstream.Stream, clientStream,
            () => TryShutdown(client),
            onUpstreamToClient, linked.Token);

        var first = await Task.WhenAny(clientToProxy, proxyToClient);
        if (first.IsFaulted || first.IsCanceled) linked.Cancel();
        try { await Task.WhenAll(clientToProxy, proxyToClient); }
        finally { linked.Cancel(); }
    }

    private static async Task CopyAsync(
        Stream source,
        Stream destination,
        Action onEof,
        Action<long>? onBytes,
        CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            while (true)
            {
                var count = await source.ReadAsync(buffer.AsMemory(0, BufferSize), ct);
                if (count == 0) break;
                await destination.WriteAsync(buffer.AsMemory(0, count), ct);
                onBytes?.Invoke(count);
            }
            onEof();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static void TryShutdown(Socket socket)
    {
        try { socket.Shutdown(SocketShutdown.Send); }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
    }
}
