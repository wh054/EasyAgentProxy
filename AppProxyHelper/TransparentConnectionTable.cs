using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;

namespace AppProxyHelper;

internal static class IpProtocols
{
    public const byte Tcp = 6;
    public const byte Udp = 17;
}

internal readonly record struct PortProtocolKey(byte Protocol, ushort LocalPort);

internal readonly record struct TrackedConnectionKey(
    byte Protocol,
    ushort LocalPort,
    IPAddress? RemoteAddress,
    ushort RemotePort)
{
    public bool HasRemoteEndpoint => RemoteAddress is not null && RemotePort != 0;

    public static TrackedConnectionKey Exact(
        byte protocol,
        ushort localPort,
        IPAddress remoteAddress,
        ushort remotePort)
    {
        return new TrackedConnectionKey(protocol, localPort, remoteAddress, remotePort);
    }

    public static TrackedConnectionKey Wildcard(byte protocol, ushort localPort)
    {
        return new TrackedConnectionKey(protocol, localPort, null, 0);
    }

    public static TrackedConnectionKey From(OriginalConnection connection)
    {
        return Exact(
            connection.Protocol,
            connection.LocalPort,
            connection.RemoteAddress,
            connection.RemotePort);
    }
}

internal readonly record struct ClassificationEndpointKey(string Source, ulong EndpointId);

internal readonly record struct UdpLocalEndpointKey(IPAddress LocalAddress, ushort LocalPort);

internal sealed record OriginalConnection(
    byte Protocol,
    IPAddress LocalAddress,
    ushort LocalPort,
    IPAddress RemoteAddress,
    ushort RemotePort,
    uint IfIdx,
    uint SubIfIdx,
    DateTimeOffset StartedAt);

internal sealed class TransparentConnectionTable
{
    private static readonly TimeSpan TargetProcessCacheTtl = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ClosedUdpTrackingGrace = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ClosedTcpTeardownGrace = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<PortProtocolKey, OriginalConnection> _connections = new();
    private readonly ConcurrentDictionary<PortProtocolKey, (OriginalConnection Connection, DateTimeOffset ExpiresAt)> _recentlyReleasedTcpConnections = new();
    private readonly Dictionary<TrackedConnectionKey, int> _trackedConnectionCounts = new();
    private readonly Dictionary<TrackedConnectionKey, DateTimeOffset> _recentlyClosedUdpConnections = new();
    private readonly Dictionary<ClassificationEndpointKey, TrackedConnectionKey> _endpointToTrackedConnection = new();
    private readonly Dictionary<PortProtocolKey, int> _trackedIPv6PortCounts = new();
    private readonly Dictionary<ClassificationEndpointKey, PortProtocolKey> _endpointToTrackedIPv6Port = new();
    private readonly object _sync = new();
    private readonly AppLogger _logger;
    private readonly bool _trackChildProcesses;
    private readonly HashSet<string> _excludedChildProcessNames;
    private readonly HashSet<string> _targetProcessNames;
    private readonly string? _targetExecutablePathSuffix;
    private readonly Dictionary<uint, bool> _targetProcessCache = new();
    private readonly HashSet<uint> _loggedChildProcesses = new();
    private readonly HashSet<uint> _loggedExcludedChildProcesses = new();
    private readonly HashSet<uint> _loggedNamedTargetProcesses = new();
    private int? _targetProcessId;
    private string? _targetPath;
    private DateTimeOffset _targetProcessCacheExpiresAt;

