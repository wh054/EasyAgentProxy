using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;

namespace AppProxyHelper;

internal delegate void InboundIPv4UdpInjector(
    IPAddress remoteAddress,
    ushort remotePort,
    IPAddress localAddress,
    ushort localPort,
    uint ifIdx,
    uint subIfIdx,
    ReadOnlyMemory<byte> payload);

/// <summary>
/// Per-local-UDP-port shared SOCKS5 UDP ASSOCIATE forwarder with direct WinDivert inbound packet injection.
/// Sharing one SOCKS5 UDP association per local socket preserves Cone NAT mapping across multiple WebRTC
/// STUN/TURN/ICE peer destinations and avoids loopback bounce sockets.
/// </summary>
internal sealed class TransparentUdpProxyServer : IAsyncDisposable
{
    private readonly ProxyEndpoint _proxy;
    private readonly TransparentInterceptionConfig _config;
    private readonly AppLogger _logger;
    private readonly InboundIPv4UdpInjector _injectInboundPacket;
    private readonly Dictionary<UdpLocalEndpointKey, SharedSocks5UdpAssociation> _associations = new();
    private readonly object _sync = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private Task? _cleanupTask;
    private bool _disposed;

    public TransparentUdpProxyServer(
        ProxyEndpoint proxy,
        TransparentInterceptionConfig config,
        AppLogger logger,
        InboundIPv4UdpInjector injectInboundPacket)
    {
        _proxy = proxy;
        _config = config;
        _logger = logger;
        _injectInboundPacket = injectInboundPacket;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_proxy.IsSocks)
        {
            throw new InvalidOperationException("transparent.captureUdp=true 时，proxyUri 必须使用 socks:// 或 socks5://。");
        }

        _cleanupTask = Task.Run(() => CleanupLoopAsync(_disposeCts.Token), CancellationToken.None);
        _logger.Info("透明 UDP relay 已启用，按本地端口复用 SOCKS5 UDP ASSOCIATE 转发。");
        return Task.CompletedTask;
    }

    public bool TryForwardOutboundPacket(OriginalConnection original, ReadOnlySpan<byte> payload)
    {
        if (_disposed)
        {
            return false;
        }

        var key = new UdpLocalEndpointKey(original.LocalAddress, original.LocalPort);
        SharedSocks5UdpAssociation association;
        lock (_sync)
        {
            if (_disposed)
            {
                return false;
            }

            if (!_associations.TryGetValue(key, out association!))
            {
                association = new SharedSocks5UdpAssociation(
                    original.LocalAddress,
                    original.LocalPort,
                    original.IfIdx,
                    original.SubIfIdx,
                    _proxy,
                    _config,
                    _logger,
                    _injectInboundPacket);
                _associations[key] = association;
                association.Start();
            }
        }

        association.EnqueueOutbound(
            original.RemoteAddress,
            original.RemotePort,
            original.IfIdx,
            original.SubIfIdx,
            payload);
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        SharedSocks5UdpAssociation[] associations;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            associations = _associations.Values.ToArray();
            _associations.Clear();
        }

        _disposeCts.Cancel();
        if (_cleanupTask is not null)
        {
            await IgnoreExpectedAsync(_cleanupTask);
        }

        foreach (var association in associations)
        {
            await association.DisposeAsync();
        }

        _disposeCts.Dispose();
    }

    private async Task CleanupLoopAsync(CancellationToken cancellationToken)
    {
        var timeout = TimeSpan.FromMilliseconds(Math.Max(1000, _config.UdpIdleTimeoutMs));
        var interval = TimeSpan.FromMilliseconds(Math.Clamp(timeout.TotalMilliseconds / 4, 1000, 10000));

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            var now = DateTimeOffset.UtcNow;
            var idle = new List<SharedSocks5UdpAssociation>();
            lock (_sync)
            {
                foreach (var pair in _associations.ToArray())
                {
                    if (!pair.Value.IsIdle(now, timeout))
                    {
                        continue;
                    }

                    _associations.Remove(pair.Key);
                    idle.Add(pair.Value);
                }
            }

            foreach (var association in idle)
            {
                await association.DisposeAsync();
            }
        }
    }

    internal static byte[] BuildSocks5UdpPacket(IPAddress destinationAddress, ushort destinationPort, ReadOnlySpan<byte> payload)
    {
        return SharedSocks5UdpAssociation.BuildSocks5UdpPacket(destinationAddress, destinationPort, payload);
    }

    internal static bool TryParseSocks5UdpPacket(
        byte[] packet,
        out IPAddress remoteAddress,
        out ushort remotePort,
        out int payloadOffset,
        out int payloadLength)
    {
        return SharedSocks5UdpAssociation.TryParseSocks5UdpPacket(
            packet,
            out remoteAddress,
            out remotePort,
            out payloadOffset,
            out payloadLength);
    }

    private static async Task IgnoreExpectedAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }
}

