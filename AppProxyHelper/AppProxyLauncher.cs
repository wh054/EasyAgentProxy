using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using System.Xml.Linq;

namespace AppProxyHelper;

internal enum TargetAppKind
{
    Generic,
    Steam,
    ChatGpt,
    Claude,
    Cursor,
    Cindy,
    Antigravity,
    AntigravityIde
}

internal sealed record PackagedAppIdentity(
    string FamilyName,
    string AppId,
    string? ExecutionAlias = null)
{
    public string AppUserModelId => $"{FamilyName}!{AppId}";
}

internal sealed record AppLaunchPlan(
    TargetAppKind Kind,
    string ExecutablePath,
    string DisplayName,
    string IconKey,
    string[] Arguments,
    IReadOnlyDictionary<string, string> EnvironmentVariables,
    bool IsSteam,
    bool IsPackagedApp,
    bool WriteCodexDotEnv,
    bool RunOptionalDbHubHook,
    bool EnsureCoworkVmService,
    bool RestartUnproxiedCindyInstance,
    bool RestartUnproxiedChatGptInstance,
    bool WatchChatGptUpdateRestart,
    bool RequiresCloudCodeRelay,
    bool RequiresAntigravityShim,
    bool RequiresAntigravityIdePatch,
    string? AntigravityRelayUrl);

internal static class AppProxyLauncher
{
    private const string OpenSkydiveArgument = "--open-skydive";
    private const int ProcessCommandLineInformation = 60;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
    private const int StatusBufferTooSmall = unchecked((int)0xC0000023);
    private const string OptionalDbHubScriptPath = @"D:\CodeSpace\GamerUnit_Main\GamerUnitManagement\start-dbhub.bat";

    public static async Task<int> RunCliAsync(string[] args)
    {
        if (args.Length > 0 && args[0] is "-h" or "--help" or "help" or "/?")
        {
            PrintHelp();
            return 0;
        }

        string? appId = null;
        string? targetPath = null;
        string? displayName = null;
        string? explicitProxyUri = null;
        string? explicitConfigPath = null;
        string? requestedMode = null;
        var noPopup = false;
        var noWatch = false;
        var extraArguments = new List<string>();

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--")
            {
                extraArguments.AddRange(args[(i + 1)..]);
                break;
            }

            if (arg.Equals("--app", StringComparison.OrdinalIgnoreCase))
            {
                appId = ReadRequiredOptionValue(args, ref i, "--app");
            }
            else if (arg.Equals("--target", StringComparison.OrdinalIgnoreCase))
            {
                targetPath = ReadRequiredOptionValue(args, ref i, "--target");
            }
            else if (arg.Equals("--name", StringComparison.OrdinalIgnoreCase))
            {
                displayName = ReadRequiredOptionValue(args, ref i, "--name");
            }
            else if (arg.Equals("--proxy", StringComparison.OrdinalIgnoreCase))
            {
                explicitProxyUri = ReadRequiredOptionValue(args, ref i, "--proxy");
            }
            else if (arg.Equals("--config", StringComparison.OrdinalIgnoreCase))
            {
                explicitConfigPath = ReadRequiredOptionValue(args, ref i, "--config");
            }
            else if (arg.Equals("--mode", StringComparison.OrdinalIgnoreCase))
            {
                requestedMode = ReadRequiredOptionValue(args, ref i, "--mode");
            }
            else if (arg.Equals("--no-popup", StringComparison.OrdinalIgnoreCase))
            {
                noPopup = true;
            }
            else if (arg.Equals("--no-watch", StringComparison.OrdinalIgnoreCase))
            {
                noWatch = true;
            }
            else
            {
                extraArguments.Add(arg);
            }
        }

        if (string.IsNullOrWhiteSpace(appId) && string.IsNullOrWhiteSpace(targetPath))
        {
            throw new CommandLineException("launch 需要指定 --app 或 --target。");
        }

