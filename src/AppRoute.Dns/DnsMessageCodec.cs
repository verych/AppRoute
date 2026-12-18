using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace AppRoute.Dns;

public readonly record struct DnsQueryInfo(
    ushort TransactionId,
    string QName,
    ushort QType,
    ushort QClass,
    ushort ClientUdpPayloadSize,
    int QuestionEndOffset);

public static class DnsMessageCodec
{
    public const ushort TypeA = 1;
    public const ushort TypeCname = 5;
    public const ushort TypeTxt = 16;
    public const ushort TypeAaaa = 28;
    public const ushort TypeOpt = 41;
    public const ushort ClassIn = 1;
    public const byte RcodeNoError = 0;
    public const byte RcodeFormErr = 1;
    public const byte RcodeServFail = 2;
    public const byte RcodeNxDomain = 3;
    public const ushort DefaultUdpPayloadSize = 512;
    public const ushort MaxUdpPayloadSize = 1232;

    public static bool TryParseQuery(ReadOnlySpan<byte> wire, out DnsQueryInfo query)
    {
        query = default;
        if (wire.Length < 12) return false;

        var txId = BinaryPrimitives.ReadUInt16BigEndian(wire[..2]);
        var flags = BinaryPrimitives.ReadUInt16BigEndian(wire[2..4]);
        if ((flags & 0x8000) != 0) return false; // Must be a query (QR == 0).

        var qdCount = BinaryPrimitives.ReadUInt16BigEndian(wire[4..6]);
        var anCount = BinaryPrimitives.ReadUInt16BigEndian(wire[6..8]);
        var nsCount = BinaryPrimitives.ReadUInt16BigEndian(wire[8..10]);
        var arCount = BinaryPrimitives.ReadUInt16BigEndian(wire[10..12]);
        if (qdCount != 1) return false;

        if (!TryReadName(wire, 12, out var qname, out var offset)) return false;
        if (offset + 4 > wire.Length) return false;

        var qtype = BinaryPrimitives.ReadUInt16BigEndian(wire.Slice(offset, 2));
        var qclass = BinaryPrimitives.ReadUInt16BigEndian(wire.Slice(offset + 2, 2));
        var questionEnd = offset + 4;
        offset = questionEnd;

        var udpSize = DefaultUdpPayloadSize;
        if (!TrySkipResourceRecords(wire, ref offset, anCount + nsCount)) return false;
        for (var i = 0; i < arCount; i++)
        {
            if (!TryReadName(wire, offset, out _, out offset)) return false;
            if (offset + 10 > wire.Length) return false;
            var rrType = BinaryPrimitives.ReadUInt16BigEndian(wire.Slice(offset, 2));
            var rrClass = BinaryPrimitives.ReadUInt16BigEndian(wire.Slice(offset + 2, 2));
            var rdLen = BinaryPrimitives.ReadUInt16BigEndian(wire.Slice(offset + 8, 2));
            offset += 10;
            if (offset + rdLen > wire.Length) return false;
            if (rrType == TypeOpt && rrClass > DefaultUdpPayloadSize)
                udpSize = Math.Min(rrClass, MaxUdpPayloadSize);
            offset += rdLen;
        }

        query = new DnsQueryInfo(txId, qname, qtype, qclass, udpSize, questionEnd);
        return true;
    }

    public static int ExtractMinTtlSeconds(ReadOnlySpan<byte> wire)
    {
        if (wire.Length < 12) return 30;
        var qdCount = BinaryPrimitives.ReadUInt16BigEndian(wire[4..6]);
        var anCount = BinaryPrimitives.ReadUInt16BigEndian(wire[6..8]);
        var nsCount = BinaryPrimitives.ReadUInt16BigEndian(wire[8..10]);
        var offset = 12;

        for (var i = 0; i < qdCount; i++)
        {
            if (!TryReadName(wire, offset, out _, out offset)) return 30;
            if (offset + 4 > wire.Length) return 30;
            offset += 4;
        }

        uint? minTtl = null;
        var total = anCount + nsCount;
        for (var i = 0; i < total; i++)
        {
            if (!TryReadName(wire, offset, out _, out offset)) break;
            if (offset + 10 > wire.Length) break;
            var rrType = BinaryPrimitives.ReadUInt16BigEndian(wire.Slice(offset, 2));
            var ttl = BinaryPrimitives.ReadUInt32BigEndian(wire.Slice(offset + 4, 4));
            var rdLen = BinaryPrimitives.ReadUInt16BigEndian(wire.Slice(offset + 8, 2));
            offset += 10;
            if (offset + rdLen > wire.Length) break;
            if (rrType != TypeOpt)
                minTtl = minTtl.HasValue ? Math.Min(minTtl.Value, ttl) : ttl;
            offset += rdLen;
        }

        if (!minTtl.HasValue) return 30;
        return (int)Math.Clamp(minTtl.Value, 1u, 3600u);
    }

