using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace AppRoute.Contracts;

public sealed record RedirectContext(
    ulong Generation,
    ulong ConnectionId,
    uint ProcessId,
    long ProcessCreationTime,
    Guid RuleId,
    Guid ProxyId,
    IPAddress OriginalAddress,
    ushort OriginalPort);

public static class RedirectContextCodec
{
    public const uint Magic = 0x54525041; // "APRT" in little-endian memory order.
    public const ushort Version = 1;
    public const int Size = 96;

    public static bool TryRead(ReadOnlySpan<byte> data, out RedirectContext? context, out string error)
    {
        context = null;
        error = "InvalidSize";
        if (data.Length != Size) return false;
        if (BinaryPrimitives.ReadUInt32LittleEndian(data) != Magic)
        {
            error = "InvalidMagic";
            return false;
        }
        if (BinaryPrimitives.ReadUInt16LittleEndian(data[4..]) != Version ||
            BinaryPrimitives.ReadUInt16LittleEndian(data[6..]) != Size)
        {
            error = "UnsupportedVersion";
            return false;
        }
        var generation = BinaryPrimitives.ReadUInt64LittleEndian(data[8..]);
        var connectionId = BinaryPrimitives.ReadUInt64LittleEndian(data[16..]);
        var pid = BinaryPrimitives.ReadUInt32LittleEndian(data[24..]);
        var family = BinaryPrimitives.ReadUInt16LittleEndian(data[28..]);
        var port = BinaryPrimitives.ReadUInt16BigEndian(data[30..]);
        var creationTime = BinaryPrimitives.ReadInt64LittleEndian(data[32..]);
        var ruleId = new Guid(data.Slice(40, 16));
        var proxyId = new Guid(data.Slice(56, 16));
        var scopeId = BinaryPrimitives.ReadUInt32LittleEndian(data[88..]);
        if (BinaryPrimitives.ReadUInt32LittleEndian(data[92..]) != 0 || generation == 0 ||
            connectionId == 0 || pid == 0 || creationTime <= 0 || port == 0 ||
            ruleId == Guid.Empty || proxyId == Guid.Empty)
        {
            error = "InvalidField";
            return false;
        }

        IPAddress address;
        if (family == (ushort)AddressFamily.InterNetwork)
        {
            if (scopeId != 0 || !data.Slice(76, 12).SequenceEqual(new byte[12]))
            {
                error = "InvalidAddress";
                return false;
            }
            address = new IPAddress(data.Slice(72, 4));
        }
        else if (family == (ushort)AddressFamily.InterNetworkV6)
        {
            address = new IPAddress(data.Slice(72, 16), scopeId);
        }
        else
        {
            error = "UnsupportedFamily";
            return false;
        }
        context = new RedirectContext(generation, connectionId, pid, creationTime,
            ruleId, proxyId, address, port);
        error = string.Empty;
        return true;
    }
}
