using System.Net;
using System.Net.Sockets;

namespace AppProxyHelper;

internal readonly struct IPv4UdpPacket
{
    private const int MinIPv4HeaderLength = 20;
    private const int UdpHeaderLength = 8;
    private const int MaxUdpPayloadLength = 65507;
    private static int _nextPacketId;

    private readonly byte[] _buffer;
    private readonly int _udpOffset;

    private IPv4UdpPacket(byte[] buffer, int length, int ipHeaderLength, ushort udpLength)
    {
        _buffer = buffer;
        Length = length;
        IpHeaderLength = ipHeaderLength;
        _udpOffset = ipHeaderLength;
        UdpLength = udpLength;
    }

    public int Length { get; }
    public int IpHeaderLength { get; }
    public ushort UdpLength { get; }
    public IPAddress SourceAddress => new(_buffer.AsSpan(12, 4));
    public IPAddress DestinationAddress => new(_buffer.AsSpan(16, 4));
    public ushort SourcePort => ReadUInt16(_buffer, _udpOffset);
    public ushort DestinationPort => ReadUInt16(_buffer, _udpOffset + 2);
    public ReadOnlySpan<byte> Payload => _buffer.AsSpan(_udpOffset + UdpHeaderLength, UdpLength - UdpHeaderLength);

    public static bool TryParse(byte[] buffer, int length, out IPv4UdpPacket packet)
    {
        packet = default;

        if (length < MinIPv4HeaderLength)
        {
            return false;
        }

        var version = buffer[0] >> 4;
        var ipHeaderLength = (buffer[0] & 0x0F) * 4;
        if (version != 4 || ipHeaderLength < MinIPv4HeaderLength)
        {
            return false;
        }

        if (length < ipHeaderLength + UdpHeaderLength)
        {
            return false;
        }

        if (buffer[9] != IpProtocols.Udp)
        {
            return false;
        }

        var fragment = ReadUInt16(buffer, 6);
        if ((fragment & 0x3FFF) != 0)
        {
            return false;
        }

        var udpLength = ReadUInt16(buffer, ipHeaderLength + 4);
        if (udpLength < UdpHeaderLength || length < ipHeaderLength + udpLength)
        {
            return false;
        }

        packet = new IPv4UdpPacket(buffer, length, ipHeaderLength, udpLength);
        return true;
    }

    public static byte[] Build(
        IPAddress sourceAddress,
        ushort sourcePort,
        IPAddress destinationAddress,
        ushort destinationPort,
        ReadOnlySpan<byte> payload)
    {
        if (sourceAddress.AddressFamily != AddressFamily.InterNetwork
            || destinationAddress.AddressFamily != AddressFamily.InterNetwork)
        {
            throw new InvalidOperationException("当前 WinDivert 透明代理实现仅支持 IPv4 UDP 包构建。");
        }

        if (payload.Length > MaxUdpPayloadLength)
        {
            throw new ArgumentOutOfRangeException(nameof(payload), "UDP 载荷长度超过 IPv4 限制。");
        }

        var udpLength = UdpHeaderLength + payload.Length;
        var totalLength = MinIPv4HeaderLength + udpLength;
        var buffer = new byte[totalLength];
        var packetId = (ushort)(Interlocked.Increment(ref _nextPacketId) & 0xFFFF);

        buffer[0] = 0x45; // IPv4, IHL=5 (20 bytes)
        buffer[1] = 0x00;
        WriteUInt16(buffer, 2, (ushort)totalLength);
        WriteUInt16(buffer, 4, packetId);
        WriteUInt16(buffer, 6, 0x0000);
        buffer[8] = 64; // TTL
        buffer[9] = IpProtocols.Udp;
        // IPv4 checksum at 10..11 left 0 for WinDivertHelperCalcChecksums

        sourceAddress.TryWriteBytes(buffer.AsSpan(12, 4), out _);
        destinationAddress.TryWriteBytes(buffer.AsSpan(16, 4), out _);

        WriteUInt16(buffer, MinIPv4HeaderLength, sourcePort);
        WriteUInt16(buffer, MinIPv4HeaderLength + 2, destinationPort);
        WriteUInt16(buffer, MinIPv4HeaderLength + 4, (ushort)udpLength);
        // UDP checksum at 26..27 left 0 for WinDivertHelperCalcChecksums

        payload.CopyTo(buffer.AsSpan(MinIPv4HeaderLength + UdpHeaderLength));
        return buffer;
    }

    public void SetSource(IPAddress address, ushort port)
    {
        WriteAddress(12, address);
        WriteUInt16(_buffer, _udpOffset, port);
    }

    public void SetDestination(IPAddress address, ushort port)
    {
        WriteAddress(16, address);
        WriteUInt16(_buffer, _udpOffset + 2, port);
    }

    private static ushort ReadUInt16(byte[] buffer, int offset)
    {
        return (ushort)((buffer[offset] << 8) | buffer[offset + 1]);
    }

    private static void WriteUInt16(byte[] buffer, int offset, ushort value)
    {
        buffer[offset] = (byte)(value >> 8);
        buffer[offset + 1] = (byte)(value & 0xFF);
    }

    private void WriteAddress(int offset, IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        if (bytes.Length != 4)
        {
            throw new InvalidOperationException("当前 WinDivert 透明代理实现仅支持 IPv4 地址。");
        }

        Buffer.BlockCopy(bytes, 0, _buffer, offset, 4);
    }
}

internal readonly struct IPv6TransportHeader
{
    private const int IPv6HeaderLength = 40;

    private IPv6TransportHeader(byte protocol, ushort sourcePort, ushort destinationPort, bool isLoopbackOrUnspecifiedDestination)
    {
        Protocol = protocol;
        SourcePort = sourcePort;
        DestinationPort = destinationPort;
        IsLoopbackOrUnspecifiedDestination = isLoopbackOrUnspecifiedDestination;
    }

    public byte Protocol { get; }
    public ushort SourcePort { get; }
    public ushort DestinationPort { get; }
    public bool IsLoopbackOrUnspecifiedDestination { get; }

    public static bool TryParse(byte[] buffer, int length, out IPv6TransportHeader header)
    {
        header = default;
        if (length < IPv6HeaderLength + 4 || (buffer[0] >> 4) != 6)
        {
            return false;
        }

        var nextHeader = buffer[6];
        if (nextHeader is not (IpProtocols.Tcp or IpProtocols.Udp))
        {
            return false;
        }

        var dst = buffer.AsSpan(24, 16);
        var isLoopbackOrUnspecified = IsLoopbackOrUnspecifiedAddress(dst);
        var sourcePort = (ushort)((buffer[IPv6HeaderLength] << 8) | buffer[IPv6HeaderLength + 1]);
        var destinationPort = (ushort)((buffer[IPv6HeaderLength + 2] << 8) | buffer[IPv6HeaderLength + 3]);

        header = new IPv6TransportHeader(nextHeader, sourcePort, destinationPort, isLoopbackOrUnspecified);
        return true;
    }

    private static bool IsLoopbackOrUnspecifiedAddress(ReadOnlySpan<byte> addr)
    {
        for (var i = 0; i < 15; i++)
        {
            if (addr[i] != 0)
            {
                return false;
            }
        }

        return addr[15] is 0 or 1;
    }
}
