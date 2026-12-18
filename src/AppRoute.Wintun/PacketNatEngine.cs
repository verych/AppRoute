using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using AppRoute.Contracts;

namespace AppRoute.Wintun;

public sealed record TcpNatFlow(
    ulong FlowId,
    bool IsIpv6,
    ushort ClientPort,
    IPAddress OriginalDestination,
    ushort OriginalDestinationPort,
    uint ProcessId,
    long ProcessCreationTime,
    PolicyDecision Decision,
    long CreatedTicks)
{
    public long LastActivityTicks = CreatedTicks;
    public volatile bool Closed;
    public volatile bool Revoked;

    // Direct flows hold the app's SYN until the upstream socket has connected, so the app sees a real
    // connect result (and can fall back to another address) instead of a local handshake that later breaks.
    public const int ConnectNotHeld = 0;
    public const int ConnectPending = 1;
    public const int ConnectReady = 2;
    public volatile int ConnectState;
    public Socket? PreconnectedSocket;

    public Socket? TakePreconnectedSocket() => Interlocked.Exchange(ref PreconnectedSocket, null);
}

public enum PacketAction
{
    Drop = 0,
    InjectRewritten = 1,
    InjectRst = 2,
    ForwardUdp = 3,
    // Rewritten SYN of a new direct flow: inject it only after the upstream connect succeeds.
    HoldSyn = 4,
    ForwardIcmp = 5
}

public readonly struct IcmpForwardPacket(
    bool isIpv6,
    IPAddress destinationAddress,
    byte ttl,
    bool dontFragment,
    int icmpOffset,
    int icmpLength)
{
    public bool IsIpv6 { get; } = isIpv6;
    public IPAddress DestinationAddress { get; } = destinationAddress;
    public byte Ttl { get; } = ttl;
    public bool DontFragment { get; } = dontFragment;
    public int IcmpOffset { get; } = icmpOffset;
    public int IcmpLength { get; } = icmpLength;
}

public readonly struct UdpForwardPacket(
    bool isIpv6,
    IPAddress sourceAddress,
    ushort sourcePort,
    IPAddress destinationAddress,
    ushort destinationPort,
    int payloadOffset,
    int payloadLength,
    uint processId,
    PolicyDecision decision)
{
    public bool IsIpv6 { get; } = isIpv6;
    public IPAddress SourceAddress { get; } = sourceAddress;
    public ushort SourcePort { get; } = sourcePort;
    public IPAddress DestinationAddress { get; } = destinationAddress;
    public ushort DestinationPort { get; } = destinationPort;
    public int PayloadOffset { get; } = payloadOffset;
    public int PayloadLength { get; } = payloadLength;
    public uint ProcessId { get; } = processId;
    public PolicyDecision Decision { get; } = decision;
}

public delegate (uint ProcessId, long CreationTime, PolicyDecision Decision) PacketPolicyEvaluator(
    bool isIpv6,
    ReadOnlySpan<byte> localAddr,
    ushort localPort,
    ReadOnlySpan<byte> remoteAddr,
    ushort remotePort,
    TransportProtocol protocol);

public sealed class PacketNatEngine
{
    private const byte ProtoIcmp = 1;
    private const byte ProtoTcp = 6;
    private const byte ProtoUdp = 17;
    private const byte ProtoIcmpV6 = 58;
    private const byte IcmpV4EchoRequest = 8;
    private const byte IcmpV6EchoRequest = 128;
    private const byte TcpFin = 0x01;
    private const byte TcpSyn = 0x02;
    private const byte TcpRst = 0x04;
    private const byte TcpAck = 0x10;

    private readonly byte[] tunV4Bytes;
    private readonly byte[] peerV4Bytes;
    private readonly byte[] tunV6Bytes;
    private readonly byte[] peerV6Bytes;
    private readonly ushort relayPortV4;
    private readonly ushort relayPortV6;
    private readonly ConcurrentDictionary<ushort, TcpNatFlow> tcpV4Flows = new();
    private readonly ConcurrentDictionary<ushort, TcpNatFlow> tcpV6Flows = new();
    private long nextFlowId;
    private long trackedFlows;
    private long abortedFlows;
    private long matchedRuleFlows;
    private ushort ipv4IdCounter;

    public PacketNatEngine(
        IPAddress tunV4,
        IPAddress peerV4,
        IPAddress tunV6,
        IPAddress peerV6,
        ushort relayPortV4,
        ushort relayPortV6)
    {
        if (tunV4.AddressFamily != AddressFamily.InterNetwork || peerV4.AddressFamily != AddressFamily.InterNetwork)
            throw new ArgumentException("IPv4 tunnel/peer addresses must be IPv4.");
        if (tunV6.AddressFamily != AddressFamily.InterNetworkV6 || peerV6.AddressFamily != AddressFamily.InterNetworkV6)
            throw new ArgumentException("IPv6 tunnel/peer addresses must be IPv6.");

        tunV4Bytes = tunV4.GetAddressBytes();
        peerV4Bytes = peerV4.GetAddressBytes();
        tunV6Bytes = tunV6.GetAddressBytes();
        peerV6Bytes = peerV6.GetAddressBytes();
        this.relayPortV4 = relayPortV4;
        this.relayPortV6 = relayPortV6;
    }

    public long TrackedFlows => Interlocked.Read(ref trackedFlows);
    public long AbortedFlows => Interlocked.Read(ref abortedFlows);
    public long MatchedRuleFlows => Interlocked.Read(ref matchedRuleFlows);
    public int ActiveFlowCount => tcpV4Flows.Count + tcpV6Flows.Count;