    public static byte[] RewriteTransactionId(ReadOnlySpan<byte> wire, ushort txId)
    {
        var copy = wire.ToArray();
        if (copy.Length >= 2)
            BinaryPrimitives.WriteUInt16BigEndian(copy, txId);
        return copy;
    }

    public static byte[] BuildErrorResponse(ReadOnlySpan<byte> queryWire, byte rcode)
    {
        if (queryWire.Length < 12)
        {
            var minimal = new byte[12];
            if (queryWire.Length >= 2)
            {
                minimal[0] = queryWire[0];
                minimal[1] = queryWire[1];
            }
            BinaryPrimitives.WriteUInt16BigEndian(minimal.AsSpan(2), (ushort)(0x8080 | (rcode & 0x0F)));
            return minimal;
        }

        var hasQuestion = TryParseQuery(queryWire, out var info);
        var len = hasQuestion ? info.QuestionEndOffset : 12;
        var reply = new byte[len];
        queryWire[..len].CopyTo(reply);
        var reqFlags = BinaryPrimitives.ReadUInt16BigEndian(queryWire[2..4]);
        var respFlags = (ushort)(0x8080 | (reqFlags & 0x0100) | (rcode & 0x0F));
        BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(2), respFlags);
        BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(4), (ushort)(hasQuestion ? 1 : 0));
        BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(6), 0);
        BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(8), 0);
        BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(10), 0);
        return reply;
    }

    public static byte[] BuildTruncatedResponse(ReadOnlySpan<byte> queryWire, ReadOnlySpan<byte> fullResponse)
    {
        var rcode = fullResponse.Length >= 4 ? (byte)(fullResponse[3] & 0x0F) : RcodeNoError;
        var reply = BuildErrorResponse(queryWire, rcode);
        if (reply.Length >= 4)
        {
            var flags = BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(2));
            BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(2), (ushort)(flags | 0x0200)); // TC = 1.
        }
        return reply;
    }

    public static byte[] BuildQuery(ushort txId, string qname, ushort qtype, ushort? ednsUdpSize = null)
    {
        using var ms = new MemoryStream();
        Span<byte> header = stackalloc byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(header[..2], txId);
        BinaryPrimitives.WriteUInt16BigEndian(header[2..4], 0x0100); // RD = 1
        BinaryPrimitives.WriteUInt16BigEndian(header[4..6], 1);
        BinaryPrimitives.WriteUInt16BigEndian(header[10..12], (ushort)(ednsUdpSize.HasValue ? 1 : 0));
        ms.Write(header);

        WriteName(ms, qname);
        Span<byte> tail = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(tail[..2], qtype);
        BinaryPrimitives.WriteUInt16BigEndian(tail[2..4], ClassIn);
        ms.Write(tail);

        if (ednsUdpSize.HasValue)
        {
            Span<byte> opt = stackalloc byte[11];
            opt[0] = 0; // Root
            BinaryPrimitives.WriteUInt16BigEndian(opt[1..3], TypeOpt);
            BinaryPrimitives.WriteUInt16BigEndian(opt[3..5], ednsUdpSize.Value);
            ms.Write(opt);
        }

        return ms.ToArray();
    }

    public static byte[] BuildSimpleResponse(ReadOnlySpan<byte> queryWire, ushort qtype, byte[] rdata, uint ttl = 60)
    {
        if (!TryParseQuery(queryWire, out var info))
            return BuildErrorResponse(queryWire, RcodeFormErr);

        using var ms = new MemoryStream();
        ms.Write(queryWire[..info.QuestionEndOffset]);
        Span<byte> rr = stackalloc byte[12];
        // Compression pointer to QNAME at offset 12 (0xC00C).
        BinaryPrimitives.WriteUInt16BigEndian(rr[..2], 0xC00C);
        BinaryPrimitives.WriteUInt16BigEndian(rr[2..4], qtype);
        BinaryPrimitives.WriteUInt16BigEndian(rr[4..6], ClassIn);
        BinaryPrimitives.WriteUInt32BigEndian(rr[6..10], ttl);
        BinaryPrimitives.WriteUInt16BigEndian(rr[10..12], checked((ushort)rdata.Length));
        ms.Write(rr);
        ms.Write(rdata);

        var bytes = ms.ToArray();
        var reqFlags = BinaryPrimitives.ReadUInt16BigEndian(queryWire[2..4]);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(2), (ushort)(0x8080 | (reqFlags & 0x0100)));
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(6), 1);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(8), 0);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(10), 0);
        return bytes;
    }

    public static byte[] BuildTxtRdata(string text)
    {
        var utf8 = Encoding.UTF8.GetBytes(text);
        using var ms = new MemoryStream();
        var offset = 0;
        if (utf8.Length == 0)
        {
            ms.WriteByte(0);
            return ms.ToArray();
        }
        while (offset < utf8.Length)
        {
            var chunk = Math.Min(255, utf8.Length - offset);
            ms.WriteByte((byte)chunk);
            ms.Write(utf8, offset, chunk);
            offset += chunk;
        }
        return ms.ToArray();
    }

    public static bool TryFormatAnswerSummary(
        ReadOnlySpan<byte> wire,
        out byte rcode,
        out bool truncated,
        out string summary)
    {
        rcode = 0;
        truncated = false;
        summary = string.Empty;
        if (wire.Length < 12) return false;

        var flags = BinaryPrimitives.ReadUInt16BigEndian(wire[2..4]);
        rcode = (byte)(flags & 0x0F);
        truncated = (flags & 0x0200) != 0;
        var qdCount = BinaryPrimitives.ReadUInt16BigEndian(wire[4..6]);
        var anCount = BinaryPrimitives.ReadUInt16BigEndian(wire[6..8]);
        var offset = 12;

        for (var i = 0; i < qdCount; i++)
        {
            if (!TryReadName(wire, offset, out _, out offset)) return false;
            if (offset + 4 > wire.Length) return false;
            offset += 4;
        }

        var parts = new List<string>();
        for (var i = 0; i < anCount; i++)
        {
            if (!TryReadName(wire, offset, out _, out offset)) return false;
            if (offset + 10 > wire.Length) return false;
            var rrType = BinaryPrimitives.ReadUInt16BigEndian(wire.Slice(offset, 2));
            var rdLen = BinaryPrimitives.ReadUInt16BigEndian(wire.Slice(offset + 8, 2));
            offset += 10;
            if (offset + rdLen > wire.Length) return false;
            var rdata = wire.Slice(offset, rdLen);
            if (rrType == TypeA && rdLen == 4)
                parts.Add(new IPAddress(rdata).ToString());
            else if (rrType == TypeAaaa && rdLen == 16)
                parts.Add(new IPAddress(rdata).ToString());
            else if (rrType == TypeTxt)
                parts.Add(DecodeTxt(rdata));
            offset += rdLen;
        }
        summary = string.Join(",", parts);
        return true;
    }

    private static string DecodeTxt(ReadOnlySpan<byte> rdata)
    {
        var sb = new StringBuilder();
        var i = 0;
        while (i < rdata.Length)
        {
            var len = rdata[i++];
            if (i + len > rdata.Length) break;
            sb.Append(Encoding.UTF8.GetString(rdata.Slice(i, len)));
            i += len;
        }
        return sb.ToString();
    }

    private static bool TrySkipResourceRecords(ReadOnlySpan<byte> wire, ref int offset, int count)
    {
        for (var i = 0; i < count; i++)
        {
            if (!TryReadName(wire, offset, out _, out offset)) return false;
            if (offset + 10 > wire.Length) return false;
            var rdLen = BinaryPrimitives.ReadUInt16BigEndian(wire.Slice(offset + 8, 2));
            offset += 10;
            if (offset + rdLen > wire.Length) return false;
            offset += rdLen;
        }
        return true;
    }

    private static void WriteName(Stream stream, string qname)
    {
        var trimmed = qname.Trim().TrimEnd('.');
        if (trimmed.Length == 0)
        {
            stream.WriteByte(0);
            return;
        }
        foreach (var label in trimmed.Split('.'))
        {
            var bytes = Encoding.ASCII.GetBytes(label);
            if (bytes.Length is 0 or > 63)
                throw new ArgumentException($"Invalid DNS label in '{qname}'.", nameof(qname));
            stream.WriteByte((byte)bytes.Length);
            stream.Write(bytes);
        }
        stream.WriteByte(0);
    }

    private static bool TryReadName(ReadOnlySpan<byte> wire, int startOffset, out string name, out int endOffset)
    {
        name = string.Empty;
        endOffset = startOffset;
        if (startOffset < 0 || startOffset >= wire.Length) return false;

        var sb = new StringBuilder();
        var pos = startOffset;
        var jumped = false;
        var jumps = 0;
        var totalChars = 0;

        while (true)
        {
            if (pos >= wire.Length) return false;
            var len = wire[pos];
            if (len == 0)
            {
                if (!jumped) endOffset = pos + 1;
                break;
            }
            if ((len & 0xC0) == 0xC0)
            {
                if (pos + 1 >= wire.Length) return false;
                if (++jumps > 16) return false;
                var target = ((len & 0x3F) << 8) | wire[pos + 1];
                if (target >= wire.Length) return false;
                if (!jumped)
                {
                    endOffset = pos + 2;
                    jumped = true;
                }
                pos = target;
                continue;
            }
            if ((len & 0xC0) != 0 || len > 63) return false;
            pos++;
            if (pos + len > wire.Length) return false;
            totalChars += len + 1;
            if (totalChars > 255) return false;
            if (sb.Length > 0) sb.Append('.');
            sb.Append(Encoding.ASCII.GetString(wire.Slice(pos, len)).ToLowerInvariant());
            pos += len;
        }

        name = sb.ToString();
        return true;
    }
}
