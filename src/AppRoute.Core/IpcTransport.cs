using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AppRoute.Contracts;

namespace AppRoute.Core;

public static class IpcTransport
{
    public const string PipeName = "AppRouteControl";
    public const int ProtocolVersion = 1;
    public const int MaxFrameBytes = 1024 * 1024;
    public static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    public static async Task WriteFrameAsync<T>(Stream stream, T value, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var payload = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
        if (payload.Length is <= 0 or > MaxFrameBytes)
            throw new InvalidDataException($"IPC frame size {payload.Length} exceeds {MaxFrameBytes} bytes.");

        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await stream.WriteAsync(header, ct);
        await stream.WriteAsync(payload, ct);
        await stream.FlushAsync(ct);
    }

    public static async Task<T?> ReadFrameAsync<T>(Stream stream, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var header = new byte[4];
        var totalRead = 0;
        while (totalRead < 4)
        {
            var n = await stream.ReadAsync(header.AsMemory(totalRead, 4 - totalRead), ct);
            if (n == 0)
            {
                if (totalRead == 0) return default;
                throw new EndOfStreamException("Truncated IPC frame header.");
            }
            totalRead += n;
        }

        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > MaxFrameBytes)
            throw new InvalidDataException($"Invalid IPC frame length {length}.");

        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, ct);
        var result = JsonSerializer.Deserialize<T>(payload, JsonOptions);
        return result ?? throw new InvalidDataException("Empty IPC JSON payload.");
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }
}

public static class IpcClient
{
    public static async Task<IpcResponse> SendAsync(
        IpcRequest request,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();

        var effectiveTimeout = timeout ?? TimeSpan.FromSeconds(10);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(effectiveTimeout);

        await using var pipe = new NamedPipeClientStream(
            ".",
            IpcTransport.PipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification);
        await pipe.ConnectAsync(cts.Token);
        await IpcTransport.WriteFrameAsync(pipe, request, cts.Token);
        var response = await IpcTransport.ReadFrameAsync<IpcResponse>(pipe, cts.Token);
        return response ?? throw new EndOfStreamException("IPC server closed connection without a response.");
    }
}