    public bool TryGetTcpFlow(bool isIpv6, ushort clientPort, out TcpNatFlow flow)
    {
        var table = isIpv6 ? tcpV6Flows : tcpV4Flows;
        return table.TryGetValue(clientPort, out flow!);
    }

    public void MarkFlowClosed(bool isIpv6, ushort clientPort)
    {
        var table = isIpv6 ? tcpV6Flows : tcpV4Flows;
        if (table.TryGetValue(clientPort, out var flow))
            flow.Closed = true;
    }

    public int InvalidateFlows(Func<TcpNatFlow, bool> shouldAbort)
    {
        var count = 0;
        count += RevokeTable(tcpV4Flows, shouldAbort);
        count += RevokeTable(tcpV6Flows, shouldAbort);
        if (count > 0)
            Interlocked.Add(ref abortedFlows, count);
        return count;
    }

    private static int RevokeTable(ConcurrentDictionary<ushort, TcpNatFlow> table, Func<TcpNatFlow, bool> shouldAbort)
    {
        var now = DateTime.UtcNow.Ticks;
        var count = 0;
        foreach (var kv in table)
        {
            var flow = kv.Value;
            if (!flow.Revoked && shouldAbort(flow))
            {
                flow.Revoked = true;
                flow.Closed = true;
                Volatile.Write(ref flow.LastActivityTicks, now);
                count++;
            }
        }
        return count;
    }

    public void CleanupExpiredFlows(TimeSpan closedGrace, TimeSpan idleTimeout)
    {
        var now = DateTime.UtcNow.Ticks;
        CleanupTable(tcpV4Flows, now, closedGrace.Ticks, idleTimeout.Ticks);
        CleanupTable(tcpV6Flows, now, closedGrace.Ticks, idleTimeout.Ticks);
    }

    private static void CleanupTable(ConcurrentDictionary<ushort, TcpNatFlow> table, long now, long closedTicks, long idleTicks)
    {
        foreach (var kv in table)
        {
            var flow = kv.Value;
            var age = now - Volatile.Read(ref flow.LastActivityTicks);
            if ((flow.Closed && age >= closedTicks) || age >= idleTicks)
            {
                if (table.TryRemove(kv.Key, out var removed))
                    removed.TakePreconnectedSocket()?.Dispose();
            }
        }
    }

    public PacketAction ProcessPacket(
        Span<byte> packet,
        PacketPolicyEvaluator evaluatePolicy,
        Span<byte> rstBuffer,
        out int rstLength,
        out UdpForwardPacket udpPacket) =>
        ProcessPacket(packet, evaluatePolicy, rstBuffer, out rstLength, out udpPacket, out _);

    public PacketAction ProcessPacket(
        Span<byte> packet,
        PacketPolicyEvaluator evaluatePolicy,
        Span<byte> rstBuffer,
        out int rstLength,
        out UdpForwardPacket udpPacket,
        out IcmpForwardPacket icmpPacket)
    {
        rstLength = 0;
        udpPacket = default;
        icmpPacket = default;
        if (packet.Length < 20) return PacketAction.Drop;

        var version = packet[0] >> 4;
        if (version == 4)
            return ProcessIpv4(packet, evaluatePolicy, rstBuffer, out rstLength, out udpPacket, out icmpPacket);
        if (version == 6)
            return ProcessIpv6(packet, evaluatePolicy, rstBuffer, out rstLength, out udpPacket, out icmpPacket);
        return PacketAction.Drop;
    }

    private PacketAction ProcessIpv4(
        Span<byte> packet,
        PacketPolicyEvaluator evaluatePolicy,
        Span<byte> rstBuffer,
        out int rstLength,
        out UdpForwardPacket udpPacket,
        out IcmpForwardPacket icmpPacket)
    {
        rstLength = 0;
        udpPacket = default;
        icmpPacket = default;

        var ihl = (packet[0] & 0x0F) * 4;
        if (ihl < 20 || ihl > packet.Length) return PacketAction.Drop;
        var totalLen = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(2, 2));
        if (totalLen < ihl || totalLen > packet.Length) return PacketAction.Drop;

