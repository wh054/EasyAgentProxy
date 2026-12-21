using System.Net;
using System.Net.Sockets;

namespace AppProxyHelper;

internal enum PacketRewriteKind
{
    None,
    Modified,
    Drop
}

internal sealed class WinDivertPacketRewriter
{
    private readonly TransparentConnectionTable _connections;
    private readonly TransparentUdpProxyServer? _udpProxy;
    private readonly AppLogger _logger;
    private readonly bool _blockQuicUdp443;
    private readonly IPAddress _redirectAddress;
    private readonly ushort _redirectPort;
    private readonly IPAddress? _proxyBypassAddress;
    private int _blockedUdp443Count;
    private int _droppedIPv6Count;
    private int _tcpTraceLogCount;
    private int _tcpFallbackConnectionMatchCount;

    public WinDivertPacketRewriter(
        TransparentConnectionTable connections,
        IPAddress redirectAddress,
        int redirectPort,
        TransparentUdpProxyServer? udpProxy,
        bool blockQuicUdp443,
        AppLogger logger,
        IPAddress? proxyBypassAddress = null)
    {
        if (redirectPort is < 1 or > 65535)
        {
            throw new InvalidOperationException("transparent.redirectListenPort 必须在 1-65535 范围内。");
        }

        _connections = connections;
        _udpProxy = udpProxy;
        _blockQuicUdp443 = blockQuicUdp443;
        _logger = logger;
        _redirectAddress = redirectAddress;
        _redirectPort = (ushort)redirectPort;
        _proxyBypassAddress = proxyBypassAddress;
    }

    public PacketRewriteKind Rewrite(byte[] buffer, int length, ref WinDivertAddress address)
    {
        if (IPv4TcpPacket.TryParse(buffer, length, out var tcpPacket))
        {
            if (tcpPacket.SourcePort == _redirectPort)
            {
                return RestoreTcpProxyResponse(tcpPacket, ref address);
            }

            return address.Outbound
                ? RedirectTcpTargetRequest(tcpPacket, ref address)
                : PacketRewriteKind.None;
        }

        if (IPv4UdpPacket.TryParse(buffer, length, out var udpPacket))
        {
            return address.Outbound
                ? RedirectUdpTargetRequest(udpPacket, ref address)
                : PacketRewriteKind.None;
        }

        return PacketRewriteKind.None;
    }

    public bool ShouldDropTrackedIPv6(byte[] buffer, int length, in WinDivertAddress address)
    {
        if (!address.Outbound || !address.IPv6)
        {
            return false;
        }

        if (!IPv6TransportHeader.TryParse(buffer, length, out var header)
            || header.IsLoopbackOrUnspecifiedDestination)
        {
            return false;
        }

        if (!_connections.IsTrackedIPv6(header.Protocol, header.SourcePort))
        {
            return false;
        }

        var count = Interlocked.Increment(ref _droppedIPv6Count);
        if (count <= 10 || count % 100 == 0)
        {
            var proto = header.Protocol == IpProtocols.Tcp ? "TCP" : "UDP";
            _logger.Info(
                $"已阻断目标进程 IPv6 {proto} 出站以回落 IPv4 代理: " +
                $"localPort={header.SourcePort}, remotePort={header.DestinationPort}, count={count}");
        }

        return true;
    }

    private PacketRewriteKind RedirectTcpTargetRequest(IPv4TcpPacket packet, ref WinDivertAddress address)
    {
        if (ShouldBypassDestination(packet.DestinationAddress, packet.DestinationPort, _proxyBypassAddress))
        {
            return PacketRewriteKind.None;
        }

        if (packet.DestinationPort == _redirectPort && packet.DestinationAddress.Equals(_redirectAddress))
        {
            return PacketRewriteKind.None;
        }

        var isTracked = _connections.IsTracked(
            IpProtocols.Tcp,
            packet.SourcePort,
            packet.DestinationAddress,
            packet.DestinationPort);
        if (!isTracked)
        {
            if (_connections.TryGetConnection(IpProtocols.Tcp, packet.SourcePort, out var existing)
                && existing.RemoteAddress.Equals(packet.DestinationAddress)
                && existing.RemotePort == packet.DestinationPort)
            {
                if (Interlocked.Increment(ref _tcpFallbackConnectionMatchCount) <= 20)
                {
                    _logger.Debug(
                        $"TCP 出站跟踪键已移除，沿用挥手宽限映射: localPort={packet.SourcePort}, " +
                        $"remote={packet.DestinationAddress}:{packet.DestinationPort}, flags={packet.FormatFlags()}, payload={packet.PayloadLength}");
                }
            }
            else
            {
                return PacketRewriteKind.None;
            }
        }

        var originalLocalAddress = packet.SourceAddress;
        var originalLocalPort = packet.SourcePort;
        var originalRemoteAddress = packet.DestinationAddress;
        var originalRemotePort = packet.DestinationPort;

        if (isTracked)
        {
            var connection = new OriginalConnection(
                IpProtocols.Tcp,
                originalLocalAddress,
                originalLocalPort,
                originalRemoteAddress,
                originalRemotePort,
                address.Data.Network.IfIdx,
                address.Data.Network.SubIfIdx,
                DateTimeOffset.Now);
            _connections.RegisterConnection(connection);
        }
        LogTcpPacketTrace("C->P", packet, address);
        packet.SetSource(originalRemoteAddress, originalLocalPort);
        packet.SetDestination(GetRedirectAddress(originalLocalAddress), _redirectPort);
        address.SetOutbound(false);
        address.SetLoopback(false);
        address.SetImpostor(false);
        return PacketRewriteKind.Modified;
    }

