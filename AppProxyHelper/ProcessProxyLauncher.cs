using System.Diagnostics;
using System.Text;

namespace AppProxyHelper;

public sealed class ProcessProxyLauncher
{
    private const int MaxCapturedOutputLineChars = 4096;
    private static readonly TimeSpan OutputDrainTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan OutputStopTimeout = TimeSpan.FromSeconds(1);

    private readonly LoadedConfig _loadedConfig;
    private readonly AppProxyConfig _config;
    private readonly AppLogger _logger;
    private readonly IInterceptionSession? _interception;

    public ProcessProxyLauncher(LoadedConfig loadedConfig, AppLogger logger, IInterceptionSession? interception = null)
    {
        _loadedConfig = loadedConfig;
        _config = loadedConfig.Value;
        _logger = logger;
        _interception = interception;
    }

    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_config.TargetPath))
        {
            _logger.Error("目标程序不存在: targetPath 为空。Environment 模式必须由 EasyProxy 启动目标程序，才能注入代理配置。");
            return 2;
        }

        var targetPath = PathResolver.Resolve(_config.TargetPath, _loadedConfig.BaseDirectory);
        if (!File.Exists(targetPath))
        {
            _logger.Error($"目标程序不存在: {targetPath}");
            return 2;
        }

        if (SteamApplicationLauncher.IsSteamExecutable(targetPath))
        {
            return await SteamApplicationLauncher.LaunchAsync(targetPath, _config.ProxyUri,
                _config.TargetArguments,
                string.IsNullOrWhiteSpace(_config.WorkingDirectory) ? null : PathResolver.Resolve(_config.WorkingDirectory, _loadedConfig.BaseDirectory),
                _logger.Info, cancellationToken);
        }

        var packagedAliasPath = AppProxyLauncher.TryResolvePackagedExecutionAliasPath(targetPath);
        var launchExecutablePath = packagedAliasPath ?? targetPath;

        var startInfo = new ProcessStartInfo(launchExecutablePath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = _config.CaptureChildOutput,
            RedirectStandardError = _config.CaptureChildOutput,
            StandardOutputEncoding = _config.CaptureChildOutput ? Encoding.UTF8 : null,
            StandardErrorEncoding = _config.CaptureChildOutput ? Encoding.UTF8 : null
        };

        foreach (var argument in _config.TargetArguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (!string.IsNullOrWhiteSpace(_config.WorkingDirectory))
        {
            startInfo.WorkingDirectory = PathResolver.Resolve(_config.WorkingDirectory, _loadedConfig.BaseDirectory);
        }
        else
        {
            startInfo.WorkingDirectory = Path.GetDirectoryName(targetPath) ?? _loadedConfig.BaseDirectory;
        }

        startInfo.WorkingDirectory = ResolveAccessibleWorkingDirectory(
            startInfo.WorkingDirectory, targetPath, _loadedConfig.BaseDirectory, _logger);

        ProxyEnvironmentProfile? profile = null;
        if (_config.InjectProxyEnvironment)
        {
            profile = InjectProxyEnvironment(startInfo, targetPath);
        }

        if (profile is not null && AntigravityCloudCodeRelay.IsAntigravityExecutable(targetPath))
        {
            InjectAntigravityLanguageServerShim(startInfo, targetPath);
        }

        if (profile is not null && AntigravityCloudCodeRelay.UsesCloudCodeRelay(targetPath))
        {
            await AntigravityCloudCodeRelay.EnsureStartedAsync(
                profile.HttpProxyUri,
                _logger,
                cancellationToken);
        }

        using var process = new Process
        {
            StartInfo = startInfo,
            EnableRaisingEvents = true
        };

        _logger.Info($"工作目录: {startInfo.WorkingDirectory}");
        _logger.Debug($"参数数量: {startInfo.ArgumentList.Count}");

        var started = false;
        if (!string.IsNullOrWhiteSpace(packagedAliasPath))
        {
            _logger.Info($"启动目标程序 (MSIX 应用执行别名): {packagedAliasPath} -> {targetPath}");
            try
            {
                started = process.Start();
            }
            catch (Exception aliasError)
            {
                _logger.Warn($"通过 MSIX 应用执行别名启动失败，将回退至直接启动: {aliasError.Message}");
                startInfo.FileName = targetPath;
            }
        }

        if (!started)
        {
            startInfo.FileName = targetPath;
            _logger.Info($"启动目标程序: {targetPath}");
            WarnIfLaunchingPackagedAppDirectly(targetPath);
            started = process.Start();
        }

        if (!started)
        {
            _logger.Error("目标程序启动失败，Process.Start 返回 false。");
            return 1;
        }

        _logger.Info($"目标程序已启动: pid={process.Id}");
        _interception?.SetTargetProcess(process.Id, targetPath);

        var outputTask = _config.CaptureChildOutput
            ? CaptureOutputAsync(process, cancellationToken)
            : Task.CompletedTask;

        if (!_config.WaitForExit)
        {
            _logger.Info("waitForExit=false，工具不会等待目标程序退出。");
            return 0;
        }

        try
        {
            await process.WaitForExitAsync(cancellationToken);
            if (_config.CaptureChildOutput)
            {
                await DrainCapturedOutputAsync(process, outputTask, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            _logger.Warn("等待目标进程退出时被取消。");
            return 130;
        }

        _logger.Info($"目标程序已退出: pid={process.Id}, exitCode={process.ExitCode}");
        return process.ExitCode;
    }

    private ProxyEnvironmentProfile InjectProxyEnvironment(ProcessStartInfo startInfo, string targetExecutablePath)
    {
        var profile = ProxyEnvironmentProfile.Create(_config.ProxyUri, _config.NoProxy);
        var noProxy = profile.NoProxyValue;

        foreach (var variable in profile.GetEnvironmentVariables())
        {
            SetEnvironment(startInfo, variable.Key, variable.Value);
        }

        var kind = AppProxyLauncher.ClassifyApp(targetExecutablePath, appId: null, displayName: string.Empty);
        if (kind is TargetAppKind.Cursor or TargetAppKind.ChatGpt)
        {
            SetEnvironment(startInfo, "NODE_USE_ENV_PROXY", "1");
        }

        var antigravityRelayUrl = AntigravityCloudCodeRelay.UsesCloudCodeRelay(targetExecutablePath)
            ? AntigravityCloudCodeRelay.RelayUrl
            : null;
        var antigravityIdeLanguageServerPath = AntigravityCloudCodeRelay.IsAntigravityIdeExecutable(targetExecutablePath)
            ? AntigravityLanguageServerShim.InstallForAntigravityIde(targetExecutablePath)
            : null;
        foreach (var settingsPath in KnownEditorProxySettings.WriteForExecutable(
            targetExecutablePath,
            profile.HttpProxyUri,
            antigravityRelayUrl,
            antigravityIdeLanguageServerPath))
        {
            _logger.Info($"已同步应用代理设置: {settingsPath}");
        }

        _logger.Info(
            "已注入代理环境变量: " +
            $"HTTP(S)_PROXY={UriFormatter.Sanitize(profile.HttpProxyUri)}, " +
            $"ALL_PROXY={UriFormatter.Sanitize(profile.AllProxyUri)}");
        if (!string.IsNullOrWhiteSpace(profile.NoProxyValue))
        {
            _logger.Info($"已注入 NO_PROXY: {noProxy}");
        }

        return profile;
    }

    private void InjectAntigravityLanguageServerShim(ProcessStartInfo startInfo, string targetPath)
    {
        var shimPath = AntigravityLanguageServerShim.GetCurrentExecutablePath();
        if (string.IsNullOrWhiteSpace(shimPath))
        {
            _logger.Warn("无法定位 EasyProxy.exe，Antigravity 2.0 language server shim 未启用。");
            return;
        }

        foreach (var variable in AntigravityLanguageServerShim.GetEnvironmentVariables(targetPath, shimPath))
        {
            SetEnvironment(startInfo, variable.Key, variable.Value);
        }

        _logger.Info($"已启用 Antigravity 2.0 language server shim: {shimPath}");
    }

    private void WarnIfLaunchingPackagedAppDirectly(string targetPath)
    {
        if (targetPath.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase))
        {
            _logger.Warn(
                "当前 targetPath 位于 WindowsApps，EasyProxy 会直接以 exe 方式启动目标程序。" +
                "部分 MSIX/Store 应用可能缺少正常应用激活上下文；如果目标日志出现 helper paths unavailable，建议优先使用 EasyProxy 识别到的 ChatGPT/Cursor/Claude/Antigravity 安装路径，或改用非 Store 版本。");
        }
    }

    internal static string ResolveAccessibleWorkingDirectory(
        string workingDirectory,
        string targetPath,
        string baseDirectory,
        AppLogger? logger = null)
    {
        if (IsDirectoryAccessible(workingDirectory))
        {
            return workingDirectory;
        }

        logger?.Warn($"工作目录不可访问: {workingDirectory}");

        // Fallback 1: target executable's own directory.
        var targetDirectory = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrWhiteSpace(targetDirectory)
            && !string.Equals(targetDirectory, workingDirectory, StringComparison.OrdinalIgnoreCase)
            && IsDirectoryAccessible(targetDirectory))
        {
            logger?.Info($"已回退工作目录至目标程序所在目录: {targetDirectory}");
            return targetDirectory;
        }

        // Fallback 2: config base directory.
        if (!string.IsNullOrWhiteSpace(baseDirectory)
            && !string.Equals(baseDirectory, workingDirectory, StringComparison.OrdinalIgnoreCase)
            && IsDirectoryAccessible(baseDirectory))
        {
            logger?.Info($"已回退工作目录至配置目录: {baseDirectory}");
            return baseDirectory;
        }

        // Fallback 3: user profile directory.
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile) && IsDirectoryAccessible(userProfile))
        {
            logger?.Info($"已回退工作目录至用户目录: {userProfile}");
            return userProfile;
        }

        // Last resort: current directory.
        var currentDirectory = Directory.GetCurrentDirectory();
        logger?.Info($"已回退工作目录至当前目录: {currentDirectory}");
        return currentDirectory;
    }

    private static bool IsDirectoryAccessible(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return false;
        }

        try
        {
            if (!Directory.Exists(directory))
            {
                return false;
            }

            // WindowsApps directories are not usable as working directories for
            // non-packaged processes, even when the directory technically exists.
            if (directory.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase)
                || directory.EndsWith(@"\WindowsApps", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // Probe actual read access by enumerating entries.
            Directory.EnumerateFileSystemEntries(directory).GetEnumerator().Dispose();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void SetEnvironment(ProcessStartInfo startInfo, string name, string value)
    {
        startInfo.Environment[name] = value;
    }

    private async Task CaptureOutputAsync(Process process, CancellationToken cancellationToken)
    {
        var stdout = PumpOutputAsync("stdout", process.StandardOutput, cancellationToken);
        var stderr = PumpOutputAsync("stderr", process.StandardError, cancellationToken);
        await Task.WhenAll(stdout, stderr);
    }

    private async Task DrainCapturedOutputAsync(Process process, Task outputTask, CancellationToken cancellationToken)
    {
        try
        {
            await outputTask.WaitAsync(OutputDrainTimeout, cancellationToken);
            return;
        }
        catch (TimeoutException)
        {
            _logger.Warn("目标进程已退出，但输出管道未关闭；将停止等待输出，避免界面卡住。");
        }

        CloseCapturedOutput(process);

        try
        {
            await outputTask.WaitAsync(OutputStopTimeout);
        }
        catch (TimeoutException)
        {
            _logger.Warn("输出捕获任务停止超时，已后台忽略。");
            ObserveFault(outputTask);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (IOException)
        {
        }
    }

    private async Task PumpOutputAsync(string name, TextReader reader, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync();
                if (line is null)
                {
                    return;
                }

                _logger.Info($"target/{name}: {FormatCapturedOutputLine(line)}");
            }
        }
        catch (ObjectDisposedException)
        {
        }
        catch (IOException)
        {
        }
    }

    private static string FormatCapturedOutputLine(string line)
    {
        if (line.Length <= MaxCapturedOutputLineChars)
        {
            return line;
        }

        return line[..MaxCapturedOutputLineChars] +
            $"... [truncated {line.Length - MaxCapturedOutputLineChars} chars]";
    }

    private void CloseCapturedOutput(Process process)
    {
        try
        {
            process.StandardOutput.Close();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }

        try
        {
            process.StandardError.Close();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static void ObserveFault(Task task)
    {
        _ = task.ContinueWith(
            completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

}