        // Drop fragmented packets we cannot safely NAT on L4 headers.
        var fragField = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(6, 2));
        if ((fragField & 0x3FFF) != 0) return PacketAction.Drop;

        var proto = packet[9];
        var srcSpan = packet.Slice(12, 4);
        var dstSpan = packet.Slice(16, 4);
        var l4 = packet.Slice(ihl, totalLen - ihl);

        if (proto == ProtoTcp)
        {
            if (l4.Length < 20) return PacketAction.Drop;
            var srcPort = BinaryPrimitives.ReadUInt16BigEndian(l4.Slice(0, 2));
            var dstPort = BinaryPrimitives.ReadUInt16BigEndian(l4.Slice(2, 2));
            var flags = l4[13];

            // Case 1: Return packet from local relay (172.19.0.1:relayPort -> 172.19.0.2:clientPort)
            if (srcPort == relayPortV4 && srcSpan.SequenceEqual(tunV4Bytes) && dstSpan.SequenceEqual(peerV4Bytes))
            {
                if (!tcpV4Flows.TryGetValue(dstPort, out var flow))
                    return PacketAction.Drop;
                if (flow.Revoked && (flags & (TcpFin | TcpRst)) == 0)
                    return PacketAction.Drop;

                Volatile.Write(ref flow.LastActivityTicks, DateTime.UtcNow.Ticks);
                if ((flags & TcpRst) != 0) flow.Closed = true;

                flow.OriginalDestination.GetAddressBytes().CopyTo(srcSpan);
                tunV4Bytes.CopyTo(dstSpan);
                BinaryPrimitives.WriteUInt16BigEndian(l4.Slice(0, 2), flow.OriginalDestinationPort);
                RecalculateIpv4AndTcpChecksums(packet.Slice(0, totalLen), ihl);
                return PacketAction.InjectRewritten;
            }

            // Case 2: Outbound packet from local app (172.19.0.1:clientPort -> externalDst:dstPort)
            if (!srcSpan.SequenceEqual(tunV4Bytes) || dstSpan.SequenceEqual(tunV4Bytes) || dstSpan.SequenceEqual(peerV4Bytes))
                return PacketAction.Drop;

            var isSynOnly = (flags & (TcpSyn | TcpAck)) == TcpSyn;
            var holdSyn = false;
            if (isSynOnly && IsSynRetransmit(tcpV4Flows, srcPort, dstSpan, dstPort, out var retransmitted))
            {
                // Retransmitted SYN of a flow already admitted: reuse its decision instead of re-resolving the owner.
                Volatile.Write(ref retransmitted.LastActivityTicks, DateTime.UtcNow.Ticks);
                if (retransmitted.ConnectState == TcpNatFlow.ConnectPending)
                    return PacketAction.Drop; // the held SYN is injected once upstream connects
            }
            else if (isSynOnly)
            {
                var (pid, creationTime, decision) = evaluatePolicy(
                    false, srcSpan, srcPort, dstSpan, dstPort, TransportProtocol.Tcp);
                if (decision.Action == RouteAction.Block)
                {
                    Interlocked.Increment(ref abortedFlows);
                    if (decision.RuleId is not null)
                        Interlocked.Increment(ref matchedRuleFlows);
                    rstLength = BuildIpv4TcpRst(packet.Slice(0, totalLen), ihl, rstBuffer);
                    return rstLength > 0 ? PacketAction.InjectRst : PacketAction.Drop;
                }

                var now = DateTime.UtcNow.Ticks;
                var flowId = unchecked((ulong)Interlocked.Increment(ref nextFlowId));
                var newFlow = new TcpNatFlow(
                    flowId,
                    IsIpv6: false,
                    ClientPort: srcPort,
                    OriginalDestination: new IPAddress(dstSpan),
                    OriginalDestinationPort: dstPort,
                    ProcessId: pid,
                    ProcessCreationTime: creationTime,
                    Decision: decision,
                    CreatedTicks: now);
                holdSyn = ShouldHoldSyn(decision);
                if (holdSyn) newFlow.ConnectState = TcpNatFlow.ConnectPending;
                tcpV4Flows[srcPort] = newFlow;
                Interlocked.Increment(ref trackedFlows);
                if (decision.Action == RouteAction.Proxy)
                    Interlocked.Increment(ref matchedRuleFlows);
            }
            else
            {
                if (!tcpV4Flows.TryGetValue(srcPort, out var existing) ||
                    existing.OriginalDestinationPort != dstPort ||
                    existing.Revoked)
                {
                    if ((flags & TcpRst) != 0) return PacketAction.Drop;
                    rstLength = BuildIpv4TcpRst(packet.Slice(0, totalLen), ihl, rstBuffer);
                    return rstLength > 0 ? PacketAction.InjectRst : PacketAction.Drop;
                }
                Volatile.Write(ref existing.LastActivityTicks, DateTime.UtcNow.Ticks);
                if ((flags & TcpRst) != 0) existing.Closed = true;
            }

            peerV4Bytes.CopyTo(srcSpan);
            tunV4Bytes.CopyTo(dstSpan);
            BinaryPrimitives.WriteUInt16BigEndian(l4.Slice(2, 2), relayPortV4);
            RecalculateIpv4AndTcpChecksums(packet.Slice(0, totalLen), ihl);
            return holdSyn ? PacketAction.HoldSyn : PacketAction.InjectRewritten;
        }

        if (proto == ProtoUdp)
        {
            if (l4.Length < 8) return PacketAction.Drop;
            if (!srcSpan.SequenceEqual(tunV4Bytes) || dstSpan.SequenceEqual(tunV4Bytes) || dstSpan.SequenceEqual(peerV4Bytes))
                return PacketAction.Drop;
            // Multicast/broadcast (mDNS, SSDP, LLMNR, NetBIOS) cannot be relayed as unicast: IP_UNICAST_IF does not
            // apply to them, so a relayed copy re-enters the tunnel and loops. They have no meaning on this tunnel.
            if (dstSpan[0] >= 224 || (dstSpan[0] == tunV4Bytes[0] && dstSpan[1] == tunV4Bytes[1] &&
                                      dstSpan[2] == tunV4Bytes[2] && (dstSpan[3] & 0xFC) == (tunV4Bytes[3] & 0xFC)))
                return PacketAction.Drop;

            var srcPort = BinaryPrimitives.ReadUInt16BigEndian(l4.Slice(0, 2));
            var dstPort = BinaryPrimitives.ReadUInt16BigEndian(l4.Slice(2, 2));
            var udpLen = BinaryPrimitives.ReadUInt16BigEndian(l4.Slice(4, 2));
            if (udpLen < 8 || udpLen > l4.Length) return PacketAction.Drop;

            var (pid, _, decision) = evaluatePolicy(
                false, srcSpan, srcPort, dstSpan, dstPort, TransportProtocol.Udp);
            if (decision.Action == RouteAction.Block)
            {
                Interlocked.Increment(ref abortedFlows);
                if (decision.RuleId is not null)
                    Interlocked.Increment(ref matchedRuleFlows);
                return PacketAction.Drop;
            }

            udpPacket = new UdpForwardPacket(
                isIpv6: false,
                new IPAddress(srcSpan),
                srcPort,
                new IPAddress(dstSpan),
                dstPort,
                payloadOffset: ihl + 8,
                payloadLength: udpLen - 8,
                processId: pid,
                decision: decision);
            return PacketAction.ForwardUdp;
        }

        if (proto == ProtoIcmp)
        {
            if (l4.Length < 8) return PacketAction.Drop;
            if (!srcSpan.SequenceEqual(tunV4Bytes) || dstSpan.SequenceEqual(tunV4Bytes) || dstSpan.SequenceEqual(peerV4Bytes))
                return PacketAction.Drop;
            if (dstSpan[0] == 0 || dstSpan[0] == 127 || dstSpan[0] >= 224 ||
                (dstSpan[0] == tunV4Bytes[0] && dstSpan[1] == tunV4Bytes[1] &&
                 dstSpan[2] == tunV4Bytes[2] && (dstSpan[3] & 0xFC) == (tunV4Bytes[3] & 0xFC)))
                return PacketAction.Drop;
            if (l4[0] != IcmpV4EchoRequest || l4[1] != 0)
                return PacketAction.Drop;

            icmpPacket = new IcmpForwardPacket(
                isIpv6: false,
                destinationAddress: new IPAddress(dstSpan),
                ttl: packet[8],
                dontFragment: (fragField & 0x4000) != 0,
                icmpOffset: ihl,
                icmpLength: totalLen - ihl);
            return PacketAction.ForwardIcmp;
        }

        return PacketAction.Drop;
    }

    private PacketAction ProcessIpv6(
        Span<byte> packet,
        PacketPolicyEvaluator evaluatePolicy,
        Span<byte> rstBuffer,
        out int rstLength,
        out UdpForwardPacket udpPacket,
        out IcmpForwardPacket icmpPacket)
    {
        rstLength = 0;
        udpPacket = default;
        icmpPacket = default;

        if (packet.Length < 40) return PacketAction.Drop;
        var payloadLen = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(4, 2));
        var totalLen = 40 + payloadLen;
        if (totalLen > packet.Length) return PacketAction.Drop;

        var nextHeader = packet[6];
        var srcSpan = packet.Slice(8, 16);
        var dstSpan = packet.Slice(24, 16);
        var l4 = packet.Slice(40, payloadLen);

        if (nextHeader == ProtoTcp)
        {
            if (l4.Length < 20) return PacketAction.Drop;
            var srcPort = BinaryPrimitives.ReadUInt16BigEndian(l4.Slice(0, 2));
            var dstPort = BinaryPrimitives.ReadUInt16BigEndian(l4.Slice(2, 2));
            var flags = l4[13];

            if (srcPort == relayPortV6 && srcSpan.SequenceEqual(tunV6Bytes) && dstSpan.SequenceEqual(peerV6Bytes))
            {
                if (!tcpV6Flows.TryGetValue(dstPort, out var flow))
                    return PacketAction.Drop;
                if (flow.Revoked && (flags & (TcpFin | TcpRst)) == 0)
                    return PacketAction.Drop;

                Volatile.Write(ref flow.LastActivityTicks, DateTime.UtcNow.Ticks);
                if ((flags & TcpRst) != 0) flow.Closed = true;

                flow.OriginalDestination.GetAddressBytes().CopyTo(srcSpan);
                tunV6Bytes.CopyTo(dstSpan);
                BinaryPrimitives.WriteUInt16BigEndian(l4.Slice(0, 2), flow.OriginalDestinationPort);
                RecalculateIpv6L4Checksum(packet.Slice(0, totalLen), ProtoTcp);
                return PacketAction.InjectRewritten;
            }

            if (!srcSpan.SequenceEqual(tunV6Bytes) || dstSpan.SequenceEqual(tunV6Bytes) || dstSpan.SequenceEqual(peerV6Bytes))
                return PacketAction.Drop;

            var isSynOnly = (flags & (TcpSyn | TcpAck)) == TcpSyn;
            var holdSyn = false;
            if (isSynOnly && IsSynRetransmit(tcpV6Flows, srcPort, dstSpan, dstPort, out var retransmitted))
            {
                Volatile.Write(ref retransmitted.LastActivityTicks, DateTime.UtcNow.Ticks);
                if (retransmitted.ConnectState == TcpNatFlow.ConnectPending)
                    return PacketAction.Drop;
            }
            else if (isSynOnly)
            {
                var (pid, creationTime, decision) = evaluatePolicy(
                    true, srcSpan, srcPort, dstSpan, dstPort, TransportProtocol.Tcp);
                if (decision.Action == RouteAction.Block)
                {
                    Interlocked.Increment(ref abortedFlows);
                    if (decision.RuleId is not null)
                        Interlocked.Increment(ref matchedRuleFlows);
                    rstLength = BuildIpv6TcpRst(packet.Slice(0, totalLen), rstBuffer);
                    return rstLength > 0 ? PacketAction.InjectRst : PacketAction.Drop;
                }

                var now = DateTime.UtcNow.Ticks;
                var flowId = unchecked((ulong)Interlocked.Increment(ref nextFlowId));
                var newFlow = new TcpNatFlow(
                    flowId,
                    IsIpv6: true,
                    ClientPort: srcPort,
                    OriginalDestination: new IPAddress(dstSpan),
                    OriginalDestinationPort: dstPort,
                    ProcessId: pid,
                    ProcessCreationTime: creationTime,
                    Decision: decision,
                    CreatedTicks: now);
                holdSyn = ShouldHoldSyn(decision);
                if (holdSyn) newFlow.ConnectState = TcpNatFlow.ConnectPending;
                tcpV6Flows[srcPort] = newFlow;
                Interlocked.Increment(ref trackedFlows);
                if (decision.Action == RouteAction.Proxy)
                    Interlocked.Increment(ref matchedRuleFlows);
            }
            else
            {
                if (!tcpV6Flows.TryGetValue(srcPort, out var existing) ||
                    existing.OriginalDestinationPort != dstPort ||
                    existing.Revoked)
                {
                    if ((flags & TcpRst) != 0) return PacketAction.Drop;
                    rstLength = BuildIpv6TcpRst(packet.Slice(0, totalLen), rstBuffer);
                    return rstLength > 0 ? PacketAction.InjectRst : PacketAction.Drop;
                }
                Volatile.Write(ref existing.LastActivityTicks, DateTime.UtcNow.Ticks);
                if ((flags & TcpRst) != 0) existing.Closed = true;
            }

            peerV6Bytes.CopyTo(srcSpan);
            tunV6Bytes.CopyTo(dstSpan);
            BinaryPrimitives.WriteUInt16BigEndian(l4.Slice(2, 2), relayPortV6);
            RecalculateIpv6L4Checksum(packet.Slice(0, totalLen), ProtoTcp);
            return holdSyn ? PacketAction.HoldSyn : PacketAction.InjectRewritten;
        }

        if (nextHeader == ProtoUdp)
        {
            if (l4.Length < 8) return PacketAction.Drop;
            if (!srcSpan.SequenceEqual(tunV6Bytes) || dstSpan.SequenceEqual(tunV6Bytes) || dstSpan.SequenceEqual(peerV6Bytes))
                return PacketAction.Drop;
            if (dstSpan[0] == 0xFF) // IPv6 multicast, see the IPv4 note.
                return PacketAction.Drop;

            var srcPort = BinaryPrimitives.ReadUInt16BigEndian(l4.Slice(0, 2));
            var dstPort = BinaryPrimitives.ReadUInt16BigEndian(l4.Slice(2, 2));
            var udpLen = BinaryPrimitives.ReadUInt16BigEndian(l4.Slice(4, 2));
            if (udpLen < 8 || udpLen > l4.Length) return PacketAction.Drop;

            var (pid, _, decision) = evaluatePolicy(
                true, srcSpan, srcPort, dstSpan, dstPort, TransportProtocol.Udp);
            if (decision.Action == RouteAction.Block)
            {
                Interlocked.Increment(ref abortedFlows);
                if (decision.RuleId is not null)
                    Interlocked.Increment(ref matchedRuleFlows);
                return PacketAction.Drop;
            }

            udpPacket = new UdpForwardPacket(
                isIpv6: true,
                new IPAddress(srcSpan),
                srcPort,
                new IPAddress(dstSpan),
                dstPort,
                payloadOffset: 40 + 8,
                payloadLength: udpLen - 8,
                processId: pid,
                decision: decision);
            return PacketAction.ForwardUdp;
        }

        if (nextHeader == ProtoIcmpV6)
        {
            if (l4.Length < 8) return PacketAction.Drop;
            if (!srcSpan.SequenceEqual(tunV6Bytes) || dstSpan.SequenceEqual(tunV6Bytes) || dstSpan.SequenceEqual(peerV6Bytes))
                return PacketAction.Drop;
            if (dstSpan[0] == 0xFF || (dstSpan[0] == 0xFE && (dstSpan[1] & 0xC0) == 0x80))
                return PacketAction.Drop;
            if (l4[0] != IcmpV6EchoRequest || l4[1] != 0)
                return PacketAction.Drop;

            icmpPacket = new IcmpForwardPacket(
                isIpv6: true,
                destinationAddress: new IPAddress(dstSpan),
                ttl: packet[7],
                dontFragment: false,
                icmpOffset: 40,
                icmpLength: payloadLen);
            return PacketAction.ForwardIcmp;
        }

        return PacketAction.Drop;
    }

    public int BuildUdpReplyPacket(
        bool isIpv6,
        IPAddress remoteSource,
        ushort remoteSourcePort,
        ushort clientDestinationPort,
        ReadOnlySpan<byte> payload,
        Span<byte> output)
    {
        if (!isIpv6)
        {
            var totalLen = 20 + 8 + payload.Length;
            if (totalLen > output.Length || totalLen > 65535) return 0;

            output.Slice(0, 28).Clear();
            output[0] = 0x45;
            BinaryPrimitives.WriteUInt16BigEndian(output.Slice(2, 2), (ushort)totalLen);
            BinaryPrimitives.WriteUInt16BigEndian(output.Slice(4, 2), unchecked(++ipv4IdCounter));
            output[6] = 0x40; // Don't Fragment
            output[8] = 64;   // TTL
            output[9] = ProtoUdp;
            remoteSource.GetAddressBytes().CopyTo(output.Slice(12, 4));
            tunV4Bytes.CopyTo(output.Slice(16, 4));

            var udpLen = (ushort)(8 + payload.Length);
            BinaryPrimitives.WriteUInt16BigEndian(output.Slice(20, 2), remoteSourcePort);
            BinaryPrimitives.WriteUInt16BigEndian(output.Slice(22, 2), clientDestinationPort);
            BinaryPrimitives.WriteUInt16BigEndian(output.Slice(24, 2), udpLen);
            payload.CopyTo(output.Slice(28, payload.Length));

            var ipCsum = ComputeChecksum(output.Slice(0, 20));
            BinaryPrimitives.WriteUInt16BigEndian(output.Slice(10, 2), ipCsum);
            var udpCsum = ComputeIpv4L4Checksum(output.Slice(12, 4), output.Slice(16, 4), ProtoUdp, output.Slice(20, udpLen));
            BinaryPrimitives.WriteUInt16BigEndian(output.Slice(26, 2), udpCsum == 0 ? (ushort)0xFFFF : udpCsum);
            return totalLen;
        }
        else
        {
            var udpLen = 8 + payload.Length;
            var totalLen = 40 + udpLen;
            if (totalLen > output.Length || udpLen > 65535) return 0;

            output.Slice(0, 48).Clear();
            output[0] = 0x60;
            BinaryPrimitives.WriteUInt16BigEndian(output.Slice(4, 2), (ushort)udpLen);
            output[6] = ProtoUdp;
            output[7] = 64; // Hop limit
            remoteSource.GetAddressBytes().CopyTo(output.Slice(8, 16));
            tunV6Bytes.CopyTo(output.Slice(24, 16));

            BinaryPrimitives.WriteUInt16BigEndian(output.Slice(40, 2), remoteSourcePort);
            BinaryPrimitives.WriteUInt16BigEndian(output.Slice(42, 2), clientDestinationPort);
            BinaryPrimitives.WriteUInt16BigEndian(output.Slice(44, 2), (ushort)udpLen);
            payload.CopyTo(output.Slice(48, payload.Length));

            var udpCsum = ComputeIpv6L4Checksum(output.Slice(8, 16), output.Slice(24, 16), ProtoUdp, output.Slice(40, udpLen));
            BinaryPrimitives.WriteUInt16BigEndian(output.Slice(46, 2), udpCsum == 0 ? (ushort)0xFFFF : udpCsum);
            return totalLen;
        }
    }

    public int BuildIcmpReplyPacket(
        bool isIpv6,
        IPAddress remoteSource,
        byte ttl,
        ReadOnlySpan<byte> icmpPayload,
        Span<byte> output)
    {
        if (icmpPayload.Length < 8) return 0;

        if (!isIpv6)
        {
            var totalLen = 20 + icmpPayload.Length;
            if (totalLen > output.Length || totalLen > 65535) return 0;

            output.Slice(0, 20).Clear();
            output[0] = 0x45;
            BinaryPrimitives.WriteUInt16BigEndian(output.Slice(2, 2), (ushort)totalLen);
            BinaryPrimitives.WriteUInt16BigEndian(output.Slice(4, 2), unchecked(++ipv4IdCounter));
            output[6] = 0x40; // Don't Fragment
            output[8] = ttl > 0 ? ttl : (byte)64;
            output[9] = ProtoIcmp;
            remoteSource.GetAddressBytes().CopyTo(output.Slice(12, 4));
            tunV4Bytes.CopyTo(output.Slice(16, 4));

            var icmpOut = output.Slice(20, icmpPayload.Length);
            icmpPayload.CopyTo(icmpOut);

            // For ICMP error replies (Destination Unreachable / Time Exceeded), rewrite the quoted
            // original IPv4 source address back to the tunnel IP so Windows tracert/ping correlates it.
            if (icmpOut[0] is 3 or 11 && icmpOut.Length >= 28 && (icmpOut[8] >> 4) == 4)
            {
                var embIhl = (icmpOut[8] & 0x0F) * 4;
                if (embIhl >= 20 && icmpOut.Length >= 8 + embIhl)
                {
                    var embIp = icmpOut.Slice(8, embIhl);
                    tunV4Bytes.CopyTo(embIp.Slice(12, 4));
                    embIp[10] = 0;
                    embIp[11] = 0;
                    var embCsum = ComputeChecksum(embIp);
                    BinaryPrimitives.WriteUInt16BigEndian(embIp.Slice(10, 2), embCsum);
                }
            }

            icmpOut[2] = 0;
            icmpOut[3] = 0;
            var icmpCsum = ComputeChecksum(icmpOut);
            BinaryPrimitives.WriteUInt16BigEndian(icmpOut.Slice(2, 2), icmpCsum);

            var ipCsum = ComputeChecksum(output.Slice(0, 20));
            BinaryPrimitives.WriteUInt16BigEndian(output.Slice(10, 2), ipCsum);
            return totalLen;
        }
        else
        {
            var totalLen = 40 + icmpPayload.Length;
            if (totalLen > output.Length || icmpPayload.Length > 65535) return 0;

            output.Slice(0, 40).Clear();
            output[0] = 0x60;
            BinaryPrimitives.WriteUInt16BigEndian(output.Slice(4, 2), (ushort)icmpPayload.Length);
            output[6] = ProtoIcmpV6;
            output[7] = ttl > 0 ? ttl : (byte)64;
            remoteSource.GetAddressBytes().CopyTo(output.Slice(8, 16));
            tunV6Bytes.CopyTo(output.Slice(24, 16));

            var icmpOut = output.Slice(40, icmpPayload.Length);
            icmpPayload.CopyTo(icmpOut);

            if (icmpOut[0] is 1 or 3 && icmpOut.Length >= 48 && (icmpOut[8] >> 4) == 6)
            {
                tunV6Bytes.CopyTo(icmpOut.Slice(16, 16));
            }

            icmpOut[2] = 0;
            icmpOut[3] = 0;
            var icmpCsum = ComputeIpv6L4Checksum(output.Slice(8, 16), output.Slice(24, 16), ProtoIcmpV6, icmpOut);
            BinaryPrimitives.WriteUInt16BigEndian(icmpOut.Slice(2, 2), icmpCsum);
            return totalLen;
        }
    }

    private int BuildIpv4TcpRst(ReadOnlySpan<byte> incoming, int ihl, Span<byte> output)
    {
        if (output.Length < 40 || incoming.Length < ihl + 20) return 0;
        var inTcp = incoming.Slice(ihl);
        var inFlags = inTcp[13];
        var inSeq = BinaryPrimitives.ReadUInt32BigEndian(inTcp.Slice(4, 4));
        var inAck = BinaryPrimitives.ReadUInt32BigEndian(inTcp.Slice(8, 4));
        var inTcpHdrLen = (inTcp[12] >> 4) * 4;
        var payloadLen = Math.Max(0, incoming.Length - ihl - inTcpHdrLen);

        output.Slice(0, 40).Clear();
        output[0] = 0x45;
        BinaryPrimitives.WriteUInt16BigEndian(output.Slice(2, 2), 40);
        BinaryPrimitives.WriteUInt16BigEndian(output.Slice(4, 2), unchecked(++ipv4IdCounter));
        output[6] = 0x40;
        output[8] = 64;
        output[9] = ProtoTcp;
        incoming.Slice(16, 4).CopyTo(output.Slice(12, 4)); // src = incoming dst
        incoming.Slice(12, 4).CopyTo(output.Slice(16, 4)); // dst = incoming src

        var outTcp = output.Slice(20, 20);
        inTcp.Slice(2, 2).CopyTo(outTcp.Slice(0, 2)); // srcPort = incoming dstPort
        inTcp.Slice(0, 2).CopyTo(outTcp.Slice(2, 2)); // dstPort = incoming srcPort
        if ((inFlags & TcpAck) != 0)
        {
            BinaryPrimitives.WriteUInt32BigEndian(outTcp.Slice(4, 4), inAck);
            outTcp[13] = TcpRst;
        }
        else
        {
            var ackDelta = (uint)payloadLen + ((inFlags & TcpSyn) != 0 ? 1u : 0u) + ((inFlags & TcpFin) != 0 ? 1u : 0u);
            BinaryPrimitives.WriteUInt32BigEndian(outTcp.Slice(8, 4), unchecked(inSeq + Math.Max(1u, ackDelta)));
            outTcp[13] = TcpRst | TcpAck;
        }
        outTcp[12] = 0x50; // 20-byte TCP header
        RecalculateIpv4AndTcpChecksums(output.Slice(0, 40), 20);
        return 40;
    }

    private static int BuildIpv6TcpRst(ReadOnlySpan<byte> incoming, Span<byte> output)
    {
        if (output.Length < 60 || incoming.Length < 60) return 0;
        var inTcp = incoming.Slice(40);
        var inFlags = inTcp[13];
        var inSeq = BinaryPrimitives.ReadUInt32BigEndian(inTcp.Slice(4, 4));
        var inAck = BinaryPrimitives.ReadUInt32BigEndian(inTcp.Slice(8, 4));
        var inTcpHdrLen = (inTcp[12] >> 4) * 4;
        var payloadLen = Math.Max(0, incoming.Length - 40 - inTcpHdrLen);

        output.Slice(0, 60).Clear();
        output[0] = 0x60;
        BinaryPrimitives.WriteUInt16BigEndian(output.Slice(4, 2), 20);
        output[6] = ProtoTcp;
        output[7] = 64;
        incoming.Slice(24, 16).CopyTo(output.Slice(8, 16));
        incoming.Slice(8, 16).CopyTo(output.Slice(24, 16));

        var outTcp = output.Slice(40, 20);
        inTcp.Slice(2, 2).CopyTo(outTcp.Slice(0, 2));
        inTcp.Slice(0, 2).CopyTo(outTcp.Slice(2, 2));
        if ((inFlags & TcpAck) != 0)
        {
            BinaryPrimitives.WriteUInt32BigEndian(outTcp.Slice(4, 4), inAck);
            outTcp[13] = TcpRst;
        }
        else
        {
            var ackDelta = (uint)payloadLen + ((inFlags & TcpSyn) != 0 ? 1u : 0u) + ((inFlags & TcpFin) != 0 ? 1u : 0u);
            BinaryPrimitives.WriteUInt32BigEndian(outTcp.Slice(8, 4), unchecked(inSeq + Math.Max(1u, ackDelta)));
            outTcp[13] = TcpRst | TcpAck;
        }
        outTcp[12] = 0x50;
        RecalculateIpv6L4Checksum(output.Slice(0, 60), ProtoTcp);
        return 60;
    }

    // Only plain direct traffic is pre-connected. Flows deferred for SNI/Host inspection may still turn into
    // proxy flows, and a direct connect for them would reveal the destination outside the proxy.
    private static bool ShouldHoldSyn(PolicyDecision decision) =>
        decision.Action is RouteAction.Direct or RouteAction.SystemDefault &&
        decision.Reason != "DeferredForDomainInspection";

    /// <summary>
    /// Builds the RST the app should see when the upstream connect of a held SYN fails. <paramref name="heldSyn"/>
    /// is a copy of the rewritten SYN; it is restored to the app's original addressing first.
    /// </summary>
    public int BuildRstForHeldSyn(TcpNatFlow flow, Span<byte> heldSyn, Span<byte> output)
    {
        Span<byte> dst = stackalloc byte[16];
        if (!flow.OriginalDestination.TryWriteBytes(dst, out var dstLen)) return 0;

        if (!flow.IsIpv6)
        {
            if (heldSyn.Length < 40 || dstLen != 4) return 0;
            var ihl = (heldSyn[0] & 0x0F) * 4;
            if (heldSyn.Length < ihl + 20) return 0;
            tunV4Bytes.CopyTo(heldSyn.Slice(12, 4));
            dst.Slice(0, 4).CopyTo(heldSyn.Slice(16, 4));
            BinaryPrimitives.WriteUInt16BigEndian(heldSyn.Slice(ihl, 2), flow.ClientPort);
            BinaryPrimitives.WriteUInt16BigEndian(heldSyn.Slice(ihl + 2, 2), flow.OriginalDestinationPort);
            var totalLen = Math.Min(heldSyn.Length, BinaryPrimitives.ReadUInt16BigEndian(heldSyn.Slice(2, 2)));
            return BuildIpv4TcpRst(heldSyn.Slice(0, totalLen), ihl, output);
        }

        if (heldSyn.Length < 60 || dstLen != 16) return 0;
        tunV6Bytes.CopyTo(heldSyn.Slice(8, 16));
        dst.Slice(0, 16).CopyTo(heldSyn.Slice(24, 16));
        BinaryPrimitives.WriteUInt16BigEndian(heldSyn.Slice(40, 2), flow.ClientPort);
        BinaryPrimitives.WriteUInt16BigEndian(heldSyn.Slice(42, 2), flow.OriginalDestinationPort);
        return BuildIpv6TcpRst(heldSyn, output);
    }

    private static readonly long SynRetransmitWindowTicks = TimeSpan.FromSeconds(30).Ticks;

    private static bool IsSynRetransmit(
        ConcurrentDictionary<ushort, TcpNatFlow> table,
        ushort clientPort,
        ReadOnlySpan<byte> destination,
        ushort destinationPort,
        out TcpNatFlow flow)
    {
        if (table.TryGetValue(clientPort, out flow!) &&
            !flow.Closed &&
            !flow.Revoked &&
            flow.OriginalDestinationPort == destinationPort &&
            DateTime.UtcNow.Ticks - flow.CreatedTicks < SynRetransmitWindowTicks)
        {
            Span<byte> known = stackalloc byte[16];
            if (flow.OriginalDestination.TryWriteBytes(known, out var written) &&
                known.Slice(0, written).SequenceEqual(destination))
                return true;
        }
        flow = null!;
        return false;
    }

    public static void RecalculateIpv4AndTcpChecksums(Span<byte> packet, int ihl)
    {
        packet[10] = 0;
        packet[11] = 0;
        var ipCsum = ComputeChecksum(packet.Slice(0, ihl));
        BinaryPrimitives.WriteUInt16BigEndian(packet.Slice(10, 2), ipCsum);

        var tcp = packet.Slice(ihl);
        tcp[16] = 0;
        tcp[17] = 0;
        var tcpCsum = ComputeIpv4L4Checksum(packet.Slice(12, 4), packet.Slice(16, 4), ProtoTcp, tcp);
        BinaryPrimitives.WriteUInt16BigEndian(tcp.Slice(16, 2), tcpCsum);
    }

    public static void RecalculateIpv6L4Checksum(Span<byte> packet, byte proto)
    {
        var l4 = packet.Slice(40);
        var csumOffset = proto == ProtoTcp ? 16 : 6;
        l4[csumOffset] = 0;
        l4[csumOffset + 1] = 0;
        var csum = ComputeIpv6L4Checksum(packet.Slice(8, 16), packet.Slice(24, 16), proto, l4);
        if (proto == ProtoUdp && csum == 0) csum = 0xFFFF;
        BinaryPrimitives.WriteUInt16BigEndian(l4.Slice(csumOffset, 2), csum);
    }

    public static ushort ComputeChecksum(ReadOnlySpan<byte> data)
    {
        uint sum = 0;
        sum = AddChecksumWords(sum, data);
        return FoldChecksum(sum);
    }

    public static ushort ComputeIpv4L4Checksum(
        ReadOnlySpan<byte> srcAddr,
        ReadOnlySpan<byte> dstAddr,
        byte protocol,
        ReadOnlySpan<byte> segment)
    {
        uint sum = 0;
        sum = AddChecksumWords(sum, srcAddr);
        sum = AddChecksumWords(sum, dstAddr);
        sum += protocol;
        sum += (uint)segment.Length;
        sum = AddChecksumWords(sum, segment);
        return FoldChecksum(sum);
    }

    public static ushort ComputeIpv6L4Checksum(
        ReadOnlySpan<byte> srcAddr,
        ReadOnlySpan<byte> dstAddr,
        byte protocol,
        ReadOnlySpan<byte> segment)
    {
        uint sum = 0;
        sum = AddChecksumWords(sum, srcAddr);
        sum = AddChecksumWords(sum, dstAddr);
        sum += (uint)(segment.Length >> 16);
        sum += (uint)(segment.Length & 0xFFFF);
        sum += protocol;
        sum = AddChecksumWords(sum, segment);
        return FoldChecksum(sum);
    }

    private static uint AddChecksumWords(uint sum, ReadOnlySpan<byte> data)
    {
        var i = 0;
        while (i + 1 < data.Length)
        {
            sum += (uint)((data[i] << 8) | data[i + 1]);
            i += 2;
        }
        if (i < data.Length)
            sum += (uint)(data[i] << 8);
        return sum;
    }

    private static ushort FoldChecksum(uint sum)
    {
        while ((sum >> 16) != 0)
            sum = (sum & 0xFFFF) + (sum >> 16);
        return (ushort)~sum;
    }
}
