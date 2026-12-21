using System.Diagnostics;
using System.Drawing;
using System.IO.Compression;
using System.IO.Pipes;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;

namespace AppProxyHelper;

internal sealed record SkydiveInterceptRequest(
    string ProxyUri,
    string DriverPath,
    string LogDirectory);

internal static class SkydiveSession
{
    private const string PipePrefix = "EasyProxy.Skydive.Intercept.";
    private const string SkydiveExecutableSuffix = @"resources\skydive\Skydive.exe";
    private const string WinDivertX64DllSha256 = "C1E060EE19444A259B2162F8AF0F3FE8C4428A1C6F694DCE20DE194AC8D7D9A2";
    private const string WinDivertX64SysSha256 = "8DA085332782708D8767BCACE5327A6EC7283C17CFB85E40B03CD2323A90DDC2";
    private const string WinDivertX86DllSha256 = "A321649090C21AAA7529CE5D019D242B1D5F2A2AFF04BC3224DB409641604A83";
    private const string WinDivertX86SysSha256 = "2F43F4251BE4D72DD56C91BF6CCE475D379EB9BA6C4DDA2BE3022EA633D5E807";

    private static readonly string[] WinDivertDownloadUrls =
    {
        "https://reqrypt.org/download/WinDivert-2.2.2-A.zip",
        "https://github.com/basil00/Divert/releases/download/v2.2.2/WinDivert-2.2.2-A.zip"
    };

    private static readonly string[] CheckHosts =
    {
        "chatgpt.com",
        "ab.chatgpt.com"
    };

    private static readonly IPAddress[] UdpDnsProbeServers =
    {
        IPAddress.Parse("1.1.1.1"),
        IPAddress.Parse("8.8.8.8")
    };

    private static string StopName => @"Local\EasyProxy.Skydive." + WindowsIdentity.GetCurrent().User!.Value;