        using var logger = CreateLauncherLogger();
        try
        {
            var resolvedTarget = ResolveTargetApplication(appId, targetPath, displayName);
            var (proxyUri, noProxy) = LauncherProfileStore.ResolveProxyConfig(
                explicitProxyUri,
                explicitConfigPath);
            var launchMode = ResolveChatGptLaunchMode(
                resolvedTarget.AppId,
                resolvedTarget.ExecutablePath,
                requestedMode,
                noPopup,
                () => ChatGptLaunchModeDialog.Prompt(proxyUri, SkydiveSession.IsActive()));
            if (launchMode == ChatGptLaunchMode.Cancel)
            {
                logger.Info("用户取消了 ChatGPT 启动模式选择。");
                return 0;
            }

            Task<int> LaunchTargetAsync() => LaunchAsync(
                resolvedTarget.ExecutablePath,
                resolvedTarget.AppId,
                resolvedTarget.DisplayName,
                proxyUri,
                noProxy,
                extraArguments,
                logger,
                CancellationToken.None,
                spawnWatcher: !noWatch,
                explicitProxyUri: explicitProxyUri,
                explicitConfigPath: explicitConfigPath);

            if (launchMode == ChatGptLaunchMode.Skydive)
            {
                try
                {
                    return await SkydiveSession.RunAsync(
                        proxyUri,
                        logger,
                        LaunchTargetAsync,
                        showTray: true,
                        keepAliveWithChatGpt: true);
                }
                catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
                {
                    logger.Info("用户取消了 Skydive 模式所需的管理员权限确认，已中止本次启动。");
                    return 0;
                }
            }

            return await LaunchTargetAsync();
        }
        catch (Exception ex)
        {
            logger.Error($"启动代理应用失败: {ex}");
            Console.Error.WriteLine(ex.Message);
            if (!noPopup && OperatingSystem.IsWindows())
            {
                TryShowWarningPopup($"启动代理应用失败:\n{ex.Message}");
            }

            return 1;
        }
    }

    internal static ChatGptLaunchMode ResolveChatGptLaunchMode(
        string? resolvedAppId,
        string executablePath,
        string? requestedMode,
        bool noPopup,
        Func<ChatGptLaunchMode> promptMode)
    {
        if (string.Equals(resolvedAppId, "skydive", StringComparison.OrdinalIgnoreCase))
        {
            return ChatGptLaunchMode.Skydive;
        }

        var hasSkydiveCompanion = string.Equals(resolvedAppId, "chatgpt", StringComparison.OrdinalIgnoreCase)
            && TargetApplicationCatalog.GetSkydivePreset(executablePath) is not null;

        if (!string.IsNullOrWhiteSpace(requestedMode))
        {
            return requestedMode.Trim().ToLowerInvariant() switch
            {
                "normal" => ChatGptLaunchMode.Normal,
                "skydive" => hasSkydiveCompanion
                    ? ChatGptLaunchMode.Skydive
                    : throw new InvalidOperationException("当前安装的 ChatGPT 未包含 Skydive 组件，无法使用 --mode skydive。"),
                "ask" => hasSkydiveCompanion && !noPopup ? promptMode() : ChatGptLaunchMode.Normal,
                _ => throw new CommandLineException($"无效的 --mode 参数: {requestedMode}。可用值: ask, normal, skydive。")
            };
        }

        if (!hasSkydiveCompanion || noPopup)
        {
            return ChatGptLaunchMode.Normal;
        }

        return promptMode();
    }

    internal static async Task<int> LaunchAsync(
        string executablePath,
        string? appId,
        string displayName,
        string proxyUri,
        string[]? noProxy,
        IReadOnlyList<string>? extraArguments,
        AppLogger logger,
        CancellationToken cancellationToken,
        bool spawnWatcher = true,
        string? explicitProxyUri = null,
        string? explicitConfigPath = null)
    {
        var (exitCode, _) = await LaunchWithResultAsync(
            executablePath,
            appId,
            displayName,
            proxyUri,
            noProxy,
            extraArguments,
            logger,
            cancellationToken,
            spawnWatcher,
            explicitProxyUri,
            explicitConfigPath);
        return exitCode;
    }

    internal static async Task<(int ExitCode, int? LaunchedProcessId)> LaunchWithResultAsync(
        string executablePath,
        string? appId,
        string displayName,
        string proxyUri,
        string[]? noProxy,
        IReadOnlyList<string>? extraArguments,
        AppLogger logger,
        CancellationToken cancellationToken,
        bool spawnWatcher = true,
        string? explicitProxyUri = null,
        string? explicitConfigPath = null)
    {
        var fullExecutablePath = Path.GetFullPath(executablePath);
        if (!File.Exists(fullExecutablePath))
        {
            throw new FileNotFoundException("未找到目标程序。", fullExecutablePath);
        }

        var profile = ProxyEnvironmentProfile.Create(proxyUri, noProxy);
        if (!ProxyEndpoint.IsSupportedScheme(profile.Endpoint.Scheme))
        {
            throw new InvalidOperationException("proxyUri 只支持 http、https、socks 或 socks5。");
        }

        var plan = BuildLaunchPlan(fullExecutablePath, appId, displayName, profile, extraArguments);

        try
        {
            ShortcutIconCache.EnsureIconCached(fullExecutablePath, plan.IconKey);
        }
        catch (Exception ex)
        {
            logger.Warn($"刷新快捷方式图标缓存失败（已忽略）: {ex.Message}");
        }

        if (plan.IsSteam)
        {
            SteamProxyCli.ValidateProxyUri(proxyUri);
            var steamExitCode = await SteamApplicationLauncher.LaunchAsync(
                fullExecutablePath,
                profile.Endpoint.ToUriString(),
                extraArguments,
                workingDirectory: null,
                logger.Info,
                cancellationToken);
            return (steamExitCode, null);
        }

        string? antigravityIdeLanguageServerPath = null;
        if (plan.RequiresAntigravityIdePatch)
        {
            antigravityIdeLanguageServerPath = AntigravityLanguageServerShim.InstallForAntigravityIde(fullExecutablePath);
        }

        foreach (var settingsPath in KnownEditorProxySettings.WriteForExecutable(
            fullExecutablePath,
            profile.HttpProxyUri,
            plan.AntigravityRelayUrl,
            antigravityIdeLanguageServerPath))
        {
            logger.Info($"已同步应用代理设置: {settingsPath}");
        }

        if (plan.RequiresAntigravityShim)
        {
            var shimPath = AntigravityLanguageServerShim.GetCurrentExecutablePath();
            if (!string.IsNullOrWhiteSpace(shimPath))
            {
                AntigravityLanguageServerShim.InstallForAntigravity(fullExecutablePath, shimPath);
            }
        }

        if (plan.WriteCodexDotEnv)
        {
            KnownEditorProxySettings.WriteCodexDotEnv(profile);
        }

        if (plan.RunOptionalDbHubHook)
        {
            RunOptionalDbHubHook();
        }

        if (plan.EnsureCoworkVmService)
        {
            EnsureCoworkVmServiceRunning(logger);
        }

        if (plan.RestartUnproxiedCindyInstance)
        {
            RestartUnproxiedCindyProcesses(logger);
        }

        if (plan.RestartUnproxiedChatGptInstance)
        {
            ChatGptUpdateRestartWatcher.RestartUnproxiedChatGptProcesses(logger);
        }

        if (plan.RequiresCloudCodeRelay)
        {
            await AntigravityCloudCodeRelay.EnsureStartedAsync(
                profile.HttpProxyUri,
                logger,
                cancellationToken);
        }

        var launchedPid = LaunchTargetProcess(plan, logger);
        if (spawnWatcher && plan.WatchChatGptUpdateRestart)
        {
            ChatGptUpdateRestartWatcher.TryStartDetachedWatcher(
                launchedPid,
                explicitProxyUri,
                explicitConfigPath,
                GetAppArguments(appId, extraArguments),
                logger);
        }

        return (0, launchedPid);
    }

    private static IReadOnlyList<string> GetAppArguments(string? appId, IReadOnlyList<string>? extraArguments)
    {
        var args = extraArguments ?? Array.Empty<string>();
        return string.Equals(appId, "skydive", StringComparison.OrdinalIgnoreCase)
            && !args.Contains(OpenSkydiveArgument, StringComparer.Ordinal)
            ? [OpenSkydiveArgument, .. args]
            : args;
    }

    internal static AppLaunchPlan BuildLaunchPlan(
        string executablePath,
        string? appId,
        string displayName,
        ProxyEnvironmentProfile profile,
        IReadOnlyList<string>? extraArguments = null)
    {
        var fullExecutablePath = Path.GetFullPath(executablePath);
        var kind = ClassifyApp(fullExecutablePath, appId, displayName);
        var canonicalAppId = appId ?? GetCanonicalAppId(kind);
        var iconKey = ShortcutIconCache.GetIconKey(canonicalAppId, fullExecutablePath, displayName);

        if (kind == TargetAppKind.Steam)
        {
            var steamArgs = extraArguments is { Count: > 0 }
                ? extraArguments.ToArray()
                : Array.Empty<string>();
            return new AppLaunchPlan(
                Kind: kind,
                ExecutablePath: fullExecutablePath,
                DisplayName: displayName,
                IconKey: iconKey,
                Arguments: steamArgs,
                EnvironmentVariables: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                IsSteam: true,
                IsPackagedApp: false,
                WriteCodexDotEnv: false,
                RunOptionalDbHubHook: false,
                EnsureCoworkVmService: false,
                RestartUnproxiedCindyInstance: false,
                RestartUnproxiedChatGptInstance: false,
                WatchChatGptUpdateRestart: false,
                RequiresCloudCodeRelay: false,
                RequiresAntigravityShim: false,
                RequiresAntigravityIdePatch: false,
                AntigravityRelayUrl: null);
        }

        var useHttpOnlyProxy = kind is TargetAppKind.Claude or TargetAppKind.Cindy;
        var chromiumProxyUri = useHttpOnlyProxy
            ? profile.HttpProxyUri
            : profile.ChromiumProxyUri;
        var arguments = ConfigLoader.BuildDefaultChromiumProxyArguments(chromiumProxyUri)
            .Concat(GetAppArguments(appId, extraArguments))
            .ToArray();

        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var proxyEnvPairs = useHttpOnlyProxy
            ? profile.GetHttpProxyEnvironmentVariables()
            : profile.GetEnvironmentVariables();
        foreach (var pair in proxyEnvPairs)
        {
            env[pair.Key] = pair.Value;
        }

        if (kind is TargetAppKind.Cursor or TargetAppKind.ChatGpt)
        {
            env["NODE_USE_ENV_PROXY"] = "1";
        }

        var requiresRelay = kind is TargetAppKind.Antigravity or TargetAppKind.AntigravityIde;
        if (requiresRelay)
        {
            env["EASYPROXY_HTTP_PROXY"] = profile.HttpProxyUri;
        }

        if (kind == TargetAppKind.Antigravity)
        {
            var shimPath = AntigravityLanguageServerShim.GetCurrentExecutablePath();
            if (!string.IsNullOrWhiteSpace(shimPath))
            {
                foreach (var pair in AntigravityLanguageServerShim.GetEnvironmentVariables(fullExecutablePath, shimPath))
                {
                    env[pair.Key] = pair.Value;
                }
            }
        }

        return new AppLaunchPlan(
            Kind: kind,
            ExecutablePath: fullExecutablePath,
            DisplayName: displayName,
            IconKey: iconKey,
            Arguments: arguments,
            EnvironmentVariables: env,
            IsSteam: false,
            IsPackagedApp: kind is TargetAppKind.ChatGpt or TargetAppKind.Claude,
            WriteCodexDotEnv: kind == TargetAppKind.ChatGpt,
            RunOptionalDbHubHook: kind == TargetAppKind.ChatGpt && !arguments.Contains(OpenSkydiveArgument),
            EnsureCoworkVmService: kind == TargetAppKind.Claude,
            RestartUnproxiedCindyInstance: kind == TargetAppKind.Cindy,
            RestartUnproxiedChatGptInstance: kind == TargetAppKind.ChatGpt,
            WatchChatGptUpdateRestart: kind == TargetAppKind.ChatGpt,
            RequiresCloudCodeRelay: requiresRelay,
            RequiresAntigravityShim: kind == TargetAppKind.Antigravity,
            RequiresAntigravityIdePatch: kind == TargetAppKind.AntigravityIde,
            AntigravityRelayUrl: requiresRelay ? AntigravityCloudCodeRelay.RelayUrl : null);
    }

    internal static TargetAppKind ClassifyApp(string executablePath, string? appId, string displayName)
    {
        if (!string.IsNullOrWhiteSpace(appId))
        {
            switch (appId.Trim().ToLowerInvariant())
            {
                case "steam":
                    return TargetAppKind.Steam;
                case "chatgpt":
                case "codex":
                case "skydive":
                    return TargetAppKind.ChatGpt;
                case "claude":
                    return TargetAppKind.Claude;
                case "cursor":
                    return TargetAppKind.Cursor;
                case "cindy":
                    return TargetAppKind.Cindy;
                case "antigravity":
                    return TargetAppKind.Antigravity;
                case "antigravity-ide":
                    return TargetAppKind.AntigravityIde;
            }
        }

        if (TargetApplicationCatalog.IsSteamExecutable(executablePath))
        {
            return TargetAppKind.Steam;
        }

        if (AntigravityCloudCodeRelay.IsAntigravityExecutable(executablePath))
        {
            return TargetAppKind.Antigravity;
        }

        if (AntigravityCloudCodeRelay.IsAntigravityIdeExecutable(executablePath)
            || displayName.Contains("Antigravity IDE", StringComparison.OrdinalIgnoreCase))
        {
            return TargetAppKind.AntigravityIde;
        }

        var fileNameWithoutExtension = Path.GetFileNameWithoutExtension(executablePath);
        if (fileNameWithoutExtension.Equals("Cursor", StringComparison.OrdinalIgnoreCase)
            || displayName.Contains("Cursor", StringComparison.OrdinalIgnoreCase))
        {
            return TargetAppKind.Cursor;
        }

        if (fileNameWithoutExtension.Equals("Codex", StringComparison.OrdinalIgnoreCase)
            || fileNameWithoutExtension.Equals("ChatGPT", StringComparison.OrdinalIgnoreCase)
            || fileNameWithoutExtension.Equals("chatgpt-desktop", StringComparison.OrdinalIgnoreCase)
            || executablePath.Contains("OpenAI.Codex", StringComparison.OrdinalIgnoreCase)
            || displayName.Contains("ChatGPT", StringComparison.OrdinalIgnoreCase)
            || displayName.Contains("Codex", StringComparison.OrdinalIgnoreCase))
        {
            return TargetAppKind.ChatGpt;
        }

        if (fileNameWithoutExtension.Equals("claude", StringComparison.OrdinalIgnoreCase)
            || executablePath.Contains("Claude", StringComparison.OrdinalIgnoreCase)
            || displayName.Contains("Claude", StringComparison.OrdinalIgnoreCase))
        {
            return TargetAppKind.Claude;
        }

        if (fileNameWithoutExtension.Equals("Cindy", StringComparison.OrdinalIgnoreCase)
            || displayName.Contains("Cindy", StringComparison.OrdinalIgnoreCase))
        {
            return TargetAppKind.Cindy;
        }

        return TargetAppKind.Generic;
    }

    internal static string? GetCanonicalAppId(TargetAppKind kind)
    {
        return kind switch
        {
            TargetAppKind.Steam => "steam",
            TargetAppKind.ChatGpt => "chatgpt",
            TargetAppKind.Claude => "claude",
            TargetAppKind.Cursor => "cursor",
            TargetAppKind.Cindy => "cindy",
            TargetAppKind.Antigravity => "antigravity",
            TargetAppKind.AntigravityIde => "antigravity-ide",
            _ => null
        };
    }

    internal static PackagedAppIdentity? TryParsePackagedAppIdentity(string executablePath)
    {
        var fullPath = Path.GetFullPath(executablePath);
        var match = Regex.Match(
            fullPath,
            @"\\WindowsApps\\(?<name>.+?)_(?<version>[0-9]+(?:\.[0-9]+){1,3})_[^_]+__(?<publisher>[^\\]+)",
            RegexOptions.IgnoreCase);
        if (!match.Success)
        {
            return null;
        }

        var root = Path.GetDirectoryName(fullPath);
        while (!string.IsNullOrWhiteSpace(root) && !File.Exists(Path.Combine(root, "AppxManifest.xml")))
        {
            var parent = Path.GetDirectoryName(root);
            if (string.IsNullOrWhiteSpace(parent) || string.Equals(parent, root, StringComparison.OrdinalIgnoreCase))
            {
                root = null;
                break;
            }

            root = parent;
        }

        var appId = "App";
        string? executionAlias = null;
        if (!string.IsNullOrWhiteSpace(root))
        {
            try
            {
                var manifestText = File.ReadAllText(Path.Combine(root, "AppxManifest.xml"));
                var document = XDocument.Parse(manifestText);
                var applications = document
                    .Descendants()
                    .Where(static element => element.Name.LocalName.Equals("Application", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                var exeName = Path.GetFileName(fullPath);
                // Skydive uses the same host with an extra parameter. Always
                // prefer the plain host entry and its environment-aware alias.
                var chosen = applications
                    .Where(app => MatchesManifestExecutable(app.Attribute("Executable")?.Value, exeName))
                    .OrderBy(app => app.Attributes().Any(a => a.Name.LocalName == "Parameters"))
                    .FirstOrDefault()
                    ?? applications.FirstOrDefault();

                if (chosen is not null)
                {
                    var parsedId = chosen.Attribute("Id")?.Value;
                    if (!string.IsNullOrWhiteSpace(parsedId))
                    {
                        appId = parsedId.Trim();
                    }

                    executionAlias = TryExtractExecutionAlias(chosen, exeName);
                }
            }
            catch
            {
            }
        }

        var familyName = $"{match.Groups["name"].Value}_{match.Groups["publisher"].Value}";
        return new PackagedAppIdentity(familyName, appId, executionAlias);
    }

    internal static string? TryResolvePackagedExecutionAliasPath(
        string executablePath,
        string? localAppData = null)
    {
        return TryResolvePackagedExecutionAliasPath(TryParsePackagedAppIdentity(executablePath), localAppData);
    }

    internal static string? TryResolvePackagedExecutionAliasPath(
        PackagedAppIdentity? identity,
        string? localAppData = null)
    {
        if (identity is null || !IsValidExecutionAlias(identity.ExecutionAlias))
        {
            return null;
        }

        var resolvedLocalAppData = string.IsNullOrWhiteSpace(localAppData)
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : localAppData;
        if (string.IsNullOrWhiteSpace(resolvedLocalAppData))
        {
            return null;
        }

        var alias = identity.ExecutionAlias!;
        var candidates = new[]
        {
            Path.Combine(resolvedLocalAppData, "Microsoft", "WindowsApps", identity.FamilyName, alias),
            Path.Combine(resolvedLocalAppData, "Microsoft", "WindowsApps", alias)
        };

        foreach (var candidate in candidates)
        {
            try
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
            }
        }

        return null;
    }

    private static bool MatchesManifestExecutable(string? manifestExecutable, string exeName)
    {
        if (string.IsNullOrWhiteSpace(manifestExecutable))
        {
            return false;
        }

        var normalized = manifestExecutable.Trim().Replace('/', '\\');
        return normalized.EndsWith("\\" + exeName, StringComparison.OrdinalIgnoreCase)
            || normalized.Equals(exeName, StringComparison.OrdinalIgnoreCase);
    }

    private static string? TryExtractExecutionAlias(XElement applicationElement, string exeName)
    {
        var extensions = applicationElement
            .Descendants()
            .Where(static element =>
                element.Name.LocalName.Equals("Extension", StringComparison.OrdinalIgnoreCase)
                && string.Equals(
                    element.Attribute("Category")?.Value?.Trim(),
                    "windows.appExecutionAlias",
                    StringComparison.OrdinalIgnoreCase));

        foreach (var extension in extensions)
        {
            var extensionExecutable = extension.Attribute("Executable")?.Value;
            if (!string.IsNullOrWhiteSpace(extensionExecutable)
                && !MatchesManifestExecutable(extensionExecutable, exeName))
            {
                continue;
            }

            foreach (var aliasElement in extension.Descendants().Where(static element =>
                element.Name.LocalName.Equals("ExecutionAlias", StringComparison.OrdinalIgnoreCase)))
            {
                var candidate = aliasElement.Attribute("Alias")?.Value?.Trim();
                if (IsValidExecutionAlias(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static bool IsValidExecutionAlias(string? alias)
    {
        if (string.IsNullOrWhiteSpace(alias))
        {
            return false;
        }

        var trimmed = alias.Trim();
        if (!trimmed.Equals(alias, StringComparison.Ordinal)
            || trimmed is "." or ".."
            || trimmed.Contains('\\', StringComparison.Ordinal)
            || trimmed.Contains('/', StringComparison.Ordinal)
            || !trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return Path.GetFileName(trimmed).Equals(trimmed, StringComparison.Ordinal);
    }

    private static (string ExecutablePath, string? AppId, string DisplayName) ResolveTargetApplication(
        string? appId,
        string? fallbackTargetPath,
        string? displayName)
    {
        if (!string.IsNullOrWhiteSpace(appId))
        {
            var preset = TargetApplicationCatalog.FindInstalledById(appId);
            if (preset is not null)
            {
                return (preset.ExecutablePath, preset.Id, string.IsNullOrWhiteSpace(displayName) ? preset.Name : displayName);
            }

            if (!string.IsNullOrWhiteSpace(fallbackTargetPath) && File.Exists(fallbackTargetPath))
            {
                var fullFallback = Path.GetFullPath(fallbackTargetPath);
                var resolvedName = string.IsNullOrWhiteSpace(displayName)
                    ? TargetApplicationCatalog.GuessNameFromPath(fullFallback)
                    : displayName;
                return (fullFallback, appId, resolvedName);
            }

            throw new FileNotFoundException($"未找到已安装的应用 ({appId})，请确认应用已安装或重新生成快捷方式。");
        }

        var fullPath = Path.GetFullPath(fallbackTargetPath!);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("未找到目标程序。", fullPath);
        }

        var name = string.IsNullOrWhiteSpace(displayName)
            ? TargetApplicationCatalog.GuessNameFromPath(fullPath)
            : displayName;
        return (fullPath, null, name);
    }

    private static ProcessStartInfo BuildProcessStartInfo(
        string fileName,
        string workingDirectory,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string> environmentVariables)
    {
        var startInfo = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            WorkingDirectory = workingDirectory
        };
        foreach (var arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        foreach (var pair in environmentVariables)
        {
            startInfo.Environment[pair.Key] = pair.Value;
        }

        return startInfo;
    }

    private static int? LaunchTargetProcess(AppLaunchPlan plan, AppLogger logger)
    {
        var targetDirectory = Path.GetDirectoryName(plan.ExecutablePath) ?? AppContext.BaseDirectory;
        var workingDirectory = ProcessProxyLauncher.ResolveAccessibleWorkingDirectory(
            targetDirectory,
            plan.ExecutablePath,
            AppContext.BaseDirectory,
            logger);

        var package = TryParsePackagedAppIdentity(plan.ExecutablePath);
        var aliasPath = TryResolvePackagedExecutionAliasPath(package);
        if (!string.IsNullOrWhiteSpace(aliasPath))
        {
            try
            {
                var aliasStartInfo = BuildProcessStartInfo(
                    aliasPath,
                    workingDirectory,
                    plan.Arguments,
                    plan.EnvironmentVariables);
                logger.Info($"启动目标程序 (MSIX 应用执行别名): {aliasPath} -> {plan.ExecutablePath}");
                using var aliasProcess = Process.Start(aliasStartInfo)
                    ?? throw new InvalidOperationException("目标程序启动失败，Process.Start 返回 false。");
                var aliasPid = aliasProcess.Id;
                logger.Info($"目标程序已启动: pid={aliasPid}");
                return aliasPid;
            }
            catch (Exception aliasError)
            {
                logger.Warn($"通过 MSIX 应用执行别名启动失败，将回退至直接启动: {aliasError.Message}");
            }
        }

        var startInfo = BuildProcessStartInfo(
            plan.ExecutablePath,
            workingDirectory,
            plan.Arguments,
            plan.EnvironmentVariables);

        try
        {
            logger.Info($"启动目标程序: {plan.ExecutablePath}");
            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("目标程序启动失败，Process.Start 返回 false。");
            var pid = process.Id;
            logger.Info($"目标程序已启动: pid={pid}");
            return pid;
        }
        catch (Exception directError) when (plan.IsPackagedApp || package is not null)
        {
            package ??= TryParsePackagedAppIdentity(plan.ExecutablePath);
            if (package is null)
            {
                throw;
            }

            logger.Warn($"直接启动 Store 应用失败，将回退至应用激活 ({package.AppUserModelId}): {directError.Message}");
            try
            {
                var joinedArguments = string.Join(" ", plan.Arguments.Select(FormatActivationArgument));
                var pid = ActivatePackagedApplicationOnSta(package.AppUserModelId, joinedArguments);
                logger.Info($"已通过应用激活启动目标程序: pid={pid}");
                return pid > 0 ? (int)pid : null;
            }
            catch (Exception activationError)
            {
                throw new InvalidOperationException(
                    $"直接启动失败 ({directError.Message})，应用激活也失败 ({activationError.Message})。",
                    directError);
            }
        }
    }

    private static string FormatActivationArgument(string arg)
    {
        if (string.IsNullOrEmpty(arg))
        {
            return "\"\"";
        }

        return arg.Any(char.IsWhiteSpace) || arg.Contains('"', StringComparison.Ordinal)
            ? "\"" + arg.Replace("\"", "\\\"", StringComparison.Ordinal) + "\""
            : arg;
    }

    private static uint ActivatePackagedApplicationOnSta(string appUserModelId, string arguments)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            return ActivatePackagedApplication(appUserModelId, arguments);
        }

        uint processId = 0;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                processId = ActivatePackagedApplication(appUserModelId, arguments);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        })
        {
            IsBackground = true
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
        {
            throw failure;
        }

        return processId;
    }

    private static uint ActivatePackagedApplication(string appUserModelId, string arguments)
    {
        var manager = (IApplicationActivationManager)new ApplicationActivationManager();
        try
        {
            manager.ActivateApplication(appUserModelId, arguments, 0, out var processId);
            return processId;
        }
        finally
        {
            if (Marshal.IsComObject(manager))
            {
                Marshal.FinalReleaseComObject(manager);
            }
        }
    }

    private static void RunOptionalDbHubHook()
    {
        try
        {
            if (!File.Exists(OptionalDbHubScriptPath))
            {
                return;
            }

            var startInfo = new ProcessStartInfo("cmd.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Path.GetDirectoryName(OptionalDbHubScriptPath) ?? AppContext.BaseDirectory
            };
            startInfo.ArgumentList.Add("/d");
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add(OptionalDbHubScriptPath);

            using var process = Process.Start(startInfo);
            process?.WaitForExit(5000);
        }
        catch
        {
        }
    }

    private static void EnsureCoworkVmServiceRunning(AppLogger logger)
    {
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            const uint ScManagerConnect = 0x0001;
            const uint ServiceQueryStatus = 0x0004;
            const uint ServiceStart = 0x0010;
            const uint ServiceStopped = 0x00000001;
            const uint ServiceRunning = 0x00000004;

            var scm = OpenSCManagerW(null, null, ScManagerConnect);
            if (scm == IntPtr.Zero)
            {
                return;
            }

            try
            {
                var service = OpenServiceW(scm, "CoworkVMService", ServiceQueryStatus | ServiceStart);
                if (service == IntPtr.Zero)
                {
                    service = OpenServiceW(scm, "CoworkVMService", ServiceQueryStatus);
                    if (service == IntPtr.Zero)
                    {
                        return;
                    }
                }

                try
                {
                    if (!QueryServiceStatus(service, out var status))
                    {
                        return;
                    }

                    if (status.dwCurrentState == ServiceRunning)
                    {
                        return;
                    }

                    if (status.dwCurrentState == ServiceStopped)
                    {
                        if (!StartServiceW(service, 0, IntPtr.Zero))
                        {
                            var startInfo = new ProcessStartInfo("sc.exe")
                            {
                                UseShellExecute = false,
                                CreateNoWindow = true,
                                WindowStyle = ProcessWindowStyle.Hidden
                            };
                            startInfo.ArgumentList.Add("start");
                            startInfo.ArgumentList.Add("CoworkVMService");
                            using var proc = Process.Start(startInfo);
                            proc?.WaitForExit(3000);
                        }
                    }

                    var deadline = Environment.TickCount64 + 10000;
                    while (Environment.TickCount64 < deadline)
                    {
                        if (QueryServiceStatus(service, out status) && status.dwCurrentState == ServiceRunning)
                        {
                            return;
                        }

                        Thread.Sleep(250);
                    }
                }
                finally
                {
                    CloseServiceHandle(service);
                }
            }
            finally
            {
                CloseServiceHandle(scm);
            }
        }
        catch (Exception ex)
        {
            logger.Warn($"检查 CoworkVMService 状态失败（已忽略）: {ex.Message}");
        }
    }

    private static void RestartUnproxiedCindyProcesses(AppLogger logger)
    {
        var processes = Process.GetProcessesByName("Cindy");
        if (processes.Length == 0)
        {
            return;
        }

        try
        {
            var hasProxiedInstance = false;
            foreach (var process in processes)
            {
                var commandLine = TryGetProcessCommandLine(process);
                if (!string.IsNullOrWhiteSpace(commandLine)
                    && commandLine.Contains("--proxy-server=", StringComparison.OrdinalIgnoreCase))
                {
                    hasProxiedInstance = true;
                    break;
                }
            }

            if (hasProxiedInstance)
            {
                return;
            }

            logger.Info("检测到未带代理参数的 Cindy 实例，将先关闭后以代理参数重启。");
            foreach (var process in processes)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill();
                    }
                }
                catch
                {
                }
            }

            for (var i = 0; i < 20; i++)
            {
                var remaining = Process.GetProcessesByName("Cindy");
                var anyAlive = remaining.Length > 0;
                foreach (var p in remaining)
                {
                    p.Dispose();
                }

                if (!anyAlive)
                {
                    break;
                }

                Thread.Sleep(200);
            }
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }
    }

    internal static string? TryGetProcessCommandLine(Process process)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            var handle = process.Handle;
            var bufferSize = 1024;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var buffer = Marshal.AllocHGlobal(bufferSize);
                try
                {
                    var status = NtQueryInformationProcess(
                        handle,
                        ProcessCommandLineInformation,
                        buffer,
                        bufferSize,
                        out var returnLength);
                    if (status == StatusInfoLengthMismatch || status == StatusBufferTooSmall)
                    {
                        bufferSize = Math.Max(bufferSize * 2, returnLength + 16);
                        continue;
                    }

                    if (status < 0)
                    {
                        return null;
                    }

                    var unicode = Marshal.PtrToStructure<UnicodeString>(buffer);
                    if (unicode.Buffer == IntPtr.Zero || unicode.Length == 0)
                    {
                        return string.Empty;
                    }

                    return Marshal.PtrToStringUni(unicode.Buffer, unicode.Length / 2);
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
        }
        catch
        {
        }

        return null;
    }

    private static AppLogger CreateLauncherLogger()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var logDirectory = string.IsNullOrWhiteSpace(localAppData)
            ? Path.Combine(AppContext.BaseDirectory, "logs")
            : Path.Combine(localAppData, "EasyProxy", "logs");
        return AppLogger.CreateForLaunch(logDirectory);
    }

    private static string ReadRequiredOptionValue(string[] args, ref int index, string optionName)
    {
        if (index + 1 >= args.Length)
        {
            throw new CommandLineException($"{optionName} 需要一个值。");
        }

        index++;
        return args[index];
    }

    private static void TryShowWarningPopup(string message)
    {
        try
        {
            MessageBox.Show(message, "EasyProxy", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch
        {
        }
    }

    private static void PrintHelp()
    {
        Console.WriteLine(
            """
            EasyProxy launch - 动态解析最新应用路径并注入代理启动

            用法:
              EasyProxy launch --app <id> [--mode ask|normal|skydive] [--target <fallbackExe>] [--proxy URI] [--config app-proxy.json] [--no-popup] [-- <应用参数>...]
              EasyProxy launch --target <exe> [--name <显示名>] [--proxy URI] [--config app-proxy.json] [--no-popup] [-- <应用参数>...]

            说明:
              每次启动时自动定位应用最新版 exe、刷新本地缓存图标、同步代理配置、
              自愈 Antigravity shim/IDE 补丁与 CloudCode relay，无需在应用更新后重新生成快捷方式。
              当 --app chatgpt 且本机安装了 Skydive 组件时，默认弹出模式选择（1. 普通应用 / 2. Skydive 模式）；
              也可用 --mode normal 或 --mode skydive 直接指定。
            """);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(IntPtr hService, out ServiceStatus lpServiceStatus);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartServiceW(IntPtr hService, int dwNumServiceArgs, IntPtr lpServiceArgVectors);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        IntPtr processHandle,
        int processInformationClass,
        IntPtr processInformation,
        int processInformationLength,
        out int returnLength);

    [ComImport]
    [Guid("2e941141-7f97-4756-ba1d-9decde894a3d")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationActivationManager
    {
        IntPtr ActivateApplication(
            [In, MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
            [In, MarshalAs(UnmanagedType.LPWStr)] string arguments,
            [In] int options,
            [Out] out uint processId);
    }

    [ComImport]
    [Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C")]
    private class ApplicationActivationManager
    {
    }
}
