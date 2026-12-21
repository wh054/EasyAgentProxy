using AppProxyHelper;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

internal static class SkydiveTests
{
    internal static void Config()
    {
        var socks = SkydiveSession.BuildInterceptionConfig(
            new SkydiveInterceptRequest("socks5://127.0.0.1:7890", @"C:\WinDivert\WinDivert.dll", @"C:\logs"));
        if (socks.Value.Mode != "Transparent") throw new Exception("expected Transparent mode");
        if (!socks.Value.TargetProcessNames.SequenceEqual(["Skydive.exe"])) throw new Exception("expected Skydive.exe only");
        if (socks.Value.Transparent.TrackChildProcesses) throw new Exception("must not track codex.exe child processes");
        if (!socks.Value.Transparent.CaptureUdp) throw new Exception("expected UDP capture for socks5");
        if (socks.Value.Transparent.BlockQuicUdp443) throw new Exception("must not block WebRTC/TURN UDP 443");
        if (!socks.Value.Transparent.BlockTargetIPv6) throw new Exception("expected IPv6 blocking for Skydive");
        if (!socks.Value.Transparent.EnableDomainSniffing) throw new Exception("expected TLS SNI sniffing");
        if (socks.Value.Transparent.RedirectListenPort != 0) throw new Exception("expected ephemeral TCP redirect port");
        if (socks.Value.Transparent.TlsHandshakeRetryCount < 1) throw new Exception("expected TLS handshake retry");
        if (!string.Equals(socks.Value.Transparent.TargetExecutablePathSuffix, @"resources\skydive\Skydive.exe", StringComparison.OrdinalIgnoreCase))
            throw new Exception("expected Skydive executable path suffix");

        var http = SkydiveSession.BuildInterceptionConfig(
            new SkydiveInterceptRequest("http://127.0.0.1:7890", @"C:\WinDivert\WinDivert.dll", @"C:\logs"));
        if (http.Value.Transparent.CaptureUdp) throw new Exception("HTTP proxy must not enable SOCKS5 UDP capture");
    }

    internal static void Lease() => LeaseAsync().GetAwaiter().GetResult();

    private static async Task LeaseAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var pipeName = $"EasyProxy.Skydive.Test.{Guid.NewGuid():N}";
            using var launcher = SteamProxyProcessController.CreateUserPipe(pipeName);
            using var worker = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            var wait = launcher.WaitForConnectionAsync(timeout.Token);
            await worker.ConnectAsync(timeout.Token);
            await wait;

            FakeInterceptionSession? createdSession = null;
            SkydiveInterceptRequest? observedRequest = null;
            var holdTask = SkydiveSession.HoldInterceptionAsync(
                worker,
                (request, _) =>
                {
                    observedRequest = request;
                    createdSession = new FakeInterceptionSession();
                    return createdSession;
                });

            var payload = JsonSerializer.Serialize(new SkydiveInterceptRequest("socks5://127.0.0.1:7890", "WinDivert.dll", dir.FullName)) + "\n";
            await launcher.WriteAsync(Encoding.UTF8.GetBytes(payload), timeout.Token);
            await launcher.FlushAsync(timeout.Token);

            using var reader = new StreamReader(launcher, Encoding.UTF8, false, 1024, leaveOpen: true);
            var ready = await reader.ReadLineAsync(timeout.Token);
            if (ready != "ready") throw new Exception($"expected ready, got: {ready}");
            if (observedRequest?.ProxyUri != "socks5://127.0.0.1:7890") throw new Exception("request mismatch");
            if (createdSession is null || !createdSession.Started || createdSession.Disposed) throw new Exception("session not active");