internal sealed class SharedSocks5UdpAssociation : IAsyncDisposable
{
    private const byte Socks5Version = 0x05;
    private const byte Socks5CommandUdpAssociate = 0x03;
    private const byte Socks5AddressTypeIPv4 = 0x01;
    private const byte Socks5AddressTypeDomain = 0x03;
    private const byte Socks5AddressTypeIPv6 = 0x04;

    private readonly IPAddress _localAddress;
    private readonly ushort _localPort;
    private readonly ProxyEndpoint _proxy;
    private readonly TransparentInterceptionConfig _config;
    private readonly AppLogger _logger;
    private readonly InboundIPv4UdpInjector _injectInboundPacket;
    private readonly Channel<OutboundUdpDatagram> _outboundChannel = Channel.CreateBounded<OutboundUdpDatagram>(
        new BoundedChannelOptions(512)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });
    private readonly ConcurrentDictionary<string, byte> _loggedOutboundPeers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _loggedInboundPeers = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly SemaphoreSlim _associationLock = new(1, 1);

    private uint _ifIdx;
    private uint _subIfIdx;
    private TcpClient? _controlClient;
    private Stream? _controlStream;
    private UdpClient? _proxySocket;
    private IPEndPoint? _socksRelayEndpoint;
    private Task? _sendLoopTask;
    private Task? _proxyReceiveTask;
    private Task? _controlMonitorTask;
    private long _lastActivityMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private long _sentPackets;
    private long _sentBytes;
    private long _receivedPackets;
    private long _receivedBytes;
    private int _errorLogCount;
    private bool _disposed;

    public SharedSocks5UdpAssociation(
        IPAddress localAddress,
        ushort localPort,
        uint ifIdx,
        uint subIfIdx,
        ProxyEndpoint proxy,
        TransparentInterceptionConfig config,
        AppLogger logger,
        InboundIPv4UdpInjector injectInboundPacket)
    {
        _localAddress = localAddress;
        _localPort = localPort;
        _ifIdx = ifIdx;
        _subIfIdx = subIfIdx;
        _proxy = proxy;
        _config = config;
        _logger = logger;
        _injectInboundPacket = injectInboundPacket;
    }

    public void Start()
    {
        _sendLoopTask = Task.Run(() => SendLoopAsync(_disposeCts.Token), CancellationToken.None);
    }

    public void EnqueueOutbound(
        IPAddress remoteAddress,
        ushort remotePort,
        uint ifIdx,
        uint subIfIdx,
        ReadOnlySpan<byte> payload)
    {
        Touch();
        Volatile.Write(ref _ifIdx, ifIdx);
        Volatile.Write(ref _subIfIdx, subIfIdx);
        _outboundChannel.Writer.TryWrite(new OutboundUdpDatagram(remoteAddress, remotePort, payload.ToArray()));
    }

    public bool IsIdle(DateTimeOffset now, TimeSpan timeout)
    {
        var last = DateTimeOffset.FromUnixTimeMilliseconds(Interlocked.Read(ref _lastActivityMs));
        return now - last >= timeout;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _outboundChannel.Writer.TryComplete();
        _disposeCts.Cancel();
        ResetSocksAssociation();

        await IgnoreExpectedAsync(_sendLoopTask);
        await IgnoreExpectedAsync(_proxyReceiveTask);
        await IgnoreExpectedAsync(_controlMonitorTask);

        var sentPackets = Interlocked.Read(ref _sentPackets);
        var sentBytes = Interlocked.Read(ref _sentBytes);
        var recvPackets = Interlocked.Read(ref _receivedPackets);
        var recvBytes = Interlocked.Read(ref _receivedBytes);
        if (sentPackets > 0 || recvPackets > 0)
        {
            _logger.Info(
                $"透明 UDP 会话结束: local={_localAddress}:{_localPort}, " +
                $"peers={_loggedOutboundPeers.Count}, sent={sentPackets}({sentBytes}B), " +
                $"recv={recvPackets}({recvBytes}B)");
        }

        _associationLock.Dispose();
        _disposeCts.Dispose();
    }

    private async Task SendLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var datagram in _outboundChannel.Reader.ReadAllAsync(cancellationToken))
            {
                Touch();
                var peerKey = $"{datagram.RemoteAddress}:{datagram.RemotePort}";
                if (_loggedOutboundPeers.TryAdd(peerKey, 0))
                {
                    _logger.Info(
                        $"透明 UDP 出站: local={_localAddress}:{_localPort} -> {peerKey}, " +
                        $"bytes={datagram.Payload.Length}");
                }

                try
                {
                    var (proxySocket, relayEndpoint) = await EnsureSocksUdpAssociationAsync(cancellationToken);
                    var packet = BuildSocks5UdpPacket(datagram.RemoteAddress, datagram.RemotePort, datagram.Payload);
                    await proxySocket.SendAsync(packet, packet.Length, relayEndpoint).WaitAsync(cancellationToken);
                    Interlocked.Increment(ref _sentPackets);
                    Interlocked.Add(ref _sentBytes, datagram.Payload.Length);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex) when (ex is SocketException or IOException or InvalidOperationException or TimeoutException or ObjectDisposedException)
                {
                    if (Interlocked.Increment(ref _errorLogCount) <= 10)
                    {
                        _logger.Error(
                            $"透明 UDP 转发失败: local={_localAddress}:{_localPort} -> {peerKey}",
                            ex);
                    }

                    ResetSocksAssociation();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task ProxyReceiveLoopAsync(UdpClient proxySocket, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            UdpReceiveResult received;
            try
            {
                received = await proxySocket.ReceiveAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException ex)
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    _logger.Debug($"透明 UDP 接收 SOCKS5 回包结束: localPort={_localPort}, {ex.SocketErrorCode}");
                }

                return;
            }

            Touch();
            if (!TryParseSocks5UdpPacket(
                    received.Buffer,
                    out var remoteAddress,
                    out var remotePort,
                    out var payloadOffset,
                    out var payloadLength))
            {
                _logger.Warn($"收到无效 SOCKS5 UDP 回包，已丢弃: localPort={_localPort}, bytes={received.Buffer.Length}");
                continue;
            }

            if (remoteAddress.AddressFamily != AddressFamily.InterNetwork)
            {
                if (remoteAddress.IsIPv4MappedToIPv6)
                {
                    remoteAddress = remoteAddress.MapToIPv4();
                }
                else
                {
                    _logger.Debug($"忽略非 IPv4 SOCKS5 UDP 回包: localPort={_localPort}, remote={remoteAddress}:{remotePort}");
                    continue;
                }
            }

            var peerKey = $"{remoteAddress}:{remotePort}";
            if (_loggedInboundPeers.TryAdd(peerKey, 0))
            {
                _logger.Info(
                    $"透明 UDP 回包: {peerKey} -> local={_localAddress}:{_localPort}, bytes={payloadLength}");
            }

            Interlocked.Increment(ref _receivedPackets);
            Interlocked.Add(ref _receivedBytes, payloadLength);

            try
            {
                var ifIdx = Volatile.Read(ref _ifIdx);
                var subIfIdx = Volatile.Read(ref _subIfIdx);
                _injectInboundPacket(
                    remoteAddress,
                    remotePort,
                    _localAddress,
                    _localPort,
                    ifIdx,
                    subIfIdx,
                    received.Buffer.AsMemory(payloadOffset, payloadLength));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (Interlocked.Increment(ref _errorLogCount) <= 10)
                {
                    _logger.Error(
                        $"注入透明 UDP 回包失败: {peerKey} -> {_localAddress}:{_localPort}",
                        ex);
                }
            }
        }
    }

    private async Task MonitorControlConnectionAsync(TcpClient controlClient, Stream controlStream, CancellationToken cancellationToken)
    {
        var buffer = new byte[16];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var read = await controlStream.ReadAsync(buffer, cancellationToken);
                if (read == 0)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        if (!cancellationToken.IsCancellationRequested && ReferenceEquals(_controlClient, controlClient))
        {
            _logger.Debug($"SOCKS5 UDP 控制连接关闭，将在下次发送时重建: localPort={_localPort}");
            ResetSocksAssociation();
        }
    }

    private async Task<(UdpClient Socket, IPEndPoint RelayEndpoint)> EnsureSocksUdpAssociationAsync(CancellationToken cancellationToken)
    {
        var existingSocket = _proxySocket;
        var existingRelay = _socksRelayEndpoint;
        if (existingSocket is not null && existingRelay is not null)
        {
            return (existingSocket, existingRelay);
        }

        await _associationLock.WaitAsync(cancellationToken);
        try
        {
            if (_proxySocket is not null && _socksRelayEndpoint is not null)
            {
                return (_proxySocket, _socksRelayEndpoint);
            }

            var controlClient = new TcpClient { NoDelay = true };
            try
            {
                await ConnectWithTimeoutAsync(
                    controlClient,
                    _proxy.Host.Trim('[', ']'),
                    _proxy.Port,
                    TimeSpan.FromMilliseconds(_config.ProxyConnectTimeoutMs),
                    cancellationToken);

                var controlStream = controlClient.GetStream();
                await ProxyDiagnostics.NegotiateSocks5Async(controlStream, _proxy, cancellationToken);

                var request = new byte[]
                {
                    Socks5Version,
                    Socks5CommandUdpAssociate,
                    0x00,
                    Socks5AddressTypeIPv4,
                    0x00, 0x00, 0x00, 0x00,
                    0x00, 0x00
                };

                await controlStream.WriteAsync(request, cancellationToken);
                var relayEndpoint = await ReadSocks5ReplyEndpointAsync(controlStream, cancellationToken);
                if (relayEndpoint.Address.Equals(IPAddress.Any) || relayEndpoint.Address.Equals(IPAddress.IPv6Any))
                {
                    relayEndpoint = new IPEndPoint(
                        await ResolveProxyAddressAsync(relayEndpoint.Address.AddressFamily, cancellationToken),
                        relayEndpoint.Port);
                }

                var bindAddress = relayEndpoint.AddressFamily == AddressFamily.InterNetworkV6
                    ? IPAddress.IPv6Any
                    : IPAddress.Any;
                var proxySocket = new UdpClient(new IPEndPoint(bindAddress, 0));
                _controlClient = controlClient;
                _controlStream = controlStream;
                _proxySocket = proxySocket;
                _socksRelayEndpoint = relayEndpoint;
                _proxyReceiveTask = Task.Run(() => ProxyReceiveLoopAsync(proxySocket, _disposeCts.Token), CancellationToken.None);
                _controlMonitorTask = Task.Run(() => MonitorControlConnectionAsync(controlClient, controlStream, _disposeCts.Token), CancellationToken.None);

                _logger.Info(
                    $"SOCKS5 UDP ASSOCIATE 已建立: local={_localAddress}:{_localPort}, relay={relayEndpoint}");

                return (proxySocket, relayEndpoint);
            }
            catch
            {
                controlClient.Dispose();
                throw;
            }
        }
        finally
        {
            _associationLock.Release();
        }
    }

    private void ResetSocksAssociation()
    {
        _socksRelayEndpoint = null;
        var proxySocket = Interlocked.Exchange(ref _proxySocket, null);
        proxySocket?.Dispose();
        var controlStream = Interlocked.Exchange(ref _controlStream, null);
        controlStream?.Dispose();
        var controlClient = Interlocked.Exchange(ref _controlClient, null);
        controlClient?.Dispose();
    }

    private async Task<IPEndPoint> ReadSocks5ReplyEndpointAsync(Stream stream, CancellationToken cancellationToken)
    {
        var response = await ReadExactAsync(stream, 4, cancellationToken);
        if (response[0] != Socks5Version)
        {
            throw new InvalidOperationException($"SOCKS5 UDP ASSOCIATE 响应版本异常: 0x{response[0]:X2}");
        }

        if (response[1] != 0x00)
        {
            throw new InvalidOperationException($"SOCKS5 UDP ASSOCIATE 失败，reply=0x{response[1]:X2}");
        }

        var address = await ReadSocksAddressAsync(stream, response[3], cancellationToken);
        var portBytes = await ReadExactAsync(stream, 2, cancellationToken);
        var port = (portBytes[0] << 8) | portBytes[1];
        return new IPEndPoint(address, port);
    }

    private async Task<IPAddress> ReadSocksAddressAsync(
        Stream stream,
        byte addressType,
        CancellationToken cancellationToken)
    {
        return addressType switch
        {
            Socks5AddressTypeIPv4 => new IPAddress(await ReadExactAsync(stream, 4, cancellationToken)),
            Socks5AddressTypeIPv6 => new IPAddress(await ReadExactAsync(stream, 16, cancellationToken)),
            Socks5AddressTypeDomain => await ResolveDomainReplyAsync(stream, cancellationToken),
            _ => throw new InvalidOperationException($"SOCKS5 地址类型异常: 0x{addressType:X2}")
        };
    }

    private async Task<IPAddress> ResolveDomainReplyAsync(Stream stream, CancellationToken cancellationToken)
    {
        var length = (await ReadExactAsync(stream, 1, cancellationToken))[0];
        var domain = Encoding.ASCII.GetString(await ReadExactAsync(stream, length, cancellationToken));
        var addresses = await Dns.GetHostAddressesAsync(domain, cancellationToken);
        return addresses.FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork)
            ?? addresses.FirstOrDefault()
            ?? throw new InvalidOperationException($"无法解析 SOCKS5 UDP relay 域名: {domain}");
    }

    private async Task<IPAddress> ResolveProxyAddressAsync(
        AddressFamily preferredFamily,
        CancellationToken cancellationToken)
    {
        var host = _proxy.Host.Trim('[', ']');
        if (IPAddress.TryParse(host, out var address))
        {
            return address;
        }

        var addresses = await Dns.GetHostAddressesAsync(host, cancellationToken);
        return addresses.FirstOrDefault(item => item.AddressFamily == preferredFamily)
            ?? addresses.FirstOrDefault(item => item.AddressFamily == AddressFamily.InterNetwork)
            ?? addresses.FirstOrDefault()
            ?? throw new InvalidOperationException($"无法解析 SOCKS5 代理地址: {_proxy.Host}");
    }

    internal static byte[] BuildSocks5UdpPacket(IPAddress destinationAddress, ushort destinationPort, ReadOnlySpan<byte> payload)
    {
        var addressBytes = destinationAddress.GetAddressBytes();
        var addressType = addressBytes.Length switch
        {
            4 => Socks5AddressTypeIPv4,
            16 => Socks5AddressTypeIPv6,
            _ => throw new InvalidOperationException($"SOCKS5 不支持的地址长度: {addressBytes.Length}")
        };

        var packet = new byte[6 + addressBytes.Length + payload.Length];
        packet[0] = 0x00;
        packet[1] = 0x00;
        packet[2] = 0x00;
        packet[3] = addressType;
        Buffer.BlockCopy(addressBytes, 0, packet, 4, addressBytes.Length);
        var portOffset = 4 + addressBytes.Length;
        packet[portOffset] = (byte)(destinationPort >> 8);
        packet[portOffset + 1] = (byte)(destinationPort & 0xFF);
        payload.CopyTo(packet.AsSpan(portOffset + 2));
        return packet;
    }

    internal static bool TryParseSocks5UdpPacket(
        byte[] packet,
        out IPAddress remoteAddress,
        out ushort remotePort,
        out int payloadOffset,
        out int payloadLength)
    {
        remoteAddress = IPAddress.None;
        remotePort = 0;
        payloadOffset = 0;
        payloadLength = 0;

        if (packet.Length < 10 || packet[0] != 0x00 || packet[1] != 0x00 || packet[2] != 0x00)
        {
            return false;
        }

        var addressType = packet[3];
        if (addressType == Socks5AddressTypeIPv4)
        {
            if (packet.Length < 10)
            {
                return false;
            }

            remoteAddress = new IPAddress(packet.AsSpan(4, 4));
            remotePort = (ushort)((packet[8] << 8) | packet[9]);
            payloadOffset = 10;
            payloadLength = packet.Length - payloadOffset;
            return payloadLength >= 0;
        }

        if (addressType == Socks5AddressTypeIPv6)
        {
            if (packet.Length < 22)
            {
                return false;
            }

            remoteAddress = new IPAddress(packet.AsSpan(4, 16));
            remotePort = (ushort)((packet[20] << 8) | packet[21]);
            payloadOffset = 22;
            payloadLength = packet.Length - payloadOffset;
            return payloadLength >= 0;
        }

        return false;
    }

    private static async Task<byte[]> ReadExactAsync(Stream stream, int length, CancellationToken cancellationToken)
    {
        var buffer = new byte[length];
        var offset = 0;
        while (offset < length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, length - offset), cancellationToken);
            if (read == 0)
            {
                throw new IOException("连接被对端关闭。");
            }

            offset += read;
        }

        return buffer;
    }

    private static async Task ConnectWithTimeoutAsync(
        TcpClient client,
        string host,
        int port,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        try
        {
            await client.ConnectAsync(host, port, timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"连接代理超时: {host}:{port}, timeout={timeout.TotalMilliseconds:0}ms");
        }
    }

    private void Touch()
    {
        Interlocked.Exchange(ref _lastActivityMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    private static async Task IgnoreExpectedAsync(Task? task)
    {
        if (task is null)
        {
            return;
        }

        try
        {
            await task;
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SocketException)
        {
        }
    }

    private readonly record struct OutboundUdpDatagram(
        IPAddress RemoteAddress,
        ushort RemotePort,
        byte[] Payload);
}
