using System.Diagnostics;
using System.Security.Principal;

namespace AppProxyHelper;

internal readonly record struct ChatGptProcessSnapshot(
    int ProcessId,
    string ProcessName,
    string? CommandLine);

internal sealed record ChatGptProcessEvaluation(
    IReadOnlyList<int> ProxiedMainProcessIds,
    IReadOnlyList<int> UnproxiedMainProcessIds,
    bool HasUpdateRestartProcess,
    IReadOnlyList<int> AllDesktopProcessIds);

internal static class ChatGptUpdateRestartWatcher
{
    internal static readonly TimeSpan DefaultStartupWaitWindow = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan DefaultRestartWatchWindow = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan DefaultUpdateReplayGracePeriod = TimeSpan.FromMilliseconds(2500);
    internal static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(500);
    internal const int DefaultMaxTakeovers = 3;

    internal static bool IsDesktopAppProcess(ChatGptProcessSnapshot process)
    {
        if (process.ProcessId <= 0 || string.IsNullOrWhiteSpace(process.ProcessName))
        {
            return false;
        }

        if (process.ProcessName.Equals("ChatGPT", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (process.ProcessName.Equals("Codex", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(process.CommandLine)
            && process.CommandLine.Contains(@"\WindowsApps\OpenAI.Codex_", StringComparison.OrdinalIgnoreCase)
            && !process.CommandLine.Contains(@"\resources\codex.exe", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    internal static bool IsChildHelperProcess(string? commandLine)
    {
        return !string.IsNullOrWhiteSpace(commandLine)
            && commandLine.Contains("--type=", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsMainDesktopProcess(ChatGptProcessSnapshot process)
    {
        return IsDesktopAppProcess(process)
            && !string.IsNullOrWhiteSpace(process.CommandLine)
            && !IsChildHelperProcess(process.CommandLine);
    }

    internal static bool HasProxyArgument(string? commandLine)
    {
        return !string.IsNullOrWhiteSpace(commandLine)
            && commandLine.Contains("--proxy-server=", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsUpdateRestartCommandLine(string? commandLine)
    {
        return !string.IsNullOrWhiteSpace(commandLine)
            && commandLine.Contains("--codex-update-attempt=", StringComparison.OrdinalIgnoreCase);
    }

    internal static ChatGptProcessEvaluation EvaluateProcesses(IReadOnlyList<ChatGptProcessSnapshot> snapshot)
    {
        var proxiedMain = new List<int>();
        var unproxiedMain = new List<int>();
        var allDesktop = new List<int>();
        var hasUpdateRestart = false;

        foreach (var process in snapshot)
        {
            if (!IsDesktopAppProcess(process))
            {
                continue;
            }

            allDesktop.Add(process.ProcessId);
            if (!IsMainDesktopProcess(process))
            {
                continue;
            }

            if (HasProxyArgument(process.CommandLine))
            {
                proxiedMain.Add(process.ProcessId);
            }
            else
            {
                unproxiedMain.Add(process.ProcessId);
                if (IsUpdateRestartCommandLine(process.CommandLine))
                {
                    hasUpdateRestart = true;
                }
            }
        }

        return new ChatGptProcessEvaluation(
            proxiedMain,
            unproxiedMain,
            hasUpdateRestart,
            allDesktop);
    }

    internal static void RestartUnproxiedChatGptProcesses(AppLogger logger)
    {
        var snapshot = CaptureDesktopProcesses();
        var evaluation = EvaluateProcesses(snapshot);
        if (evaluation.ProxiedMainProcessIds.Count > 0 || evaluation.UnproxiedMainProcessIds.Count == 0)
        {
            return;
        }

        logger.Info(
            $"检测到未带代理参数的 ChatGPT 实例 (pid={string.Join(",", evaluation.UnproxiedMainProcessIds)})，将先关闭后以代理参数重启。");
        TerminateDesktopProcesses(evaluation.UnproxiedMainProcessIds, logger);
    }

    internal static void TryStartDetachedWatcher(
        int? launchedPid,
        string? explicitProxyUri,
        string? explicitConfigPath,
        IReadOnlyList<string>? extraArguments,
        AppLogger logger)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            var (helperExecutablePath, helperAssemblyPath) = ProxyLauncherScriptGenerator.ResolveLauncherHelperCommand();
            var startInfo = new ProcessStartInfo(helperExecutablePath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Path.GetDirectoryName(helperExecutablePath) ?? AppContext.BaseDirectory
            };

            if (!string.IsNullOrWhiteSpace(helperAssemblyPath))
            {
                startInfo.ArgumentList.Add(helperAssemblyPath);
            }

            startInfo.ArgumentList.Add("watch-chatgpt");
            if (launchedPid is > 0)
            {
                startInfo.ArgumentList.Add("--pid");
                startInfo.ArgumentList.Add(launchedPid.Value.ToString());
            }

            if (!string.IsNullOrWhiteSpace(explicitProxyUri))
            {
                startInfo.ArgumentList.Add("--proxy");
                startInfo.ArgumentList.Add(explicitProxyUri);
            }

            if (!string.IsNullOrWhiteSpace(explicitConfigPath))
            {
                startInfo.ArgumentList.Add("--config");
                startInfo.ArgumentList.Add(Path.GetFullPath(explicitConfigPath));
            }

            if (extraArguments is { Count: > 0 })
            {
                startInfo.ArgumentList.Add("--");
                foreach (var arg in extraArguments)
                {
                    startInfo.ArgumentList.Add(arg);
                }
            }

            using var process = Process.Start(startInfo);
            if (process is not null)
            {
                logger.Info($"已启动 ChatGPT 更新重启监听进程: pid={process.Id}");
            }
        }
        catch (Exception ex)
        {
            logger.Warn($"启动 ChatGPT 更新重启监听进程失败（已忽略）: {ex.Message}");
        }
    }

    internal static async Task<int> RunCliAsync(string[] args)
    {
        int? initialPid = null;
        string? explicitProxyUri = null;
        string? explicitConfigPath = null;
        var extraArguments = new List<string>();

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--")
            {
                extraArguments.AddRange(args[(i + 1)..]);
                break;
            }

            if (arg.Equals("--pid", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                if (int.TryParse(args[++i], out var parsedPid) && parsedPid > 0)
                {
                    initialPid = parsedPid;
                }
            }
            else if (arg.Equals("--proxy", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                explicitProxyUri = args[++i];
            }
            else if (arg.Equals("--config", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                explicitConfigPath = args[++i];
            }
        }

        using var mutex = TryAcquireWatcherMutex(out var ownsMutex);
        if (!ownsMutex)
        {
            return 0;
        }

        using var logger = CreateWatcherLogger();
        try
        {
            logger.Info($"ChatGPT 更新重启监听已启动 (initialPid={initialPid?.ToString() ?? "auto"})。");
            await RunWatcherLoopAsync(
                initialPid,
                CaptureDesktopProcesses,
                WaitForProcessExitAsync,
                pids =>
                {
                    TerminateDesktopProcesses(pids, logger);
                    return Task.CompletedTask;
                },
                async () =>
                {
                    var preset = TargetApplicationCatalog.FindInstalledById("chatgpt");
                    if (preset is null)
                    {
                        logger.Warn("未找到已安装的 ChatGPT 应用，无法自动重新拉起。");
                        return null;
                    }

                    var (proxyUri, noProxy) = LauncherProfileStore.ResolveProxyConfig(
                        explicitProxyUri,
                        explicitConfigPath);
                    var (_, pid) = await AppProxyLauncher.LaunchWithResultAsync(
                        preset.ExecutablePath,
                        preset.Id,
                        preset.Name,
                        proxyUri,
                        noProxy,
                        extraArguments,
                        logger,
                        CancellationToken.None,
                        spawnWatcher: false,
                        explicitProxyUri: explicitProxyUri,
                        explicitConfigPath: explicitConfigPath);
                    return pid;
                },
                Task.Delay,
                logger,
                CancellationToken.None);
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch (Exception ex)
        {
            logger.Error($"ChatGPT 更新重启监听异常退出: {ex}");
            return 1;
        }
        finally
        {
            if (ownsMutex && mutex is not null)
            {
                try
                {
                    mutex.ReleaseMutex();
                }
                catch
                {
                }
            }
        }
    }

    internal static async Task RunWatcherLoopAsync(
        int? initialProcessId,
        Func<IReadOnlyList<ChatGptProcessSnapshot>> captureProcesses,
        Func<int, CancellationToken, Task> waitForProcessExitAsync,
        Func<IReadOnlyList<int>, Task> terminateUnproxiedAsync,
        Func<Task<int?>> relaunchWithProxyAsync,
        Func<TimeSpan, CancellationToken, Task> delayAsync,
        AppLogger? logger,
        CancellationToken cancellationToken,
        TimeSpan? startupWaitWindow = null,
        TimeSpan? restartWatchWindow = null,
        TimeSpan? updateReplayGracePeriod = null,
        TimeSpan? pollInterval = null,
        int maxTakeovers = DefaultMaxTakeovers)
    {
        var startupWindow = startupWaitWindow ?? DefaultStartupWaitWindow;
        var watchWindow = restartWatchWindow ?? DefaultRestartWatchWindow;
        var replayGrace = updateReplayGracePeriod ?? DefaultUpdateReplayGracePeriod;
        var polling = pollInterval ?? DefaultPollInterval;

        var preferredPid = initialProcessId;
        var takeovers = 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            var trackedPid = await WaitForProxiedMainProcessAsync(
                preferredPid,
                captureProcesses,
                delayAsync,
                startupWindow,
                polling,
                cancellationToken);
            preferredPid = null;

            if (trackedPid is null)
            {
                logger?.Info("未发现带代理参数的 ChatGPT 主进程，监听进程退出。");
                return;
            }

            logger?.Info($"正在监听带代理的 ChatGPT 主进程退出: pid={trackedPid.Value}");
            await waitForProcessExitAsync(trackedPid.Value, cancellationToken);
            logger?.Info($"ChatGPT 主进程已退出: pid={trackedPid.Value}，进入更新重启观察窗口。");

            var elapsed = TimeSpan.Zero;
            var switchedToProxied = false;
            var tookOver = false;

            while (elapsed < watchWindow && !cancellationToken.IsCancellationRequested)
            {
                var evaluation = EvaluateProcesses(captureProcesses());
                if (evaluation.ProxiedMainProcessIds.Count > 0)
                {
                    preferredPid = evaluation.ProxiedMainProcessIds[0];
                    switchedToProxied = true;
                    logger?.Info($"检测到新的带代理 ChatGPT 主进程: pid={preferredPid.Value}，继续监听。");
                    break;
                }

                if (evaluation.UnproxiedMainProcessIds.Count > 0)
                {
                    if (takeovers >= maxTakeovers)
                    {
                        logger?.Warn($"已达到最大自动接管次数 ({maxTakeovers})，停止继续接管并退出监听。");
                        return;
                    }

                    logger?.Info(
                        $"检测到无代理 ChatGPT 重启实例 (pid={string.Join(",", evaluation.UnproxiedMainProcessIds)}, " +
                        $"updateAttempt={evaluation.HasUpdateRestartProcess})，等待 {replayGrace.TotalMilliseconds:0}ms 后自动接管。");

                    if (replayGrace > TimeSpan.Zero)
                    {
                        await delayAsync(replayGrace, cancellationToken);
                    }

                    var refreshed = EvaluateProcesses(captureProcesses());
                    if (refreshed.ProxiedMainProcessIds.Count > 0)
                    {
                        preferredPid = refreshed.ProxiedMainProcessIds[0];
                        switchedToProxied = true;
                        break;
                    }

                    if (refreshed.UnproxiedMainProcessIds.Count > 0)
                    {
                        await terminateUnproxiedAsync(refreshed.UnproxiedMainProcessIds);
                        takeovers++;
                        preferredPid = await relaunchWithProxyAsync();
                        tookOver = true;
                        break;
                    }
                }

                var step = watchWindow - elapsed < polling ? watchWindow - elapsed : polling;
                if (step <= TimeSpan.Zero)
                {
                    break;
                }

                await delayAsync(step, cancellationToken);
                elapsed += step;
            }

            if (!switchedToProxied && !tookOver)
            {
                logger?.Info("ChatGPT 已退出且未检测到更新重启，监听进程自动退出。");
                return;
            }
        }
    }

    private static async Task<int?> WaitForProxiedMainProcessAsync(
        int? preferredPid,
        Func<IReadOnlyList<ChatGptProcessSnapshot>> captureProcesses,
        Func<TimeSpan, CancellationToken, Task> delayAsync,
        TimeSpan startupWindow,
        TimeSpan polling,
        CancellationToken cancellationToken)
    {
        var elapsed = TimeSpan.Zero;
        while (!cancellationToken.IsCancellationRequested)
        {
            var evaluation = EvaluateProcesses(captureProcesses());
            if (evaluation.ProxiedMainProcessIds.Count > 0)
            {
                if (preferredPid is > 0 && evaluation.ProxiedMainProcessIds.Contains(preferredPid.Value))
                {
                    return preferredPid.Value;
                }

                return evaluation.ProxiedMainProcessIds[0];
            }

            if (elapsed >= startupWindow)
            {
                return null;
            }

            var step = startupWindow - elapsed < polling ? startupWindow - elapsed : polling;
            if (step <= TimeSpan.Zero)
            {
                return null;
            }

            await delayAsync(step, cancellationToken);
            elapsed += step;
        }

        return null;
    }

    internal static bool HasRunningDesktopProcess()
    {
        return CaptureDesktopProcesses().Count > 0;
    }

    private static IReadOnlyList<ChatGptProcessSnapshot> CaptureDesktopProcesses()
    {
        var result = new List<ChatGptProcessSnapshot>();
        foreach (var processName in new[] { "ChatGPT", "Codex" })
        {
            Process[] processes;
            try
            {
                processes = Process.GetProcessesByName(processName);
            }
            catch
            {
                continue;
            }

            foreach (var process in processes)
            {
                using (process)
                {
                    try
                    {
                        if (process.HasExited)
                        {
                            continue;
                        }

                        var commandLine = AppProxyLauncher.TryGetProcessCommandLine(process);
                        var snapshot = new ChatGptProcessSnapshot(process.Id, process.ProcessName, commandLine);
                        if (IsDesktopAppProcess(snapshot))
                        {
                            result.Add(snapshot);
                        }
                    }
                    catch
                    {
                    }
                }
            }
        }

        return result;
    }

    private static async Task WaitForProcessExitAsync(int pid, CancellationToken cancellationToken)
    {
        Process process;
        try
        {
            process = Process.GetProcessById(pid);
        }
        catch (ArgumentException)
        {
            return;
        }
        catch (InvalidOperationException)
        {
            return;
        }

        using (process)
        {
            try
            {
                if (!process.HasExited)
                {
                    await process.WaitForExitAsync(cancellationToken);
                }
            }
            catch (InvalidOperationException)
            {
            }
        }
    }

    private static void TerminateDesktopProcesses(IReadOnlyList<int> mainProcessIds, AppLogger logger)
    {
        foreach (var pid in mainProcessIds)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                if (process.HasExited)
                {
                    continue;
                }

                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                    if (!process.HasExited)
                    {
                        process.Kill();
                    }
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
            }
            catch (Exception ex)
            {
                logger.Warn($"结束无代理 ChatGPT 进程失败 (pid={pid}): {ex.Message}");
            }
        }

        for (var i = 0; i < 25; i++)
        {
            var remaining = EvaluateProcesses(CaptureDesktopProcesses());
            if (remaining.UnproxiedMainProcessIds.Count == 0 && remaining.AllDesktopProcessIds.Count == 0)
            {
                return;
            }

            if (i == 10 && remaining.AllDesktopProcessIds.Count > 0)
            {
                foreach (var pid in remaining.AllDesktopProcessIds)
                {
                    try
                    {
                        using var process = Process.GetProcessById(pid);
                        if (!process.HasExited)
                        {
                            process.Kill();
                        }
                    }
                    catch
                    {
                    }
                }
            }

            Thread.Sleep(200);
        }
    }

    private static Mutex? TryAcquireWatcherMutex(out bool ownsMutex)
    {
        ownsMutex = false;
        var userKey = GetUserKey();
        var mutexName = $@"Local\EasyProxy.ChatGptUpdateWatcher.{userKey}";
        try
        {
            var mutex = new Mutex(false, mutexName);
            try
            {
                ownsMutex = mutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                ownsMutex = true;
            }

            if (!ownsMutex)
            {
                mutex.Dispose();
                return null;
            }

            return mutex;
        }
        catch
        {
            return null;
        }
    }

    private static string GetUserKey()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var sid = WindowsIdentity.GetCurrent().User?.Value;
                if (!string.IsNullOrWhiteSpace(sid))
                {
                    return sid;
                }
            }
        }
        catch
        {
        }

        return Environment.UserName;
    }

    private static AppLogger CreateWatcherLogger()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var logDirectory = string.IsNullOrWhiteSpace(localAppData)
            ? Path.Combine(AppContext.BaseDirectory, "logs")
            : Path.Combine(localAppData, "EasyProxy", "logs");
        return AppLogger.CreateForLaunch(logDirectory);
    }
}