    private PacketRewriteKind RestoreTcpProxyResponse(IPv4TcpPacket packet, ref WinDivertAddress address)
    {
        if (packet.SourcePort != _redirectPort)
        {
            return PacketRewriteKind.None;
        }

        if (!_connections.TryGetConnection(IpProtocols.Tcp, packet.DestinationPort, out var connection))
        {
            if (Interlocked.Increment(ref _tcpTraceLogCount) <= 80)
            {
                _logger.Debug(
                    $"TCP P->C 找不到连接映射: src={packet.SourceAddress}:{packet.SourcePort} -> " +
                    $"dst={packet.DestinationAddress}:{packet.DestinationPort}, flags={packet.FormatFlags()}, payload={packet.PayloadLength}");
            }

            return PacketRewriteKind.None;
        }

        LogTcpPacketTrace("P->C", packet, address);
        packet.SetSource(connection.RemoteAddress, connection.RemotePort);
        packet.SetDestination(connection.LocalAddress, connection.LocalPort);

        address.SetOutbound(false);
        address.SetLoopback(false);
        address.SetImpostor(false);
        address.Data.Network.IfIdx = connection.IfIdx;
        address.Data.Network.SubIfIdx = connection.SubIfIdx;
        return PacketRewriteKind.Modified;
    }

    private PacketRewriteKind RedirectUdpTargetRequest(IPv4UdpPacket packet, ref WinDivertAddress address)
    {
        if (ShouldBypassDestination(packet.DestinationAddress, packet.DestinationPort, _proxyBypassAddress))
        {
            return PacketRewriteKind.None;
        }

        if (!_connections.IsTracked(
                IpProtocols.Udp,
                packet.SourcePort,
                packet.DestinationAddress,
                packet.DestinationPort))
        {
            return PacketRewriteKind.None;
        }

        if (_blockQuicUdp443 && packet.DestinationPort == 443)
        {
            LogBlockedUdp443(packet);
            return PacketRewriteKind.Drop;
        }

        if (_udpProxy is null)
        {
            return PacketRewriteKind.None;
        }

        var connection = new OriginalConnection(
            IpProtocols.Udp,
            packet.SourceAddress,
            packet.SourcePort,
            packet.DestinationAddress,
            packet.DestinationPort,
            address.Data.Network.IfIdx,
            address.Data.Network.SubIfIdx,
            DateTimeOffset.Now);

        return _udpProxy.TryForwardOutboundPacket(connection, packet.Payload)
            ? PacketRewriteKind.Drop
            : PacketRewriteKind.None;
    }

    private void LogTcpPacketTrace(string direction, IPv4TcpPacket packet, in WinDivertAddress address)
    {
        if (Interlocked.Increment(ref _tcpTraceLogCount) > 80)
        {
            return;
        }

        _logger.Debug(
            $"TCP {direction}: {packet.SourceAddress}:{packet.SourcePort} -> {packet.DestinationAddress}:{packet.DestinationPort}, " +
            $"flags={packet.FormatFlags()}, len={packet.Length}, payload={packet.PayloadLength}, ifIdx={address.Data.Network.IfIdx}, " +
            $"loopback={address.Loopback}, impostor={address.Impostor}");
    }

    private void LogBlockedUdp443(IPv4UdpPacket packet)
    {
        var count = Interlocked.Increment(ref _blockedUdp443Count);
        if (count <= 10 || count % 100 == 0)
        {
            _logger.Info(
                $"已阻断目标 UDP/443 以强制回落 TCP: " +
                $"{packet.SourceAddress}:{packet.SourcePort} -> {packet.DestinationAddress}:{packet.DestinationPort}, count={count}");
        }
    }

    private IPAddress GetRedirectAddress(IPAddress originalLocalAddress)
    {
        return _redirectAddress.Equals(IPAddress.Any) ? originalLocalAddress : _redirectAddress;
    }

    internal static bool ShouldBypassDestination(IPAddress address, ushort port, IPAddress? proxyBypassAddress = null)
    {
        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        if (proxyBypassAddress is not null && address.Equals(proxyBypassAddress))
        {
            return true;
        }

        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        Span<byte> bytes = stackalloc byte[4];
        if (!address.TryWriteBytes(bytes, out _))
        {
            return false;
        }

        // Bypass unspecified (0.0.0.0/8), loopback (127.0.0.0/8), link-local (169.254.0.0/16),
        // RFC1918 private LAN (10/8, 172.16/12, 192.168/16), multicast (224/4), and broadcast/reserved (240/4).
        // Keep 198.18.0.0/15 (Fake-IP) and public IPs eligible for proxying.
        return bytes[0] == 0
            || bytes[0] == 10
            || bytes[0] == 127
            || (bytes[0] == 169 && bytes[1] == 254)
            || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
            || (bytes[0] == 192 && bytes[1] == 168)
            || bytes[0] >= 224;
    }
}