    public TransparentConnectionTable(
        AppLogger logger,
        bool trackChildProcesses,
        IEnumerable<string> excludedChildProcessNames,
        IEnumerable<string> targetProcessNames,
        string? targetExecutablePathSuffix = null)
    {
        _logger = logger;
        _trackChildProcesses = trackChildProcesses;
        _excludedChildProcessNames = excludedChildProcessNames
            .Where(static name => !string.IsNullOrWhiteSpace(name))
            .Select(static name => name.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        _targetProcessNames = targetProcessNames
            .Where(static name => !string.IsNullOrWhiteSpace(name))
            .Select(static name => Path.GetFileName(name.Trim()))
            .Where(static name => !string.IsNullOrWhiteSpace(name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        _targetExecutablePathSuffix = string.IsNullOrWhiteSpace(targetExecutablePathSuffix)
            ? null
            : targetExecutablePathSuffix.Trim().Replace('/', '\\');
    }

    public void SetTargetProcess(int processId, string executablePath)
    {
        _targetProcessId = processId;
        _targetPath = executablePath;
        lock (_sync)
        {
            _targetProcessCache.Clear();
            _loggedChildProcesses.Clear();
            _loggedExcludedChildProcesses.Clear();
            _loggedNamedTargetProcesses.Clear();
            _targetProcessCacheExpiresAt = DateTimeOffset.MinValue;
        }

        var childText = _trackChildProcesses ? "启用" : "关闭";
        _logger.Info($"透明拦截目标进程: pid={processId}, path={executablePath}, 子进程跟踪={childText}");
    }

    public bool IsTracked(byte protocol, ushort localPort, IPAddress remoteAddress, ushort remotePort)
    {
        var exactKey = TrackedConnectionKey.Exact(protocol, localPort, remoteAddress, remotePort);
        var wildcardKey = TrackedConnectionKey.Wildcard(protocol, localPort);
        var reversedAddress = ReverseIPv4Address(remoteAddress);
        var reversedKey = reversedAddress is null
            ? exactKey
            : TrackedConnectionKey.Exact(protocol, localPort, reversedAddress, remotePort);
        lock (_sync)
        {
            PruneRecentlyClosedUdpConnectionsLocked();
            return _trackedConnectionCounts.ContainsKey(exactKey)
                || _trackedConnectionCounts.ContainsKey(reversedKey)
                || _trackedConnectionCounts.ContainsKey(wildcardKey)
                || _recentlyClosedUdpConnections.ContainsKey(exactKey)
                || _recentlyClosedUdpConnections.ContainsKey(reversedKey)
                || _recentlyClosedUdpConnections.ContainsKey(wildcardKey);
        }
    }

    public bool IsTrackedIPv6(byte protocol, ushort localPort)
    {
        lock (_sync)
        {
            return _trackedIPv6PortCounts.ContainsKey(new PortProtocolKey(protocol, localPort));
        }
    }

    public bool WaitForConnection(byte protocol, ushort localPort, int timeoutMs)
    {
        if (TryGetConnection(protocol, localPort, out _))
        {
            return true;
        }

        if (timeoutMs <= 0)
        {
            return false;
        }

        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
        lock (_sync)
        {
            while (!_connections.ContainsKey(new PortProtocolKey(protocol, localPort)))
            {
                var remaining = deadline - DateTimeOffset.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    return false;
                }

                Monitor.Wait(_sync, remaining);
            }
        }

        return true;
    }

    public OriginalConnection RegisterConnection(OriginalConnection connection)
    {
        var key = new PortProtocolKey(connection.Protocol, connection.LocalPort);
        _recentlyReleasedTcpConnections.TryRemove(key, out _);
        var created = false;
        var value = _connections.GetOrAdd(
            key,
            _ =>
            {
                created = true;
                return connection;
            });

        if (created)
        {
            _logger.Info(
                $"透明连接映射: {connection.LocalAddress}:{connection.LocalPort} -> " +
                $"{connection.RemoteAddress}:{connection.RemotePort}");
        }

        lock (_sync)
        {
            Monitor.PulseAll(_sync);
        }

        return value;
    }

    public bool TryGetConnection(byte protocol, ushort localPort, out OriginalConnection connection)
    {
        var key = new PortProtocolKey(protocol, localPort);
        if (_connections.TryGetValue(key, out connection!))
        {
            return true;
        }

        if (protocol == IpProtocols.Tcp
            && _recentlyReleasedTcpConnections.TryGetValue(key, out var released))
        {
            if (released.ExpiresAt > DateTimeOffset.UtcNow)
            {
                connection = released.Connection;
                return true;
            }

            _recentlyReleasedTcpConnections.TryRemove(key, out _);
        }

        connection = null!;
        return false;
    }

    public void ReleaseConnection(OriginalConnection connection)
    {
        var key = new PortProtocolKey(connection.Protocol, connection.LocalPort);
        if (connection.Protocol == IpProtocols.Tcp)
        {
            PruneExpiredTcpTeardownConnections();
            _recentlyReleasedTcpConnections[key] = (connection, DateTimeOffset.UtcNow.Add(ClosedTcpTeardownGrace));
        }

        _connections.TryRemove(key, out _);
        RemoveTrackedConnection(TrackedConnectionKey.From(connection));
        RemoveTrackedConnection(TrackedConnectionKey.Wildcard(connection.Protocol, connection.LocalPort));
    }

    private void PruneExpiredTcpTeardownConnections()
    {
        if (_recentlyReleasedTcpConnections.Count < 32)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        foreach (var pair in _recentlyReleasedTcpConnections)
        {
            if (pair.Value.ExpiresAt <= now)
            {
                _recentlyReleasedTcpConnections.TryRemove(pair.Key, out _);
            }
        }
    }

    public void HandleFlowEvent(WinDivertAddress address)
    {
        var flow = address.Data.Flow;
        if (address.IPv6)
        {
            HandleIPv6ClassificationEvent(
                address.Event,
                flow.EndpointId,
                flow.ProcessId,
                flow.Protocol,
                flow.LocalPort,
                flow.RemoteAddr0,
                flow.RemoteAddr1,
                flow.RemoteAddr2,
                flow.RemoteAddr3,
                "flow");
            return;
        }

        HandleClassificationEvent(
            address.Event,
            flow.EndpointId,
            flow.ProcessId,
            flow.Protocol,
            flow.LocalPort,
            GetIPv4Address(flow.RemoteAddr0, flow.RemoteAddr1, flow.RemoteAddr2, flow.RemoteAddr3),
            flow.RemotePort,
            "flow");
    }

    public void HandleSocketEvent(WinDivertAddress address)
    {
        var socket = address.Data.Socket;
        if (address.IPv6)
        {
            HandleIPv6ClassificationEvent(
                address.Event,
                socket.EndpointId,
                socket.ProcessId,
                socket.Protocol,
                socket.LocalPort,
                socket.RemoteAddr0,
                socket.RemoteAddr1,
                socket.RemoteAddr2,
                socket.RemoteAddr3,
                "socket");
            return;
        }

        HandleClassificationEvent(
            address.Event,
            socket.EndpointId,
            socket.ProcessId,
            socket.Protocol,
            socket.LocalPort,
            GetIPv4Address(socket.RemoteAddr0, socket.RemoteAddr1, socket.RemoteAddr2, socket.RemoteAddr3),
            socket.RemotePort,
            "socket");
    }

    private void HandleIPv6ClassificationEvent(
        WinDivertEvent eventType,
        ulong endpointId,
        uint processId,
        byte protocol,
        ushort localPort,
        uint remoteAddr0,
        uint remoteAddr1,
        uint remoteAddr2,
        uint remoteAddr3,
        string source)
    {
        if (protocol is not (IpProtocols.Tcp or IpProtocols.Udp) || localPort == 0)
        {
            return;
        }

        var endpointKey = new ClassificationEndpointKey(source, endpointId);
        if (eventType is WinDivertEvent.FlowDeleted or WinDivertEvent.SocketClose)
        {
            lock (_sync)
            {
                if (_endpointToTrackedIPv6Port.Remove(endpointKey, out var trackedKey)
                    && _trackedIPv6PortCounts.TryGetValue(trackedKey, out var count))
                {
                    if (count <= 1)
                    {
                        _trackedIPv6PortCounts.Remove(trackedKey);
                    }
                    else
                    {
                        _trackedIPv6PortCounts[trackedKey] = count - 1;
                    }
                }
            }

            return;
        }

        if (!IsTrackableOpenEvent(protocol, eventType))
        {
            return;
        }

        if (IsLoopbackIPv6Address(remoteAddr0, remoteAddr1, remoteAddr2, remoteAddr3))
        {
            return;
        }

        if (!IsTargetProcess(processId))
        {
            return;
        }

        var key = new PortProtocolKey(protocol, localPort);
        lock (_sync)
        {
            if (!_endpointToTrackedIPv6Port.ContainsKey(endpointKey))
            {
                _endpointToTrackedIPv6Port[endpointKey] = key;
                _trackedIPv6PortCounts.TryGetValue(key, out var count);
                _trackedIPv6PortCounts[key] = count + 1;
            }
        }
    }

    internal static bool IsLoopbackIPv6Address(uint part0, uint part1, uint part2, uint part3)
    {
        // WinDivert stores IPv6 addresses in host-byte-order 32-bit words (little-endian ::1 -> part0=1, others=0)
        // or big-endian words (part0..2=0, part3=1 or 0x01000000).
        var isLittleEndianLoopback = part0 == 1 && part1 == 0 && part2 == 0 && part3 == 0;
        var isBigEndianLoopback = part0 == 0 && part1 == 0 && part2 == 0 && (part3 == 1 || part3 == 0x01000000u);
        return isLittleEndianLoopback || isBigEndianLoopback;
    }

    private void HandleClassificationEvent(
        WinDivertEvent eventType,
        ulong endpointId,
        uint processId,
        byte protocol,
        ushort localPort,
        IPAddress? remoteAddress,
        ushort remotePort,
        string source)
    {
        if (protocol is not (IpProtocols.Tcp or IpProtocols.Udp))
        {
            return;
        }

        if (localPort == 0)
        {
            return;
        }

        if (eventType is WinDivertEvent.FlowDeleted or WinDivertEvent.SocketClose)
        {
            RemoveEndpoint(new ClassificationEndpointKey(source, endpointId), source);
            return;
        }

        if (!IsTrackableOpenEvent(protocol, eventType))
        {
            return;
        }

        if (!IsTargetProcess(processId))
        {
            return;
        }

        var key = remoteAddress is not null && remotePort != 0
            ? TrackedConnectionKey.Exact(protocol, localPort, remoteAddress, remotePort)
            : TrackedConnectionKey.Wildcard(protocol, localPort);
        lock (_sync)
        {
            var endpointKey = new ClassificationEndpointKey(source, endpointId);
            if (!_endpointToTrackedConnection.ContainsKey(endpointKey))
            {
                _endpointToTrackedConnection[endpointKey] = key;
                _trackedConnectionCounts.TryGetValue(key, out var count);
                _trackedConnectionCounts[key] = count + 1;
            }

            Monitor.PulseAll(_sync);
        }

        var protocolName = ProtocolName(protocol);
        var remoteText = remoteAddress is null || remotePort == 0
            ? "*"
            : $"{remoteAddress}:{remotePort}";
        _logger.Debug(
            $"已跟踪目标 {protocolName} {source} 事件: pid={processId}, endpoint={endpointId}, " +
            $"localPort={localPort}, remote={remoteText}, target={_targetPath}");
    }

    private void RemoveEndpoint(ClassificationEndpointKey endpointKey, string source)
    {
        TrackedConnectionKey key;
        lock (_sync)
        {
            if (!_endpointToTrackedConnection.Remove(endpointKey, out key))
            {
                return;
            }

            RemoveTrackedConnectionLocked(key);
            Monitor.PulseAll(_sync);
        }

        var remoteText = key.HasRemoteEndpoint
            ? $"{key.RemoteAddress}:{key.RemotePort}"
            : "*";
        _logger.Debug(
            $"已删除目标 {ProtocolName(key.Protocol)} {source} 映射: " +
            $"endpoint={endpointKey.EndpointId}, localPort={key.LocalPort}, remote={remoteText}");
    }

    private void RemoveTrackedConnection(TrackedConnectionKey key)
    {
        lock (_sync)
        {
            RemoveTrackedConnectionLocked(key);
            Monitor.PulseAll(_sync);
        }
    }

    private void RemoveTrackedConnectionLocked(TrackedConnectionKey key)
    {
        if (!_trackedConnectionCounts.TryGetValue(key, out var count))
        {
            return;
        }

        if (count <= 1)
        {
            _trackedConnectionCounts.Remove(key);
            RememberRecentlyClosedUdpConnectionLocked(key);
            return;
        }

        _trackedConnectionCounts[key] = count - 1;
    }

    private void RememberRecentlyClosedUdpConnectionLocked(TrackedConnectionKey key)
    {
        if (key.Protocol != IpProtocols.Udp)
        {
            return;
        }

        PruneRecentlyClosedUdpConnectionsLocked();
        _recentlyClosedUdpConnections[key] = DateTimeOffset.UtcNow.Add(ClosedUdpTrackingGrace);
    }

    private void PruneRecentlyClosedUdpConnectionsLocked()
    {
        if (_recentlyClosedUdpConnections.Count == 0)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        foreach (var pair in _recentlyClosedUdpConnections.ToArray())
        {
            if (pair.Value <= now)
            {
                _recentlyClosedUdpConnections.Remove(pair.Key);
            }
        }
    }

    private static bool IsTrackableOpenEvent(byte protocol, WinDivertEvent eventType)
    {
        if (eventType is WinDivertEvent.FlowEstablished or WinDivertEvent.SocketConnect)
        {
            return true;
        }

        return protocol == IpProtocols.Udp && eventType == WinDivertEvent.SocketBind;
    }

    private static IPAddress? GetIPv4Address(uint part0, uint part1, uint part2, uint part3)
    {
        if (part0 == 0 && part1 == 0 && part2 == 0 && part3 == 0)
        {
            return null;
        }

        if (part0 != 0 && part1 == 0 && part2 == 0 && part3 == 0)
        {
            return FromWinDivertIPv4Word(part0);
        }

        if (part0 == 0 && part1 == 0 && part3 != 0 && IsIPv4MappedMarker(part2))
        {
            return FromWinDivertIPv4Word(part3);
        }

        return part0 != 0 ? FromWinDivertIPv4Word(part0) : null;
    }

    private static IPAddress FromWinDivertIPv4Word(uint value)
    {
        return new IPAddress(BitConverter.GetBytes(value));
    }

    private static IPAddress? ReverseIPv4Address(IPAddress address)
    {
        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            return null;
        }

        var bytes = address.GetAddressBytes();
        Array.Reverse(bytes);
        return new IPAddress(bytes);
    }

    private static bool IsIPv4MappedMarker(uint value)
    {
        var bytes = BitConverter.GetBytes(value);
        return bytes is [0x00, 0x00, 0xFF, 0xFF]
            or [0xFF, 0xFF, 0x00, 0x00];
    }

    private static string ProtocolName(byte protocol)
    {
        return protocol switch
        {
            IpProtocols.Tcp => "TCP",
            IpProtocols.Udp => "UDP",
            _ => protocol.ToString()
        };
    }

    public bool IsTargetProcess(uint processId)
    {
        if (processId == 0 || processId == (uint)Environment.ProcessId)
        {
            return false;
        }

        if (_targetProcessId is { } targetProcessId && processId == (uint)targetProcessId)
        {
            return true;
        }

        lock (_sync)
        {
            var now = DateTimeOffset.UtcNow;
            if (now >= _targetProcessCacheExpiresAt)
            {
                _targetProcessCache.Clear();
                _targetProcessCacheExpiresAt = now.Add(TargetProcessCacheTtl);
            }

            if (_targetProcessCache.TryGetValue(processId, out var cached))
            {
                return cached;
            }
        }

        if (IsConfiguredTargetProcessName(processId, out var processName))
        {
            lock (_sync)
            {
                _targetProcessCache[processId] = true;
            }

            if (MarkNamedTargetProcessLogged(processId))
            {
                _logger.Info($"透明拦截目标进程名: pid={processId}, name={ToExecutableProcessName(processName)}");
            }

            return true;
        }

        if (!_trackChildProcesses)
        {
            lock (_sync)
            {
                _targetProcessCache[processId] = false;
            }

            return false;
        }

        var isChild = false;
        uint? rootProcessId = null;
        string? rootProcessName = null;

        if (_targetProcessId is { } rootTargetProcessId)
        {
            isChild = ProcessTreeSnapshot.IsDescendantOf(processId, (uint)rootTargetProcessId);
            if (isChild)
            {
                rootProcessId = (uint)rootTargetProcessId;
            }
        }

        if (!isChild
            && _targetProcessNames.Count > 0
            && ProcessTreeSnapshot.TryFindAncestorByProcessName(
                processId,
                _targetProcessNames,
                out var namedRootProcessId,
                out var namedRootProcessName))
        {
            isChild = true;
            rootProcessId = namedRootProcessId;
            rootProcessName = namedRootProcessName;
        }

        if (isChild && IsExcludedChildProcess(processId))
        {
            isChild = false;
        }

        lock (_sync)
        {
            _targetProcessCache[processId] = isChild;
        }

        if (isChild && MarkChildProcessLogged(processId))
        {
            var rootText = rootProcessId is null
                ? ""
                : $", rootPid={rootProcessId}";
            var rootNameText = string.IsNullOrWhiteSpace(rootProcessName)
                ? ""
                : $", rootName={ToExecutableProcessName(rootProcessName)}";
            _logger.Info($"透明拦截目标子进程: pid={processId}{rootText}{rootNameText}");
        }

        return isChild;
    }

    private bool IsConfiguredTargetProcessName(uint processId, out string processName)
    {
        processName = string.Empty;
        if (_targetProcessNames.Count == 0)
        {
            return false;
        }

        var candidate = ProcessTreeSnapshot.TryGetProcessName(processId);
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        processName = candidate;
        if (!ProcessNameMatches(_targetProcessNames, candidate))
        {
            return false;
        }

        if (_targetExecutablePathSuffix is not null)
        {
            var imagePath = ProcessTreeSnapshot.TryGetProcessImagePath(processId);
            if (!string.IsNullOrWhiteSpace(imagePath))
            {
                var normalized = imagePath.Replace('/', '\\');
                if (!normalized.EndsWith(_targetExecutablePathSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private bool IsExcludedChildProcess(uint processId)
    {
        if (_excludedChildProcessNames.Count == 0)
        {
            return false;
        }

        var processName = ProcessTreeSnapshot.TryGetProcessName(processId);
        if (string.IsNullOrWhiteSpace(processName))
        {
            return false;
        }

        var nameWithExtension = ToExecutableProcessName(processName);
        var excluded = ProcessNameMatches(_excludedChildProcessNames, processName);
        if (excluded && MarkExcludedChildProcessLogged(processId))
        {
            _logger.Info($"透明拦截已排除子进程: pid={processId}, name={nameWithExtension}");
        }

        return excluded;
    }

    private bool MarkChildProcessLogged(uint processId)
    {
        lock (_sync)
        {
            return _loggedChildProcesses.Add(processId);
        }
    }

    private bool MarkExcludedChildProcessLogged(uint processId)
    {
        lock (_sync)
        {
            return _loggedExcludedChildProcesses.Add(processId);
        }
    }

    private bool MarkNamedTargetProcessLogged(uint processId)
    {
        lock (_sync)
        {
            return _loggedNamedTargetProcesses.Add(processId);
        }
    }

    private static bool ProcessNameMatches(IReadOnlySet<string> processNames, string processName)
    {
        return processNames.Contains(processName)
            || processNames.Contains(ToExecutableProcessName(processName));
    }

    private static string ToExecutableProcessName(string processName)
    {
        return processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? processName
            : $"{processName}.exe";
    }
}

internal static class ProcessTreeSnapshot
{
    private const uint Th32CsSnapProcess = 0x00000002;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private static readonly IntPtr InvalidHandleValue = new(-1);

    public static bool IsDescendantOf(uint processId, uint ancestorProcessId)
    {
        if (processId == ancestorProcessId)
        {
            return true;
        }

        var parents = GetParentProcessMap();
        var seen = new HashSet<uint>();
        var current = processId;

        for (var depth = 0; depth < 64; depth++)
        {
            if (!parents.TryGetValue(current, out var parentProcessId) || parentProcessId == 0)
            {
                return false;
            }

            if (parentProcessId == ancestorProcessId)
            {
                return true;
            }

            if (!seen.Add(parentProcessId))
            {
                return false;
            }

            current = parentProcessId;
        }

        return false;
    }

    public static bool TryFindAncestorByProcessName(
        uint processId,
        IReadOnlySet<string> processNames,
        out uint ancestorProcessId,
        out string processName)
    {
        ancestorProcessId = 0;
        processName = string.Empty;
        if (processNames.Count == 0)
        {
            return false;
        }

        var parents = GetParentProcessMap();
        var seen = new HashSet<uint>();
        var current = processId;

        for (var depth = 0; depth < 64; depth++)
        {
            if (!parents.TryGetValue(current, out var parentProcessId) || parentProcessId == 0)
            {
                return false;
            }

            if (!seen.Add(parentProcessId))
            {
                return false;
            }

            var candidateName = TryGetProcessName(parentProcessId);
            if (!string.IsNullOrWhiteSpace(candidateName)
                && ProcessNameMatches(processNames, candidateName))
            {
                ancestorProcessId = parentProcessId;
                processName = candidateName;
                return true;
            }

            current = parentProcessId;
        }

        return false;
    }

    public static string? TryGetProcessName(uint processId)
    {
        if (processId > int.MaxValue)
        {
            return null;
        }

        try
        {
            using var process = Process.GetProcessById((int)processId);
            return process.ProcessName;
        }
        catch
        {
            return null;
        }
    }

    public static string? TryGetProcessImagePath(uint processId)
    {
        if (processId > int.MaxValue || !OperatingSystem.IsWindows())
        {
            return null;
        }

        var handle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (handle == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var buffer = new char[1024];
            var size = (uint)buffer.Length;
            return QueryFullProcessImageNameW(handle, 0, buffer, ref size) && size > 0
                ? new string(buffer, 0, (int)size)
                : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static bool ProcessNameMatches(IReadOnlySet<string> processNames, string processName)
    {
        var nameWithExtension = processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? processName
            : $"{processName}.exe";
        return processNames.Contains(processName) || processNames.Contains(nameWithExtension);
    }

    private static Dictionary<uint, uint> GetParentProcessMap()
    {
        var snapshot = CreateToolhelp32Snapshot(Th32CsSnapProcess, 0);
        if (snapshot == InvalidHandleValue)
        {
            return new Dictionary<uint, uint>();
        }

        try
        {
            var entry = new ProcessEntry32
            {
                Size = (uint)Marshal.SizeOf<ProcessEntry32>(),
                ExeFile = string.Empty
            };

            var parents = new Dictionary<uint, uint>();
            if (!Process32First(snapshot, ref entry))
            {
                return parents;
            }

            do
            {
                parents[entry.ProcessId] = entry.ParentProcessId;
            }
            while (Process32Next(snapshot, ref entry));

            return parents;
        }
        finally
        {
            CloseHandle(snapshot);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(
        uint desiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandle,
        uint processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(
        IntPtr process,
        uint flags,
        [Out] char[] exeName,
        ref uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct ProcessEntry32
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public IntPtr DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriorityClassBase;
        public uint Flags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string ExeFile;
    }
}