    internal static async Task<int> RunCliAsync(string[] args)
    {
        if (args.Length == 0)
        {
            throw new CommandLineException("EasyProxy skydive start|check [--proxy URI] [--config PATH] [--tray] | status | stop");
        }

        var subcommand = args[0].ToLowerInvariant();
        if (subcommand == "intercept")
        {
            if (args.Length == 2 && Guid.TryParseExact(args[1], "N", out _))
            {
                return await RunElevatedInterceptAsync(args[1]);
            }

            throw new CommandLineException("EasyProxy skydive intercept <id>");
        }

        if (subcommand == "stop")
        {
            if (args.Length != 1)
            {
                throw new CommandLineException("EasyProxy skydive stop");
            }

            await StopAsync();
            Console.WriteLine("Skydive 透明代理会话已停止。");
            return 0;
        }

        string? explicitProxy = null;
        string? explicitConfig = null;
        var showTray = false;
        var noPopup = false;

        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--proxy":
                    explicitProxy = RequireOptionValue(args, ref i, "--proxy");
                    break;
                case "--config":
                    explicitConfig = RequireOptionValue(args, ref i, "--config");
                    break;
                case "--tray":
                    showTray = true;
                    break;
                case "--no-popup":
                    noPopup = true;
                    break;
                default:
                    throw new CommandLineException($"未知参数: {args[i]}。用法: EasyProxy skydive start|check [--proxy URI] [--config PATH] [--tray] | status | stop");
            }
        }

        if (subcommand == "status")
        {
            Console.WriteLine(GetStatusSummary(explicitProxy, explicitConfig));
            return 0;
        }

        if (subcommand is not ("start" or "check"))
        {
            throw new CommandLineException("EasyProxy skydive start|check [--proxy URI] [--config PATH] [--tray] | status | stop");
        }

        var (uri, _) = LauncherProfileStore.ResolveProxyConfig(explicitProxy, explicitConfig);
        using var logger = AppLogger.CreateForLaunch(GetLogDirectory());
        try
        {
            if (subcommand == "check")
            {
                return await CheckAsync(uri, logger);
            }

            return await RunAsync(uri, logger, null, showTray: showTray, showPopup: showTray && !noPopup);
        }
        catch (Exception ex)
        {
            logger.Error("Skydive 代理操作失败。", ex);
            if (showTray && !noPopup && OperatingSystem.IsWindows())
            {
                TryShowMessageBox(ex.Message, "启动 Skydive 透明代理失败", MessageBoxIcon.Error);
            }

            throw;
        }
    }

    private static string RequireOptionValue(string[] args, ref int index, string name)
    {
        if (index + 1 >= args.Length || string.IsNullOrWhiteSpace(args[index + 1]))
        {
            throw new CommandLineException($"{name} 缺少参数值。");
        }

        index++;
        return args[index];
    }

    internal static bool IsActive()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        if (!EventWaitHandle.TryOpenExisting(StopName, out var stop))
        {
            return false;
        }

        using (stop)
        {
            return !stop.WaitOne(0);
        }
    }

    internal static string GetStatusSummary(string? explicitProxyUri = null, string? explicitConfigPath = null)
    {
        var active = IsActive();
        var (proxyUri, _) = LauncherProfileStore.ResolveProxyConfig(explicitProxyUri, explicitConfigPath);
        var proxy = ProxyEndpoint.Parse(proxyUri);
        var driverPath = WinDivertInterceptionSession.ResolveWinDivertDriverPath("WinDivert.dll", AppContext.BaseDirectory);
        var udpText = proxy.IsSocks
            ? "启用（SOCKS5 UDP ASSOCIATE，覆盖 WebRTC）"
            : "未启用（当前为 HTTP 代理，仅转发 TCP；建议改用 socks5://）";
        var driverText = driverPath ?? $"未缓存（首次启动将按需下载至 {WinDivertInterceptionSession.GetUserWinDivertCacheDirectory()}）";
        return
            $"Skydive 透明代理: {(active ? "运行中" : "未运行")}\n" +
            $"代理范围: 仅 Skydive.exe（不修改系统 Hosts，不影响其他应用）\n" +
            $"当前上游: {UriFormatter.Sanitize(proxyUri)}\n" +
            $"UDP/WebRTC 转发: {udpText}\n" +
            $"WinDivert 驱动: {driverText}\n" +
            $"日志目录: {GetLogDirectory()}";
    }

    internal static async Task<int> CheckAsync(string proxyUri, AppLogger log, CancellationToken cancellationToken = default)
    {
        var proxy = ProxyEndpoint.Parse(proxyUri);
        log.Info($"开始诊断 Skydive 代理: upstream={UriFormatter.Sanitize(proxyUri)}");

        var driverPath = WinDivertInterceptionSession.ResolveWinDivertDriverPath("WinDivert.dll", AppContext.BaseDirectory);
        if (driverPath is not null)
        {
            log.Info($"WinDivert 驱动就绪: {driverPath}");
        }
        else
        {
            log.Warn($"本机尚未缓存 WinDivert 驱动；首次启动 Skydive 代理时将自动下载到 {WinDivertInterceptionSession.GetUserWinDivertCacheDirectory()}。");
        }

        var failed = false;
        const int attemptsPerHost = 3;
        foreach (var host in CheckHosts)
        {
            var successes = 0;
            for (var attempt = 1; attempt <= attemptsPerHost; attempt++)
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    var (protocol, httpCode) = await ProbeTlsEndpointAsync(proxy, host, 443, cancellationToken);
                    sw.Stop();
                    successes++;
                    log.Info($"Skydive TLS 探测 [{attempt}/{attemptsPerHost}] {host}:443 通过 ({protocol}, HTTP {httpCode}, {sw.ElapsedMilliseconds}ms)。");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    sw.Stop();
                    log.Warn($"Skydive TLS 探测 [{attempt}/{attemptsPerHost}] {host}:443 失败 ({sw.ElapsedMilliseconds}ms, {ex.GetType().Name}): {ex.Message}");
                }
            }

            if (successes == 0)
            {
                failed = true;
            }
            else if (successes < attemptsPerHost)
            {
                log.Warn($"上游代理访问 {host} 仅 {successes}/{attemptsPerHost} 次成功，可能存在失效节点轮询或链路不稳定；EasyProxy 将自动对 TLS 首包做重试，但建议检查代理节点。");
            }
        }

        if (proxy.IsSocks)
        {
            var udpOk = await ProbeSocks5UdpAsync(proxy, log, cancellationToken);
            if (!udpOk)
            {
                failed = true;
                log.Warn("上游 SOCKS5 UDP ASSOCIATE 不可用；Skydive 语音与实时视频依赖 WebRTC UDP，请检查代理软件是否启用了 UDP 转发。");
            }
        }
        else
        {
            log.Warn("当前上游是 HTTP 代理，无法转发 WebRTC UDP；仅可代理 Skydive 的 TCP/HTTPS。如需完整支持语音与实时操控，请改用支持 UDP 的 socks5:// 地址。");
        }

        log.Info(failed ? "Skydive 代理诊断完成: 存在失败项。" : "Skydive 代理诊断完成: 通过。");
        return failed ? 3 : 0;
    }

    internal static async Task<int> RunAsync(
        string proxyUri,
        AppLogger log,
        Func<Task<int>>? launch,
        bool showTray = false,
        bool showPopup = false,
        bool keepAliveWithChatGpt = false)
    {
        var proxy = ProxyEndpoint.Parse(proxyUri);
        if (!proxy.IsSocks)
        {
            log.Warn("当前 Skydive 上游不是 SOCKS5 代理，仅转发 TCP（WebRTC UDP 语音/视频流需要 socks5:// 代理）。");
        }

        var readyName = StopName + "." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(proxyUri)));
        var stop = new EventWaitHandle(false, EventResetMode.ManualReset, StopName, out var owner);
        if (!owner)
        {
            if (!stop.WaitOne(0) && EventWaitHandle.TryOpenExisting(readyName, out var existing))
            {
                existing.Dispose();
                stop.Dispose();
                log.Info("检测到同上游 Skydive 透明代理已在运行，直接复用当前会话。");
                if (launch is null && showPopup && OperatingSystem.IsWindows())
                {
                    TryShowMessageBox(
                        "Skydive 透明代理已在运行中（仅 Skydive.exe），可直接从 ChatGPT 侧边栏点击“打开 Skydive”。\n\n如需停止，请右键系统托盘中的 Skydive 图标，或运行 EasyProxy skydive stop。",
                        "EasyProxy - Skydive",
                        MessageBoxIcon.Information);
                }

                return launch is null ? 0 : await launch();
            }

            // Upstream changed or old session is stopping: cleanly stop the previous session once and re-acquire.
            log.Info("检测到已有不同上游或正在退出的 Skydive 透明代理会话，正在切换为新配置...");
            stop.Dispose();
            await StopAsync();
            stop = new EventWaitHandle(false, EventResetMode.ManualReset, StopName, out owner);
            if (!owner)
            {
                stop.Dispose();
                throw new InvalidOperationException("Skydive 代理正在切换中，请稍后重试或运行 EasyProxy skydive stop。");
            }
        }

        using var ownedStop = stop;

        var driverPath = await EnsureWinDivertDriverAsync(proxyUri, log, CancellationToken.None);
        var logDirectory = GetLogDirectory();
        var id = Guid.NewGuid().ToString("N");
        using var pipe = SteamProxyProcessController.CreateUserPipe(PipePrefix + id);
        using var worker = StartHelper(id);
        using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using var reader = new StreamReader(pipe, Encoding.UTF8, false, 1024, leaveOpen: true);
        SkydiveTrayHost? trayHost = null;

        try
        {
            await pipe.WaitForConnectionAsync(startup.Token);
            var requestJson = JsonSerializer.Serialize(new SkydiveInterceptRequest(proxyUri, driverPath, logDirectory));
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(requestJson + "\n"), startup.Token);
            await pipe.FlushAsync(startup.Token);

            var response = await reader.ReadLineAsync(startup.Token);
            if (!string.Equals(response, "ready", StringComparison.Ordinal))
            {
                throw new IOException(response ?? "Skydive WinDivert 拦截助手未就绪。");
            }

            var udpMode = proxy.IsSocks ? "TCP + SOCKS5 UDP" : "仅 TCP";
            log.Info($"Skydive 窄作用域透明代理就绪（仅 Skydive.exe，{udpMode}，不修改 Hosts）。");
            using var ready = new EventWaitHandle(true, EventResetMode.ManualReset, readyName);

            if (showTray && OperatingSystem.IsWindows())
            {
                trayHost = SkydiveTrayHost.Start(proxyUri, udpMode, logDirectory, () => ownedStop.Set(), keepAliveWithChatGpt);
            }

            if (launch is not null)
            {
                var result = await launch();
                if (result != 0)
                {
                    return result;
                }
            }

            var deadline = Environment.TickCount64 + 60000;
            while (!ownedStop.WaitOne(0))
            {
                if (worker.HasExited)
                {
                    throw new IOException("Skydive WinDivert 拦截助手已异常退出。");
                }

                if (launch is not null)
                {
                    var targetAlive = keepAliveWithChatGpt
                        ? IsSkydiveRunning() || ChatGptUpdateRestartWatcher.HasRunningDesktopProcess()
                        : IsSkydiveRunning();
                    if (targetAlive)
                    {
                        deadline = Environment.TickCount64 + (keepAliveWithChatGpt ? 35000 : 10000);
                    }
                    else if (Environment.TickCount64 > deadline)
                    {
                        break;
                    }
                }

                await Task.Delay(500);
            }

            return 0;
        }
        finally
        {
            ownedStop.Set();
            trayHost?.Dispose();
            // Closing the pipe sends EOF to the elevated worker so it disposes WinDivert even on crash.
            pipe.Dispose();
            try
            {
                await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
            }
            catch (TimeoutException)
            {
                log.Warn("等待 Skydive 拦截助手退出超时，尝试终止残留进程。");
                try { worker.Kill(entireProcessTree: true); } catch { }
            }

            log.Info("Skydive 透明代理会话已结束。");
        }
    }

    internal static async Task StopAsync()
    {
        if (EventWaitHandle.TryOpenExisting(StopName, out var stop))
        {
            using (stop)
            {
                stop.Set();
            }

            for (var i = 0; i < 100; i++)
            {
                await Task.Delay(100);
                if (!EventWaitHandle.TryOpenExisting(StopName, out var active))
                {
                    break;
                }

                active.Dispose();
            }
        }
    }

    internal static void StartDetachedManualSession(string? explicitProxyUri = null)
    {
        var (path, assembly) = ProxyLauncherScriptGenerator.ResolveLauncherHelperCommand();
        var info = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = AppContext.BaseDirectory
        };
        if (assembly is not null)
        {
            info.ArgumentList.Add(assembly);
        }

        info.ArgumentList.Add("skydive");
        info.ArgumentList.Add("start");
        info.ArgumentList.Add("--tray");
        if (!string.IsNullOrWhiteSpace(explicitProxyUri))
        {
            info.ArgumentList.Add("--proxy");
            info.ArgumentList.Add(explicitProxyUri);
        }

        Process.Start(info);
    }

    private static void TryShowMessageBox(string message, string title, MessageBoxIcon icon)
    {
        try
        {
            var thread = new Thread(() =>
            {
                Application.EnableVisualStyles();
                MessageBox.Show(message, title, MessageBoxButtons.OK, icon);
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
        }
        catch
        {
        }
    }

    private sealed class SkydiveTrayHost : IDisposable
    {
        private readonly Thread _thread;
        private readonly ManualResetEventSlim _ready = new(false);
        private ApplicationContext? _context;
        private SynchronizationContext? _uiSyncContext;
        private bool _disposed;

        private SkydiveTrayHost(string proxyUri, string udpMode, string logDirectory, Action onStop, bool autoStopWithChatGpt)
        {
            _thread = new Thread(() => RunLoop(proxyUri, udpMode, logDirectory, onStop, autoStopWithChatGpt))
            {
                IsBackground = true,
                Name = "SkydiveTrayHost"
            };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            _ready.Wait(TimeSpan.FromSeconds(3));
        }

        public static SkydiveTrayHost Start(
            string proxyUri,
            string udpMode,
            string logDirectory,
            Action onStop,
            bool autoStopWithChatGpt = false)
        {
            return new SkydiveTrayHost(proxyUri, udpMode, logDirectory, onStop, autoStopWithChatGpt);
        }

        private void RunLoop(string proxyUri, string udpMode, string logDirectory, Action onStop, bool autoStopWithChatGpt)
        {
            try
            {
                Application.EnableVisualStyles();
                using var icon = LoadTrayIcon();
                using var menu = new ContextMenuStrip();
                menu.Items.Add("查看代理状态", null, (_, _) =>
                    MessageBox.Show(GetStatusSummary(proxyUri), "EasyProxy - Skydive 状态", MessageBoxButtons.OK, MessageBoxIcon.Information));
                menu.Items.Add("打开日志目录", null, (_, _) =>
                {
                    try
                    {
                        Directory.CreateDirectory(logDirectory);
                        Process.Start(new ProcessStartInfo(logDirectory) { UseShellExecute = true });
                    }
                    catch
                    {
                    }
                });
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add("停止 Skydive 代理", null, (_, _) => onStop());

                using var notifyIcon = new NotifyIcon
                {
                    Icon = icon,
                    Visible = true,
                    Text = "EasyProxy - Skydive 透明代理运行中",
                    ContextMenuStrip = menu
                };
                notifyIcon.DoubleClick += (_, _) =>
                    MessageBox.Show(GetStatusSummary(proxyUri), "EasyProxy - Skydive 状态", MessageBoxButtons.OK, MessageBoxIcon.Information);

                using var context = new ApplicationContext();
                _uiSyncContext = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
                _context = context;
                _ready.Set();

                var tipBody = autoStopWithChatGpt
                    ? $"仅拦截 Skydive.exe（{udpMode}，不改 Hosts）。ChatGPT 与 Skydive 退出后将自动停止，也可右键托盘图标手动停止。"
                    : $"仅拦截 Skydive.exe（{udpMode}，不改 Hosts）。现在可从 ChatGPT 侧边栏打开 Skydive；右键托盘图标可停止。";
                notifyIcon.ShowBalloonTip(
                    4000,
                    "Skydive 透明代理已就绪",
                    tipBody,
                    ToolTipIcon.Info);

                Application.Run(context);
                notifyIcon.Visible = false;
            }
            catch
            {
                _ready.Set();
            }
        }

        private static Icon LoadTrayIcon()
        {
            var iconsDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "EasyProxy",
                "Icons");
            foreach (var fileName in new[] { "skydive.ico", "chatgpt.ico" })
            {
                try
                {
                    var cachedIcon = Path.Combine(iconsDir, fileName);
                    if (File.Exists(cachedIcon))
                    {
                        return new Icon(cachedIcon);
                    }
                }
                catch
                {
                }
            }

            return (Icon)SystemIcons.Shield.Clone();
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                var context = _context;
                if (context is not null)
                {
                    if (_uiSyncContext is not null)
                    {
                        _uiSyncContext.Post(static state => ((ApplicationContext)state!).ExitThread(), context);
                    }
                    else
                    {
                        context.ExitThread();
                    }
                }

                if (_thread.IsAlive)
                {
                    _thread.Join(TimeSpan.FromSeconds(2));
                }
            }
            catch
            {
            }
            finally
            {
                _ready.Dispose();
            }
        }
    }

    internal static LoadedConfig BuildInterceptionConfig(SkydiveInterceptRequest request)
    {
        var proxy = ProxyEndpoint.Parse(request.ProxyUri);
        var config = new AppProxyConfig
        {
            Mode = "Transparent",
            ProxyUri = request.ProxyUri,
            TargetProcessNames = new[] { "Skydive.exe" },
            LogDirectory = request.LogDirectory,
            Transparent = new TransparentInterceptionConfig
            {
                Provider = "WinDivert",
                DriverPath = request.DriverPath,
                RedirectListenAddress = "0.0.0.0",
                RedirectListenPort = 0,
                CaptureUdp = proxy.IsSocks,
                BlockQuicUdp443 = false,
                BlockTargetIPv6 = true,
                EnableDomainSniffing = true,
                TlsHandshakeRetryCount = 2,
                UdpIdleTimeoutMs = 60000,
                TrackChildProcesses = false,
                TargetExecutablePathSuffix = SkydiveExecutableSuffix
            }
        };

        return new LoadedConfig(config, Path.Combine(AppContext.BaseDirectory, "skydive-intercept.runtime.json"));
    }

    private static async Task<int> RunElevatedInterceptAsync(string id)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
        {
            throw new UnauthorizedAccessException("启动 Skydive WinDivert 透明代理需要管理员权限。");
        }

        using var pipe = new NamedPipeClientStream(
            ".",
            PipePrefix + id,
            PipeDirection.InOut,
            PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification);
        await pipe.ConnectAsync(15000);
        if (!Equals(pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)), identity.User))
        {
            throw new UnauthorizedAccessException("Skydive 控制管道用户不匹配。");
        }

        return await HoldInterceptionAsync(
            pipe,
            static (request, logger) => new WinDivertInterceptionSession(BuildInterceptionConfig(request), logger));
    }

    internal static async Task<int> HoldInterceptionAsync(
        Stream pipe,
        Func<SkydiveInterceptRequest, AppLogger, IInterceptionSession> sessionFactory)
    {
        using var reader = new StreamReader(pipe, Encoding.UTF8, false, 1024, leaveOpen: true);
        var requestLine = await reader.ReadLineAsync();
        if (string.IsNullOrWhiteSpace(requestLine))
        {
            return 1;
        }

        SkydiveInterceptRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<SkydiveInterceptRequest>(requestLine);
        }
        catch (JsonException ex)
        {
            await WriteLineAsync(pipe, $"无效的 Skydive 拦截配置: {ex.Message}");
            return 1;
        }

        if (request is null || string.IsNullOrWhiteSpace(request.ProxyUri))
        {
            await WriteLineAsync(pipe, "Skydive 拦截配置缺少代理地址。");
            return 1;
        }

        var logDirectory = string.IsNullOrWhiteSpace(request.LogDirectory) ? GetLogDirectory() : request.LogDirectory;
        using var logger = AppLogger.CreateForLaunch(logDirectory);
        IInterceptionSession? session = null;
        var started = false;
        try
        {
            session = sessionFactory(request, logger);
            await session.StartAsync(CancellationToken.None);
            started = true;
            await WriteLineAsync(pipe, "ready");

            var drain = new byte[16];
            try
            {
                while (await pipe.ReadAsync(drain) > 0)
                {
                }
            }
            catch (IOException)
            {
                // Launcher closed the pipe lease.
            }

            return 0;
        }
        catch (Exception ex) when (!started)
        {
            logger.Error("启动 Skydive 透明拦截失败。", ex);
            await WriteLineAsync(pipe, ex.Message);
            return 1;
        }
        finally
        {
            if (session is not null)
            {
                await session.DisposeAsync();
            }
        }
    }

    internal static async Task<string> EnsureWinDivertDriverAsync(
        string proxyUri,
        AppLogger log,
        CancellationToken cancellationToken)
    {
        var existing = WinDivertInterceptionSession.ResolveWinDivertDriverPath("WinDivert.dll", AppContext.BaseDirectory);
        if (existing is not null)
        {
            return existing;
        }

        var arch = Environment.Is64BitProcess ? "x64" : "x86";
        var sysFileName = Environment.Is64BitProcess ? "WinDivert64.sys" : "WinDivert32.sys";
        var expectedDllHash = Environment.Is64BitProcess ? WinDivertX64DllSha256 : WinDivertX86DllSha256;
        var expectedSysHash = Environment.Is64BitProcess ? WinDivertX64SysSha256 : WinDivertX86SysSha256;
        var targetDir = WinDivertInterceptionSession.GetUserWinDivertCacheDirectory();
        Directory.CreateDirectory(targetDir);

        var tempZip = Path.Combine(targetDir, $"WinDivert-2.2.2-A.{Guid.NewGuid():N}.zip");
        var tempExtract = Path.Combine(targetDir, $"extract-{Guid.NewGuid():N}");

        try
        {
            log.Info($"未检测到本机 WinDivert 驱动，正在按需下载 WinDivert 2.2.2 ({arch}) 至 {targetDir}...");
            await DownloadWinDivertZipAsync(proxyUri, tempZip, log, cancellationToken);

            ZipFile.ExtractToDirectory(tempZip, tempExtract, overwriteFiles: true);
            var sourceDir = Path.Combine(tempExtract, "WinDivert-2.2.2-A", arch);
            var sourceDll = Path.Combine(sourceDir, "WinDivert.dll");
            var sourceSys = Path.Combine(sourceDir, sysFileName);
            if (!File.Exists(sourceDll) || !File.Exists(sourceSys))
            {
                throw new FileNotFoundException($"下载的 WinDivert 压缩包中缺少 {arch}\\WinDivert.dll 或 {sysFileName}。");
            }

            VerifyFileSha256(sourceDll, expectedDllHash, "WinDivert.dll");
            VerifyFileSha256(sourceSys, expectedSysHash, sysFileName);

            var destDll = Path.Combine(targetDir, "WinDivert.dll");
            var destSys = Path.Combine(targetDir, sysFileName);
            File.Copy(sourceDll, destDll, overwrite: true);
            File.Copy(sourceSys, destSys, overwrite: true);

            log.Info($"WinDivert 驱动下载并校验通过: {destDll}");
            return destDll;
        }
        finally
        {
            TryDeleteFile(tempZip);
            TryDeleteDirectory(tempExtract);
        }
    }

    private static async Task DownloadWinDivertZipAsync(
        string proxyUri,
        string outputPath,
        AppLogger log,
        CancellationToken cancellationToken)
    {
        Exception? lastError = null;
        var proxyAttempts = new string?[] { proxyUri, null };
        foreach (var candidateProxy in proxyAttempts)
        {
            using var handler = new HttpClientHandler
            {
                UseProxy = candidateProxy is not null,
                Proxy = candidateProxy is not null ? new WebProxy(candidateProxy) : null
            };
            using var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(45)
            };

            foreach (var url in WinDivertDownloadUrls)
            {
                try
                {
                    log.Info($"下载 WinDivert: {url} ({(candidateProxy is not null ? "via proxy" : "direct")})");
                    using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                    response.EnsureSuccessStatusCode();
                    await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
                    await using var dest = File.Create(outputPath);
                    await source.CopyToAsync(dest, cancellationToken);
                    return;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    lastError = ex;
                    log.Warn($"下载 WinDivert 失败 ({url}): {ex.Message}");
                }
            }
        }

        throw new IOException(
            $"无法自动下载 WinDivert 驱动。请手动将 WinDivert.dll 与 WinDivert64.sys 放入 {WinDivertInterceptionSession.GetUserWinDivertCacheDirectory()}。",
            lastError);
    }

    internal static void VerifyFileSha256(string filePath, string expectedHex, string displayName)
    {
        using var stream = File.OpenRead(filePath);
        var actualHex = Convert.ToHexString(SHA256.HashData(stream));
        if (!actualHex.Equals(expectedHex, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"{displayName} SHA-256 校验失败: expected={expectedHex}, actual={actualHex}。");
        }
    }

    private static async Task<(string Protocol, int HttpCode)> ProbeTlsEndpointAsync(
        ProxyEndpoint proxy,
        string host,
        int port,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;

        using var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync(proxy.Host.Trim('[', ']'), proxy.Port, ct);
        Stream transport = client.GetStream();

        SslStream? proxyTls = null;
        try
        {
            if (proxy.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            {
                proxyTls = new SslStream(transport, leaveInnerStreamOpen: true);
                await proxyTls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = proxy.Host }, ct);
                transport = proxyTls;
            }

            if (proxy.IsSocks)
            {
                await ProxyDiagnostics.NegotiateSocks5Async(transport, proxy, ct);
                await ProxyDiagnostics.ConnectSocks5Async(transport, host, port, ct);
            }
            else
            {
                await ProxyDiagnostics.ConnectHttpAsync(transport, proxy, $"{host}:{port}", ct);
            }

            using var tls = new SslStream(transport, leaveInnerStreamOpen: true);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, ct);
            await tls.WriteAsync(Encoding.ASCII.GetBytes($"HEAD / HTTP/1.1\r\nHost: {host}\r\nConnection: close\r\n\r\n"), ct);
            using var reader = new StreamReader(tls, Encoding.ASCII, false, 1024, leaveOpen: true);
            var statusLine = await reader.ReadLineAsync(ct);
            var parts = statusLine?.Split(' ');
            if (parts is not [("HTTP/1.0" or "HTTP/1.1"), var codeText, ..] || !int.TryParse(codeText, out var httpCode))
            {
                throw new IOException("未收到有效的 HTTP 响应。");
            }

            return (tls.SslProtocol.ToString(), httpCode);
        }
        finally
        {
            proxyTls?.Dispose();
        }
    }

    private static async Task<bool> ProbeSocks5UdpAsync(ProxyEndpoint proxy, AppLogger log, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var ct = timeout.Token;

        var sw = Stopwatch.StartNew();
        try
        {
            using var controlClient = new TcpClient { NoDelay = true };
            await controlClient.ConnectAsync(proxy.Host.Trim('[', ']'), proxy.Port, ct);
            var stream = controlClient.GetStream();
            await ProxyDiagnostics.NegotiateSocks5Async(stream, proxy, ct);

            await stream.WriteAsync(new byte[] { 0x05, 0x03, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, ct);
            var header = await ReadExactAsync(stream, 4, ct);
            if (header[0] != 0x05 || header[1] != 0x00)
            {
                log.Warn($"SOCKS5 UDP ASSOCIATE 被拒绝: reply=0x{header[1]:X2}");
                return false;
            }

            var relayAddr = header[3] switch
            {
                0x01 => new IPAddress(await ReadExactAsync(stream, 4, ct)),
                0x04 => new IPAddress(await ReadExactAsync(stream, 16, ct)),
                0x03 => await ResolveSocksDomainAsync(stream, ct),
                _ => throw new IOException($"SOCKS5 UDP ASSOCIATE 未知地址类型: 0x{header[3]:X2}")
            };
            var portBytes = await ReadExactAsync(stream, 2, ct);
            var relayPort = (portBytes[0] << 8) | portBytes[1];
            if (relayAddr.Equals(IPAddress.Any) || relayAddr.Equals(IPAddress.IPv6Any))
            {
                var proxyHost = proxy.Host.Trim('[', ']');
                relayAddr = IPAddress.TryParse(proxyHost, out var ip)
                    ? ip
                    : (await Dns.GetHostAddressesAsync(proxyHost, ct)).First(a => a.AddressFamily == relayAddr.AddressFamily);
            }

            var relayEndpoint = new IPEndPoint(relayAddr, relayPort);
            var bindAddr = relayEndpoint.AddressFamily == AddressFamily.InterNetworkV6
                ? IPAddress.IPv6Any
                : IPAddress.Any;
            using var udp = new UdpClient(new IPEndPoint(bindAddr, 0));

            foreach (var dnsServer in UdpDnsProbeServers)
            {
                var txId = (ushort)Random.Shared.Next(1, 65535);
                var query = BuildDnsQuery(txId, "chatgpt.com");
                var socksPacket = TransparentUdpProxyServer.BuildSocks5UdpPacket(dnsServer, 53, query);
                await udp.SendAsync(socksPacket, socksPacket.Length, relayEndpoint).WaitAsync(ct);

                using var recvTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                recvTimeout.CancelAfter(TimeSpan.FromSeconds(3));
                try
                {
                    var reply = await udp.ReceiveAsync(recvTimeout.Token);
                    if (TransparentUdpProxyServer.TryParseSocks5UdpPacket(
                            reply.Buffer,
                            out var respAddr,
                            out var respPort,
                            out var payloadOffset,
                            out var payloadLength)
                        && payloadLength >= 12
                        && reply.Buffer[payloadOffset] == (byte)(txId >> 8)
                        && reply.Buffer[payloadOffset + 1] == (byte)(txId & 0xFF))
                    {
                        sw.Stop();
                        log.Info(
                            $"Skydive SOCKS5 UDP ASSOCIATE 通过: relay={relayEndpoint}, " +
                            $"dns={respAddr}:{respPort}, bytes={payloadLength}, {sw.ElapsedMilliseconds}ms。");
                        return true;
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    log.Warn($"SOCKS5 UDP 探测 {dnsServer}:53 超时，尝试下一个 DNS 目标。");
                }
            }

            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Warn($"Skydive SOCKS5 UDP 探测失败 ({ex.GetType().Name}): {ex.Message}");
            return false;
        }
    }

    private static byte[] BuildDnsQuery(ushort transactionId, string domain)
    {
        var labels = domain.Split('.', StringSplitOptions.RemoveEmptyEntries);
        using var ms = new MemoryStream();
        ms.WriteByte((byte)(transactionId >> 8));
        ms.WriteByte((byte)(transactionId & 0xFF));
        ms.Write(new byte[] { 0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 });
        foreach (var label in labels)
        {
            var bytes = Encoding.ASCII.GetBytes(label);
            ms.WriteByte((byte)bytes.Length);
            ms.Write(bytes);
        }

        ms.WriteByte(0x00);
        ms.Write(new byte[] { 0x00, 0x01, 0x00, 0x01 }); // QTYPE=A, QCLASS=IN
        return ms.ToArray();
    }

    private static async Task<IPAddress> ResolveSocksDomainAsync(Stream stream, CancellationToken ct)
    {
        var len = (await ReadExactAsync(stream, 1, ct))[0];
        var host = Encoding.ASCII.GetString(await ReadExactAsync(stream, len, ct));
        var addrs = await Dns.GetHostAddressesAsync(host, ct);
        return addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addrs[0];
    }

    private static async Task<byte[]> ReadExactAsync(Stream stream, int length, CancellationToken ct)
    {
        var buffer = new byte[length];
        var offset = 0;
        while (offset < length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, length - offset), ct);
            if (read == 0)
            {
                throw new IOException("连接被对端关闭。");
            }

            offset += read;
        }

        return buffer;
    }

    private static async Task WriteLineAsync(Stream pipe, string message)
    {
        var sanitized = message.Replace('\r', ' ').Replace('\n', ' ');
        var bytes = Encoding.UTF8.GetBytes(sanitized + "\n");
        await pipe.WriteAsync(bytes);
        await pipe.FlushAsync();
    }

    private static bool IsSkydiveRunning()
    {
        using var current = Process.GetCurrentProcess();
        var processes = Process.GetProcessesByName("Skydive");
        try
        {
            return processes.Any(p => p.SessionId == current.SessionId);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }
    }

    private static Process StartHelper(string id)
    {
        var (path, assembly) = ProxyLauncherScriptGenerator.ResolveLauncherHelperCommand();
        var info = new ProcessStartInfo(path)
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = AppContext.BaseDirectory
        };
        if (assembly is not null)
        {
            info.ArgumentList.Add(assembly);
        }

        info.ArgumentList.Add("skydive");
        info.ArgumentList.Add("intercept");
        info.ArgumentList.Add(id);
        return Process.Start(info) ?? throw new InvalidOperationException("无法启动 Skydive 透明代理提权助手。");
    }

    private static string GetLogDirectory()
    {
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "EasyProxy",
            "logs");
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { }
    }
}
