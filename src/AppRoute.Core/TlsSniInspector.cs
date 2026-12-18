using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace AppRoute.Core;

// Extracts credible destination domain directly from the live connection payload
// (TLS ClientHello SNI per RFC 6066 or HTTP/1.x Host header) without trusting a global IP->domain cache.
public static class TlsSniInspector
{
    public static bool TryExtractDomain(ReadOnlySpan<byte> initialBytes, out string? domain)
    {
        domain = null;
        if (initialBytes.Length < 5) return false;

        if (TryExtractTlsSni(initialBytes, out domain))
            return true;
        if (TryExtractHttpHost(initialBytes, out domain))
            return true;
        return false;
    }

    public static bool TryExtractTlsSni(ReadOnlySpan<byte> data, out string? serverName)
    {
        serverName = null;
        // TLS Record Header: ContentType=0x16 (Handshake), Version=0x03 0x00..0x04, Length (2 bytes).
        if (data.Length < 43 || data[0] != 0x16 || data[1] != 0x03)
            return false;

        var recordLen = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(3, 2));
        var limit = Math.Min(data.Length, 5 + recordLen);
        var pos = 5;

        // Handshake Header: MsgType=0x01 (ClientHello), Length (3 bytes).
        if (pos + 4 > limit || data[pos] != 0x01)
            return false;
        var hsLen = (data[pos + 1] << 16) | (data[pos + 2] << 8) | data[pos + 3];
        pos += 4;
        var hsEnd = Math.Min(limit, pos + hsLen);

        // ClientVersion (2) + Random (32)
        if (pos + 34 > hsEnd) return false;
        pos += 34;

        // SessionID
        if (pos + 1 > hsEnd) return false;
        var sidLen = data[pos++];
        if (pos + sidLen > hsEnd) return false;
        pos += sidLen;

        // CipherSuites
        if (pos + 2 > hsEnd) return false;
        var csLen = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
        pos += 2;
        if (pos + csLen > hsEnd) return false;
        pos += csLen;

        // CompressionMethods
        if (pos + 1 > hsEnd) return false;
        var compLen = data[pos++];
        if (pos + compLen > hsEnd) return false;
        pos += compLen;

        // Extensions length
        if (pos + 2 > hsEnd) return false;
        var extTotalLen = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
        pos += 2;
        var extEnd = Math.Min(hsEnd, pos + extTotalLen);

        while (pos + 4 <= extEnd)
        {
            var extType = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
            var extLen = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos + 2, 2));
            pos += 4;
            if (pos + extLen > extEnd) break;

            if (extType == 0x0000 && extLen >= 5) // server_name
            {
                var listLen = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
                var sPos = pos + 2;
                var sEnd = Math.Min(pos + extLen, sPos + listLen);
                while (sPos + 3 <= sEnd)
                {
                    var nameType = data[sPos];
                    var nameLen = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(sPos + 1, 2));
                    sPos += 3;
                    if (sPos + nameLen > sEnd) break;
                    if (nameType == 0x00 && nameLen is >= 1 and <= 253)
                    {
                        var candidate = Encoding.ASCII.GetString(data.Slice(sPos, nameLen)).Trim().TrimEnd('.').ToLowerInvariant();
                        if (IsValidDomainName(candidate))
                        {
                            serverName = candidate;
                            return true;
                        }
                    }
                    sPos += nameLen;
                }
            }

            pos += extLen;
        }
        return false;
    }

    public static bool TryExtractHttpHost(ReadOnlySpan<byte> data, out string? host)
    {
        host = null;
        if (data.Length < 16) return false;
        // Quick check for common HTTP/1.x verbs.
        if (!(data.StartsWith("GET "u8) || data.StartsWith("POST "u8) ||
              data.StartsWith("HEAD "u8) || data.StartsWith("PUT "u8) ||
              data.StartsWith("DELETE "u8) || data.StartsWith("PATCH "u8) ||
              data.StartsWith("OPTIONS "u8) || data.StartsWith("CONNECT "u8)))
        {
            return false;
        }

        var text = Encoding.ASCII.GetString(data.Slice(0, Math.Min(data.Length, 4096)));
        var lines = text.Split("\r\n");
        for (var i = 1; i < lines.Length; i++)
        {
            if (lines[i].Length == 0) break;
            if (!lines[i].StartsWith("Host:", StringComparison.OrdinalIgnoreCase)) continue;
            var raw = lines[i][5..].Trim();
            if (raw.StartsWith('[')) return false; // IPv6 literal, not domain
            var colon = raw.IndexOf(':');
            if (colon >= 0) raw = raw[..colon];
            var candidate = raw.Trim().TrimEnd('.').ToLowerInvariant();
            if (IsValidDomainName(candidate))
            {
                host = candidate;
                return true;
            }
            return false;
        }
        return false;
    }

    private static bool IsValidDomainName(string value) =>
        value.Length is >= 1 and <= 253 &&
        !IPAddress.TryParse(value, out _) &&
        !value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '/' or '\\' or '@' or ':');
}