            launcher.Dispose();
            var exitCode = await holdTask.WaitAsync(timeout.Token);
            if (exitCode != 0 || !createdSession.Disposed) throw new Exception("lease did not dispose interception session");
        }
        finally
        {
            dir.Delete(true);
        }
    }

    internal static void SharedUdpRelay() => SharedUdpRelayAsync().GetAwaiter().GetResult();

    private static async Task SharedUdpRelayAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            using var logger = AppLogger.CreateForLaunch(dir.FullName);
            using var socksTcp = new TcpListener(IPAddress.Loopback, 0);
            socksTcp.Start();
            var socksPort = ((IPEndPoint)socksTcp.LocalEndpoint).Port;

            using var socksUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            var socksUdpPort = ((IPEndPoint)socksUdp.Client.LocalEndPoint!).Port;

            var controlConnections = 0;
            var controlSockets = new ConcurrentBag<TcpClient>();
            var serverAcceptTask = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    TcpClient client;
                    try { client = await socksTcp.AcceptTcpClientAsync(ct); }
                    catch { break; }

                    Interlocked.Increment(ref controlConnections);
                    controlSockets.Add(client);
                    _ = Task.Run(async () =>
                    {
                        var s = client.GetStream();
                        var buf = new byte[16];
                        await s.ReadExactlyAsync(buf.AsMemory(0, 3), ct);
                        await s.WriteAsync(new byte[] { 0x05, 0x00 }, ct);
                        await s.ReadExactlyAsync(buf.AsMemory(0, 10), ct);
                        if (buf[1] != 0x03) throw new Exception("expected UDP ASSOCIATE");
                        var reply = new byte[]
                        {
                            0x05, 0x00, 0x00, 0x01,
                            127, 0, 0, 1,
                            (byte)(socksUdpPort >> 8), (byte)(socksUdpPort & 0xFF)
                        };
                        await s.WriteAsync(reply, ct);
                        try { await Task.Delay(Timeout.Infinite, ct); } catch { }
                    }, ct);
                }
            }, ct);

            var injected = new ConcurrentQueue<(IPAddress RemoteIp, ushort RemotePort, IPAddress LocalIp, ushort LocalPort, uint IfIdx, uint SubIfIdx, byte[] Payload)>();
            var injectedSignal = new SemaphoreSlim(0);

            var proxy = ProxyEndpoint.Parse($"socks5://127.0.0.1:{socksPort}");
            var config = new TransparentInterceptionConfig { CaptureUdp = true, ProxyConnectTimeoutMs = 5000 };
            await using var udpServer = new TransparentUdpProxyServer(
                proxy,
                config,
                logger,
                (remoteIp, remotePort, localIp, localPort, ifIdx, subIfIdx, payload) =>
                {
                    injected.Enqueue((remoteIp, remotePort, localIp, localPort, ifIdx, subIfIdx, payload.ToArray()));
                    injectedSignal.Release();
                });
            await udpServer.StartAsync(ct);

            var localIp = IPAddress.Parse("192.168.1.50");
            const ushort localPort = 55000;
            var peer1 = new OriginalConnection(IpProtocols.Udp, localIp, localPort, IPAddress.Parse("198.51.100.10"), 3478, 7, 1, DateTimeOffset.UtcNow);
            var peer2 = new OriginalConnection(IpProtocols.Udp, localIp, localPort, IPAddress.Parse("203.0.113.20"), 50000, 7, 1, DateTimeOffset.UtcNow);

            if (!udpServer.TryForwardOutboundPacket(peer1, "stun-bind"u8)) throw new Exception("peer1 enqueue failed");
            if (!udpServer.TryForwardOutboundPacket(peer2, "webrtc-dtls"u8)) throw new Exception("peer2 enqueue failed");

            var recv1 = await socksUdp.ReceiveAsync(ct);
            var recv2 = await socksUdp.ReceiveAsync(ct);

            if (Volatile.Read(ref controlConnections) != 1)
                throw new Exception($"expected 1 shared SOCKS5 UDP association, got {controlConnections}");

            if (!TransparentUdpProxyServer.TryParseSocks5UdpPacket(recv1.Buffer, out var d1Ip, out var d1Port, out var o1, out var l1)
                || !TransparentUdpProxyServer.TryParseSocks5UdpPacket(recv2.Buffer, out var d2Ip, out var d2Port, out var o2, out var l2))
                throw new Exception("failed to parse forwarded SOCKS5 UDP packets");

            var forwarded = new[]
            {
                (d1Ip.ToString(), d1Port, Encoding.ASCII.GetString(recv1.Buffer, o1, l1)),
                (d2Ip.ToString(), d2Port, Encoding.ASCII.GetString(recv2.Buffer, o2, l2))
            };
            if (!forwarded.Contains(("198.51.100.10", (ushort)3478, "stun-bind"))
                || !forwarded.Contains(("203.0.113.20", (ushort)50000, "webrtc-dtls")))
                throw new Exception("unexpected forwarded UDP destinations/payloads");

            // Send back responses from peer1 AND an unsolicited Full-Cone peer3.
            var resp1 = TransparentUdpProxyServer.BuildSocks5UdpPacket(IPAddress.Parse("198.51.100.10"), 3478, "stun-ok"u8);
            var resp3 = TransparentUdpProxyServer.BuildSocks5UdpPacket(IPAddress.Parse("203.0.113.99"), 443, "ice-punch"u8);
            await socksUdp.SendAsync(resp1, resp1.Length, recv1.RemoteEndPoint).WaitAsync(ct);
            await socksUdp.SendAsync(resp3, resp3.Length, recv1.RemoteEndPoint).WaitAsync(ct);

            await injectedSignal.WaitAsync(ct);
            await injectedSignal.WaitAsync(ct);

            var items = injected.ToArray();
            if (items.Length != 2) throw new Exception($"expected 2 injected packets, got {items.Length}");
            if (!items.Any(i => i.RemoteIp.Equals(IPAddress.Parse("198.51.100.10")) && i.RemotePort == 3478 && i.LocalPort == localPort && i.IfIdx == 7 && Encoding.ASCII.GetString(i.Payload) == "stun-ok"))
                throw new Exception("missing peer1 inbound injection");
            if (!items.Any(i => i.RemoteIp.Equals(IPAddress.Parse("203.0.113.99")) && i.RemotePort == 443 && i.LocalPort == localPort && i.IfIdx == 7 && Encoding.ASCII.GetString(i.Payload) == "ice-punch"))
                throw new Exception("missing Full-Cone peer3 inbound injection");

            // Verify IPv4UdpPacket.Build + TryParse round-trip.
            var built = IPv4UdpPacket.Build(IPAddress.Parse("203.0.113.99"), 443, localIp, localPort, "ice-punch"u8);
            if (!IPv4UdpPacket.TryParse(built, built.Length, out var parsed)
                || !parsed.SourceAddress.Equals(IPAddress.Parse("203.0.113.99"))
                || parsed.SourcePort != 443
                || !parsed.DestinationAddress.Equals(localIp)
                || parsed.DestinationPort != localPort
                || !parsed.Payload.SequenceEqual("ice-punch"u8))
                throw new Exception("IPv4UdpPacket round-trip mismatch");

            foreach (var c in controlSockets) c.Dispose();
            socksTcp.Stop();
            await serverAcceptTask;
        }
        finally
        {
            dir.Delete(true);
        }
    }

    internal static void PacketRewriterAndIPv6()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            using var logger = AppLogger.CreateForLaunch(dir.FullName);

            // Bypass policy checks
            if (!WinDivertPacketRewriter.ShouldBypassDestination(IPAddress.Loopback, 443)) throw new Exception("must bypass loopback");
            if (!WinDivertPacketRewriter.ShouldBypassDestination(IPAddress.Parse("192.168.1.1"), 53)) throw new Exception("must bypass RFC1918 192.168");
            if (!WinDivertPacketRewriter.ShouldBypassDestination(IPAddress.Parse("10.0.0.1"), 443)) throw new Exception("must bypass RFC1918 10/8");
            if (!WinDivertPacketRewriter.ShouldBypassDestination(IPAddress.Parse("172.16.0.1"), 443)) throw new Exception("must bypass RFC1918 172.16");
            if (!WinDivertPacketRewriter.ShouldBypassDestination(IPAddress.Parse("224.0.0.251"), 5353)) throw new Exception("must bypass mDNS multicast");
            if (!WinDivertPacketRewriter.ShouldBypassDestination(IPAddress.Parse("255.255.255.255"), 67)) throw new Exception("must bypass broadcast");
            if (!WinDivertPacketRewriter.ShouldBypassDestination(IPAddress.Parse("169.254.1.2"), 443)) throw new Exception("must bypass link-local");
            if (WinDivertPacketRewriter.ShouldBypassDestination(IPAddress.Parse("1.1.1.1"), 53)) throw new Exception("must not bypass public IP");
            if (WinDivertPacketRewriter.ShouldBypassDestination(IPAddress.Parse("198.18.0.5"), 443)) throw new Exception("must not bypass Fake-IP 198.18/15");
            if (!WinDivertPacketRewriter.ShouldBypassDestination(IPAddress.Parse("198.51.100.1"), 7890, IPAddress.Parse("198.51.100.1")))
                throw new Exception("must bypass explicit proxy IP");

            // Self-PID exclusion & IPv6 tracking
            var table = new TransparentConnectionTable(logger, false, Array.Empty<string>(), new[] { "Skydive.exe" });
            if (table.IsTargetProcess((uint)Environment.ProcessId)) throw new Exception("must exclude own PID");

            // Track a synthetic target PID (using non-self synthetic PID 424242 via SetTargetProcess)
            table.SetTargetProcess(424242, @"C:\Program Files\WindowsApps\OpenAI.Codex\app\resources\skydive\Skydive.exe");
            var flowAddr = new WinDivertAddress { Bits = ((uint)WinDivertEvent.FlowEstablished << 8) | (1u << 20) }; // IPv6=1
            flowAddr.Data.Flow = new WinDivertFlowData
            {
                EndpointId = 100,
                ProcessId = 424242,
                Protocol = IpProtocols.Udp,
                LocalPort = 60123,
                RemoteAddr0 = 0x26064700,
                RemotePort = 443
            };
            table.HandleFlowEvent(flowAddr);
            if (!table.IsTrackedIPv6(IpProtocols.Udp, 60123)) throw new Exception("IPv6 UDP port should be tracked");

            var rewriter = new WinDivertPacketRewriter(table, IPAddress.Any, 19080, null, false, logger);
            var ipv6Packet = new byte[48];
            ipv6Packet[0] = 0x60; // IPv6
            ipv6Packet[6] = IpProtocols.Udp;
            ipv6Packet[24] = 0x26; // public dst 2606:...
            ipv6Packet[40] = 60123 >> 8;
            ipv6Packet[41] = 60123 & 0xFF;
            ipv6Packet[42] = 443 >> 8;
            ipv6Packet[43] = 443 & 0xFF;

            var netAddr = new WinDivertAddress { Bits = (1u << 17) | (1u << 20) }; // Outbound=1, IPv6=1
            if (!rewriter.ShouldDropTrackedIPv6(ipv6Packet, ipv6Packet.Length, netAddr))
                throw new Exception("tracked Skydive IPv6 UDP should be dropped");

            // Different source port (another process) must NOT be dropped
            ipv6Packet[40] = 60124 >> 8;
            ipv6Packet[41] = 60124 & 0xFF;
            if (rewriter.ShouldDropTrackedIPv6(ipv6Packet, ipv6Packet.Length, netAddr))
                throw new Exception("untracked IPv6 port must not be dropped");

            // Loopback ::1 destination must NOT be dropped even for tracked port
            ipv6Packet[40] = 60123 >> 8;
            ipv6Packet[41] = 60123 & 0xFF;
            Array.Clear(ipv6Packet, 24, 16);
            ipv6Packet[39] = 1;
            if (rewriter.ShouldDropTrackedIPv6(ipv6Packet, ipv6Packet.Length, netAddr))
                throw new Exception("IPv6 loopback must not be dropped");

            // TCP teardown grace: released TCP connection remains resolvable briefly for FIN/ACK rewrite
            // and is cleanly replaced if the port is reused.
            var orig1 = new OriginalConnection(IpProtocols.Tcp, IPAddress.Loopback, 61001, IPAddress.Parse("104.18.32.47"), 443, 3, 0, DateTimeOffset.UtcNow);
            table.RegisterConnection(orig1);
            table.ReleaseConnection(orig1);
            if (!table.TryGetConnection(IpProtocols.Tcp, 61001, out var graceConn) || !graceConn.RemoteAddress.Equals(orig1.RemoteAddress))
                throw new Exception("released TCP connection should remain resolvable during teardown grace");
            var orig2 = new OriginalConnection(IpProtocols.Tcp, IPAddress.Loopback, 61001, IPAddress.Parse("1.1.1.1"), 443, 3, 0, DateTimeOffset.UtcNow);
            table.RegisterConnection(orig2);
            if (!table.TryGetConnection(IpProtocols.Tcp, 61001, out var reusedConn) || !reusedConn.RemoteAddress.Equals(orig2.RemoteAddress))
                throw new Exception("new connection on reused port should replace teardown grace entry");
        }
        finally
        {
            dir.Delete(true);
        }
    }

    internal static void TcpTlsRetry() => TcpTlsRetryAsync().GetAwaiter().GetResult();

    private static async Task TcpTlsRetryAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            using var logger = AppLogger.CreateForLaunch(dir.FullName);
            using var mockSocks = new TcpListener(IPAddress.Loopback, 0);
            mockSocks.Start();
            var socksPort = ((IPEndPoint)mockSocks.LocalEndpoint).Port;

            var table = new TransparentConnectionTable(logger, false, Array.Empty<string>(), Array.Empty<string>());
            var config = new TransparentInterceptionConfig
            {
                RedirectListenAddress = "127.0.0.1",
                RedirectListenPort = 0,
                EnableDomainSniffing = true,
                TlsHandshakeRetryCount = 2,
                ProxyConnectTimeoutMs = 5000
            };
            await using var tcpServer = new TransparentTcpProxyServer(
                IPAddress.Loopback,
                0,
                ProxyEndpoint.Parse($"socks5://127.0.0.1:{socksPort}"),
                table,
                config,
                logger);
            await tcpServer.StartAsync(ct);

            var hello = BuildTlsClientHelloWithSni("chatgpt.com");
            if (!TransparentTcpProxyServer.IsCompleteSingleTlsClientHello(hello))
                throw new Exception("test ClientHello not recognized as complete");

            var attempts = 0;
            var mockTask = Task.Run(async () =>
            {
                for (var i = 0; i < 2; i++)
                {
                    using var upstream = await mockSocks.AcceptTcpClientAsync(ct);
                    attempts++;
                    var s = upstream.GetStream();
                    var hdr = new byte[3];
                    await s.ReadExactlyAsync(hdr, ct);
                    await s.WriteAsync(new byte[] { 0x05, 0x00 }, ct);
                    var reqHead = new byte[5];
                    await s.ReadExactlyAsync(reqHead, ct);
                    if (reqHead[3] != 0x03) throw new Exception("expected SNI domain SOCKS5 connect");
                    var hostLen = reqHead[4];
                    var hostAndPort = new byte[hostLen + 2];
                    await s.ReadExactlyAsync(hostAndPort, ct);
                    var host = Encoding.ASCII.GetString(hostAndPort, 0, hostLen);
                    if (host != "chatgpt.com") throw new Exception($"expected chatgpt.com SNI, got {host}");
                    await s.WriteAsync(new byte[] { 0x05, 0x00, 0x00, 0x01, 127, 0, 0, 1, 0, 80 }, ct);

                    var receivedHello = new byte[hello.Length];
                    await s.ReadExactlyAsync(receivedHello, ct);
                    if (!receivedHello.SequenceEqual(hello)) throw new Exception("ClientHello mismatch");

                    if (i == 0)
                    {
                        // Simulate dead proxy node closing immediately before ServerHello.
                        continue;
                    }

                    await s.WriteAsync("server-hello"u8.ToArray(), ct);
                    var appData = new byte[5];
                    await s.ReadExactlyAsync(appData, ct);
                    if (!appData.AsSpan().SequenceEqual("later"u8)) throw new Exception("app data mismatch");
                    await s.WriteAsync("ack"u8.ToArray(), ct);
                }
            }, ct);

            using var client = new TcpClient();
            client.Client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            var clientPort = (ushort)((IPEndPoint)client.Client.LocalEndPoint!).Port;
            table.RegisterConnection(new OriginalConnection(
                IpProtocols.Tcp,
                IPAddress.Loopback,
                clientPort,
                IPAddress.Parse("104.18.32.47"),
                443,
                1,
                0,
                DateTimeOffset.UtcNow));

            await client.ConnectAsync(IPAddress.Loopback, tcpServer.ListenPort, ct);
            var cs = client.GetStream();
            await cs.WriteAsync(hello, ct);

            var firstReply = new byte[12];
            await cs.ReadExactlyAsync(firstReply, ct);
            if (!firstReply.AsSpan().SequenceEqual("server-hello"u8)) throw new Exception("expected server-hello after retry");

            await cs.WriteAsync("later"u8.ToArray(), ct);
            var ack = new byte[3];
            await cs.ReadExactlyAsync(ack, ct);
            if (!ack.AsSpan().SequenceEqual("ack"u8)) throw new Exception("expected ack");

            client.Close();
            await mockTask;
            if (attempts != 2) throw new Exception($"expected 2 attempts, got {attempts}");
        }
        finally
        {
            dir.Delete(true);
        }
    }

    private static byte[] BuildTlsClientHelloWithSni(string host)
    {
        var hostBytes = Encoding.ASCII.GetBytes(host);
        // SNI extension: type(2) + extLen(2) + listLen(2) + nameType(1) + nameLen(2) + host
        var sniExt = new byte[9 + hostBytes.Length];
        sniExt[0] = 0x00; sniExt[1] = 0x00;
        var extDataLen = 5 + hostBytes.Length;
        sniExt[2] = (byte)(extDataLen >> 8); sniExt[3] = (byte)(extDataLen & 0xFF);
        var listLen = 3 + hostBytes.Length;
        sniExt[4] = (byte)(listLen >> 8); sniExt[5] = (byte)(listLen & 0xFF);
        sniExt[6] = 0x00;
        sniExt[7] = (byte)(hostBytes.Length >> 8); sniExt[8] = (byte)(hostBytes.Length & 0xFF);
        Buffer.BlockCopy(hostBytes, 0, sniExt, 9, hostBytes.Length);

        // ClientHello body: version(2) + random(32) + sessionIdLen(1) + cipherSuites(4) + compression(2) + extTotalLen(2) + sniExt
        using var body = new MemoryStream();
        body.Write([0x03, 0x03]);
        body.Write(new byte[32]);
        body.WriteByte(0x00);
        body.Write([0x00, 0x02, 0x13, 0x01]);
        body.Write([0x01, 0x00]);
        body.Write([(byte)(sniExt.Length >> 8), (byte)(sniExt.Length & 0xFF)]);
        body.Write(sniExt);
        var bodyBytes = body.ToArray();

        var handshakeLen = bodyBytes.Length;
        var recordLen = 4 + handshakeLen;
        var record = new byte[5 + recordLen];
        record[0] = 0x16;
        record[1] = 0x03;
        record[2] = 0x01;
        record[3] = (byte)(recordLen >> 8);
        record[4] = (byte)(recordLen & 0xFF);
        record[5] = 0x01;
        record[6] = (byte)(handshakeLen >> 16);
        record[7] = (byte)((handshakeLen >> 8) & 0xFF);
        record[8] = (byte)(handshakeLen & 0xFF);
        Buffer.BlockCopy(bodyBytes, 0, record, 9, bodyBytes.Length);
        return record;
    }

    internal static void ChatGptModeResolution()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var host = Path.Combine(dir.FullName, "ChatGPT.exe");
            File.WriteAllBytes(host, Array.Empty<byte>());

            var prompted = 0;
            // Without resources\skydive\Skydive.exe: never prompt, always Normal.
            var withoutSkydive = AppProxyLauncher.ResolveChatGptLaunchMode(
                "chatgpt",
                host,
                requestedMode: null,
                noPopup: false,
                () =>
                {
                    prompted++;
                    return ChatGptLaunchMode.Skydive;
                });
            if (withoutSkydive != ChatGptLaunchMode.Normal || prompted != 0)
                throw new Exception("ChatGPT without Skydive companion must not prompt");

            var threwMissing = false;
            try
            {
                AppProxyLauncher.ResolveChatGptLaunchMode("chatgpt", host, "skydive", false, () => ChatGptLaunchMode.Normal);
            }
            catch (InvalidOperationException)
            {
                threwMissing = true;
            }
            if (!threwMissing) throw new Exception("expected error for --mode skydive without companion");

            // Add resources\skydive\Skydive.exe companion.
            var skydiveDir = Directory.CreateDirectory(Path.Combine(dir.FullName, "resources", "skydive")).FullName;
            File.WriteAllBytes(Path.Combine(skydiveDir, "Skydive.exe"), Array.Empty<byte>());

            var askedSkydive = AppProxyLauncher.ResolveChatGptLaunchMode(
                "chatgpt",
                host,
                requestedMode: null,
                noPopup: false,
                () =>
                {
                    prompted++;
                    return ChatGptLaunchMode.Skydive;
                });
            if (askedSkydive != ChatGptLaunchMode.Skydive || prompted != 1)
                throw new Exception("expected prompt to return Skydive mode");

            var askedCancel = AppProxyLauncher.ResolveChatGptLaunchMode(
                "chatgpt",
                host,
                requestedMode: "ask",
                noPopup: false,
                () =>
                {
                    prompted++;
                    return ChatGptLaunchMode.Cancel;
                });
            if (askedCancel != ChatGptLaunchMode.Cancel || prompted != 2)
                throw new Exception("expected prompt cancel to propagate");

            var noPopupMode = AppProxyLauncher.ResolveChatGptLaunchMode(
                "chatgpt",
                host,
                requestedMode: null,
                noPopup: true,
                () =>
                {
                    prompted++;
                    return ChatGptLaunchMode.Skydive;
                });
            if (noPopupMode != ChatGptLaunchMode.Normal || prompted != 2)
                throw new Exception("--no-popup must bypass mode dialog and select Normal");

            var explicitNormal = AppProxyLauncher.ResolveChatGptLaunchMode(
                "chatgpt",
                host,
                requestedMode: "normal",
                noPopup: false,
                () =>
                {
                    prompted++;
                    return ChatGptLaunchMode.Skydive;
                });
            if (explicitNormal != ChatGptLaunchMode.Normal || prompted != 2)
                throw new Exception("--mode normal must bypass mode dialog");

            var explicitSkydive = AppProxyLauncher.ResolveChatGptLaunchMode(
                "chatgpt",
                host,
                requestedMode: "skydive",
                noPopup: true,
                () =>
                {
                    prompted++;
                    return ChatGptLaunchMode.Normal;
                });
            if (explicitSkydive != ChatGptLaunchMode.Skydive || prompted != 2)
                throw new Exception("--mode skydive must bypass mode dialog");

            var legacySkydiveApp = AppProxyLauncher.ResolveChatGptLaunchMode(
                "skydive",
                host,
                requestedMode: null,
                noPopup: false,
                () =>
                {
                    prompted++;
                    return ChatGptLaunchMode.Normal;
                });
            if (legacySkydiveApp != ChatGptLaunchMode.Skydive || prompted != 2)
                throw new Exception("legacy --app skydive must run Skydive mode directly");

            var otherApp = AppProxyLauncher.ResolveChatGptLaunchMode(
                "cursor",
                host,
                requestedMode: null,
                noPopup: false,
                () =>
                {
                    prompted++;
                    return ChatGptLaunchMode.Skydive;
                });
            if (otherApp != ChatGptLaunchMode.Normal || prompted != 2)
                throw new Exception("non-ChatGPT apps must never prompt");

            var threwInvalidMode = false;
            try
            {
                AppProxyLauncher.ResolveChatGptLaunchMode("chatgpt", host, "bogus", false, () => ChatGptLaunchMode.Normal);
            }
            catch (CommandLineException)
            {
                threwInvalidMode = true;
            }
            if (!threwInvalidMode) throw new Exception("expected CommandLineException for invalid --mode");

            if (TargetApplicationCatalog.FindInstalled().Any(a => a.Id.Equals("skydive", StringComparison.OrdinalIgnoreCase)))
                throw new Exception("FindInstalled should unify Skydive into ChatGPT-Proxy rather than exposing a duplicate entry");
        }
        finally
        {
            dir.Delete(true);
        }
    }

    private sealed class FakeInterceptionSession : IInterceptionSession
    {
        public bool Started { get; private set; }
        public bool Disposed { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Started = true;
            return Task.CompletedTask;
        }

        public void SetTargetProcess(int processId, string executablePath)
        {
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
