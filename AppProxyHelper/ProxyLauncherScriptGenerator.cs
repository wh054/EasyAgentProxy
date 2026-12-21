using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace AppProxyHelper;

internal sealed record ShortcutSpecification(
    string ShortcutName,
    string TargetPath,
    string Arguments,
    string WorkingDirectory,
    string IconLocation,
    string? AppId);

internal static class ProxyLauncherScriptGenerator
{
    public static string GetDefaultOutputDirectory()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrWhiteSpace(localAppData)
            ? Environment.CurrentDirectory
            : Path.Combine(localAppData, "EasyProxy", "Launchers");
    }

    public static IReadOnlyList<string> CreateScripts(
        TargetApplicationPreset app,
        string proxyUri,
        string? outputDirectory = null,
        string? configPath = null)
    {
        // Multiple entry points can share one executable (ChatGPT and Skydive).
        return CreateScripts(app.ExecutablePath, app.Name, proxyUri, outputDirectory,
            configPath: configPath, appId: app.Id);
    }

    public static IReadOnlyList<string> CreateScripts(
        string executablePath,
        string displayName,
        string proxyUri,
        string? outputDirectory = null,
        bool createShortcuts = true,
        string? configPath = null,
        bool persistSettings = true,
        string? iconsDirectory = null,
        string? appId = null)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            throw new InvalidOperationException("目标 exe 不能为空。");
        }

        var fullExecutablePath = Path.GetFullPath(executablePath);
        if (!File.Exists(fullExecutablePath))
        {
            throw new FileNotFoundException("目标 exe 不存在。", fullExecutablePath);
        }

        var isSteam = TargetApplicationCatalog.IsSteamExecutable(fullExecutablePath);
        if (isSteam)
        {
            SteamProxyCli.ValidateProxyUri(proxyUri);
        }

        var profile = ProxyEnvironmentProfile.Create(proxyUri);
        if (!ProxyEndpoint.IsSupportedScheme(profile.Endpoint.Scheme))
        {
            throw new InvalidOperationException("proxyUri 只支持 http、https、socks 或 socks5。");
        }

        if (persistSettings)
        {
            LauncherProfileStore.Save(proxyUri, configPath: configPath);
        }

        var kind = AppProxyLauncher.ClassifyApp(fullExecutablePath, appId, displayName);
        appId ??= AppProxyLauncher.GetCanonicalAppId(kind);

        if (!isSteam)
        {
            PrepareNonSteamAppState(fullExecutablePath, displayName, profile, kind);
        }

        var iconKey = ShortcutIconCache.GetIconKey(appId, fullExecutablePath, displayName);
        var iconLocation = ShortcutIconCache.EnsureIconCached(fullExecutablePath, iconKey, iconsDirectory);

        var (helperExecutablePath, helperAssemblyPath) = ResolveLauncherHelperCommand();
        var includeFallbackTarget = ShouldIncludeFallbackTarget(appId, fullExecutablePath);
        var spec = BuildShortcutSpecification(
            fullExecutablePath,
            displayName,
            helperExecutablePath,
            helperAssemblyPath,
            iconLocation,
            appId,
            configPath,
            includeFallbackTarget);

        var createdShortcuts = new List<string>();
        if (!string.IsNullOrWhiteSpace(outputDirectory))
        {
            var resolvedOutputDirectory = Path.GetFullPath(outputDirectory);
            Directory.CreateDirectory(resolvedOutputDirectory);
            var shortcutPath = Path.Combine(resolvedOutputDirectory, spec.ShortcutName);
            if (TryWriteShortcut(shortcutPath, spec.TargetPath, spec.Arguments, spec.WorkingDirectory, spec.IconLocation))
            {
                createdShortcuts.Add(shortcutPath);
            }
        }
        else if (createShortcuts)
        {
            createdShortcuts.AddRange(WriteStandardShortcuts(spec));
        }

        if (createShortcuts && string.IsNullOrWhiteSpace(outputDirectory))
        {
            RemoveShortcuts("Codex-Proxy.lnk");
            if (kind == TargetAppKind.ChatGpt && !string.Equals(appId, "skydive", StringComparison.OrdinalIgnoreCase))
            {
                RemoveShortcuts("Skydive-Proxy.lnk");
            }
        }

        return createdShortcuts;
    }

    public static IReadOnlyList<string> CreateScriptsForInstalledApps(
        string proxyUri,
        string? outputDirectory = null,
        string? configPath = null)
    {
        var scripts = new List<string>();
        foreach (var app in TargetApplicationCatalog.FindInstalled())
        {
            scripts.AddRange(CreateScripts(app, proxyUri, outputDirectory, configPath));
        }

        return scripts;
    }

    internal static ShortcutSpecification BuildShortcutSpecification(
        string executablePath,
        string displayName,
        string helperExecutablePath,
        string? helperAssemblyPath,
        string iconLocation,
        string? appId = null,
        string? configPath = null,
        bool includeFallbackTarget = false)
    {
        var fullExecutablePath = Path.GetFullPath(executablePath);
        var resolvedAppId = appId ?? AppProxyLauncher.GetCanonicalAppId(
            AppProxyLauncher.ClassifyApp(fullExecutablePath, appId: null, displayName));
        var shortcutName = GetShortcutName(fullExecutablePath, displayName, resolvedAppId)
            ?? MakeSafeFileName(Path.GetFileNameWithoutExtension(fullExecutablePath) + "-Proxy") + ".lnk";

        var args = new List<string>();
        if (!string.IsNullOrWhiteSpace(helperAssemblyPath))
        {
            args.Add(QuoteArgument(helperAssemblyPath));
        }

        if (string.Equals(resolvedAppId, "skydive", StringComparison.OrdinalIgnoreCase))
        {
            // Method 2 desktop entry: start narrow Skydive.exe WinDivert interception in tray mode,
            // allowing users to open Skydive directly from the ChatGPT sidebar without restarting ChatGPT.
            args.Add("skydive");
            args.Add("start");
            args.Add("--tray");
        }
        else
        {
            args.Add("launch");
            if (!string.IsNullOrWhiteSpace(resolvedAppId))
            {
                args.Add("--app");
                args.Add(resolvedAppId);
                if (includeFallbackTarget)
                {
                    args.Add("--target");
                    args.Add(QuoteArgument(fullExecutablePath));
                }
            }
            else
            {
                args.Add("--target");
                args.Add(QuoteArgument(fullExecutablePath));
                if (!string.IsNullOrWhiteSpace(displayName))
                {
                    args.Add("--name");
                    args.Add(QuoteArgument(displayName));
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(configPath))
        {
            args.Add("--config");
            args.Add(QuoteArgument(Path.GetFullPath(configPath)));
        }

        var workingDirectory = Path.GetDirectoryName(helperExecutablePath) ?? string.Empty;
        return new ShortcutSpecification(
            shortcutName,
            helperExecutablePath,
            string.Join(" ", args),
            workingDirectory,
            iconLocation,
            resolvedAppId);
    }

    internal static (string ExecutablePath, string? AssemblyPath) ResolveLauncherHelperCommand()
    {
        var processPath = Environment.ProcessPath;
        var assemblyPath = typeof(ProxyLauncherScriptGenerator).Assembly.Location;
        if (!string.IsNullOrWhiteSpace(processPath)
            && Path.GetFileName(processPath).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(assemblyPath))
        {
            // Retain the exact SDK host, including a repository-local runtime which an apphost
            // might not discover when no matching global .NET runtime is installed.
            return (processPath, assemblyPath);
        }

        if (!string.IsNullOrWhiteSpace(processPath)
            && Path.GetFileName(processPath).Equals("EasyProxy.exe", StringComparison.OrdinalIgnoreCase))
        {
            return (processPath, null);
        }

        if (!string.IsNullOrWhiteSpace(assemblyPath))
        {
            var appHostPath = Path.ChangeExtension(assemblyPath, ".exe");
            if (File.Exists(appHostPath))
            {
                return (appHostPath, null);
            }

            var dotnetPath = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
            if (!string.IsNullOrWhiteSpace(dotnetPath) && File.Exists(dotnetPath))
            {
                return (dotnetPath, assemblyPath);
            }
        }

        var baseDirectoryExe = Path.Combine(AppContext.BaseDirectory, "EasyProxy.exe");
        if (File.Exists(baseDirectoryExe))
        {
            return (baseDirectoryExe, null);
        }

        throw new InvalidOperationException("无法定位 EasyProxy 启动程序，请从完整的 EasyProxy 程序目录运行后重新生成快捷方式。");
    }

    internal static string? GetShortcutName(string executablePath, string displayName, string? appId = null)
    {
        if (string.Equals(appId, "skydive", StringComparison.OrdinalIgnoreCase))
        {
            return "Skydive-Proxy.lnk";
        }

        if (TargetApplicationCatalog.IsSteamExecutable(executablePath))
        {
            return "Steam-Proxy.lnk";
        }

        if (AntigravityCloudCodeRelay.IsAntigravityExecutable(executablePath))
        {
            return "Antigravity-Proxy.lnk";
        }

        if (IsAntigravityIdeExecutable(executablePath, displayName))
        {
            return "Antigravity IDE-Proxy.lnk";
        }

        if (IsCursorExecutable(executablePath, displayName))
        {
            return "Cursor-Proxy.lnk";
        }

        if (IsChatGptExecutable(executablePath, displayName))
        {
            return "ChatGPT-Proxy.lnk";
        }

        if (IsClaudeExecutable(executablePath, displayName))
        {
            return "Claude-Proxy.lnk";
        }

        if (IsCindyExecutable(executablePath, displayName))
        {
            return "Cindy-Proxy.lnk";
        }

        return string.IsNullOrWhiteSpace(displayName)
            ? null
            : MakeSafeFileName(displayName + "-Proxy") + ".lnk";
    }

    internal static string RebaseLocalAppDataPath(string path, string? interactiveLocalAppData)
    {
        if (string.IsNullOrWhiteSpace(interactiveLocalAppData))
        {
            return path;
        }

        var marker = Path.DirectorySeparatorChar + Path.Combine("AppData", "Local") + Path.DirectorySeparatorChar;
        var markerIndex = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (markerIndex < 0)
        {
            return path;
        }

        var suffix = path[(markerIndex + marker.Length)..];
        return Path.Combine(interactiveLocalAppData, suffix);
    }

    private static void PrepareNonSteamAppState(
        string fullExecutablePath,
        string displayName,
        ProxyEnvironmentProfile profile,
        TargetAppKind kind)
    {
        var usesAntigravityRelay = AntigravityCloudCodeRelay.UsesCloudCodeRelay(fullExecutablePath);
        var antigravityRelayUrl = usesAntigravityRelay
            ? AntigravityCloudCodeRelay.RelayUrl
            : null;
        if (antigravityRelayUrl is not null)
        {
            AntigravityCloudCodeRelay.WriteSharedRelayScript();
        }

        string? antigravityIdeLanguageServerPath = null;
        if (kind == TargetAppKind.AntigravityIde)
        {
            var ideBinDirectory = Path.Combine(
                Path.GetDirectoryName(fullExecutablePath) ?? string.Empty,
                "resources",
                "app",
                "extensions",
                "antigravity",
                "bin",
                "language_server_windows_x64.exe");
            if (File.Exists(ideBinDirectory))
            {
                antigravityIdeLanguageServerPath = AntigravityLanguageServerShim.InstallForAntigravityIde(fullExecutablePath);
            }
        }

        KnownEditorProxySettings.WriteForExecutable(
            fullExecutablePath,
            profile.HttpProxyUri,
            antigravityRelayUrl,
            antigravityIdeLanguageServerPath);

        if (kind == TargetAppKind.Antigravity)
        {
            var languageServerPath = Path.Combine(
                Path.GetDirectoryName(fullExecutablePath) ?? string.Empty,
                "resources",
                "bin",
                "language_server.exe");
            var shimPath = AntigravityLanguageServerShim.GetCurrentExecutablePath();
            if (!string.IsNullOrWhiteSpace(shimPath) && File.Exists(languageServerPath))
            {
                AntigravityLanguageServerShim.InstallForAntigravity(fullExecutablePath, shimPath);
            }
        }

        if (kind == TargetAppKind.ChatGpt || IsChatGptExecutable(fullExecutablePath, displayName))
        {
            KnownEditorProxySettings.WriteCodexDotEnv(profile);
        }
    }

    private static bool ShouldIncludeFallbackTarget(string? appId, string fullExecutablePath)
    {
        if (string.IsNullOrWhiteSpace(appId))
        {
            return true;
        }

        var installed = TargetApplicationCatalog.FindInstalledById(appId);
        return installed is null
            || !string.Equals(
                Path.GetFullPath(installed.ExecutablePath),
                fullExecutablePath,
                StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<string> WriteStandardShortcuts(ShortcutSpecification spec)
    {
        var written = new List<string>();
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        var interactiveLocalAppData = FindInteractiveLocalAppData(desktop);
        var targetPath = RebaseLocalAppDataPath(spec.TargetPath, interactiveLocalAppData);
        var iconLocation = RebaseIconLocation(spec.IconLocation, interactiveLocalAppData);
        var workingDirectory = Path.GetDirectoryName(targetPath) ?? spec.WorkingDirectory;

        foreach (var shortcutPath in new[]
        {
            string.IsNullOrWhiteSpace(desktop) ? null : Path.Combine(desktop, spec.ShortcutName),
            string.IsNullOrWhiteSpace(programs) ? null : Path.Combine(programs, spec.ShortcutName)
        })
        {
            if (string.IsNullOrWhiteSpace(shortcutPath))
            {
                continue;
            }

            if (TryWriteShortcut(shortcutPath, targetPath, spec.Arguments, workingDirectory, iconLocation))
            {
                written.Add(shortcutPath);
            }
        }

        return written;
    }

    private static string RebaseIconLocation(string iconLocation, string? interactiveLocalAppData)
    {
        if (string.IsNullOrWhiteSpace(interactiveLocalAppData))
        {
            return iconLocation;
        }

        var commaIndex = iconLocation.LastIndexOf(',');
        if (commaIndex <= 0)
        {
            return RebaseLocalAppDataPath(iconLocation, interactiveLocalAppData);
        }

        var pathPart = iconLocation[..commaIndex];
        var suffix = iconLocation[commaIndex..];
        return RebaseLocalAppDataPath(pathPart, interactiveLocalAppData) + suffix;
    }

    private static string? FindInteractiveLocalAppData(string desktopDirectory)
    {
        if (string.IsNullOrWhiteSpace(desktopDirectory))
        {
            return null;
        }

        DirectoryInfo? directory;
        try
        {
            directory = new DirectoryInfo(desktopDirectory);
        }
        catch
        {
            return null;
        }

        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "AppData", "Local");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        return null;
    }

    private static void RemoveShortcuts(string shortcutName)
    {
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        foreach (var directory in new[] { desktop, programs })
        {
            if (!string.IsNullOrWhiteSpace(directory))
            {
                TryDeleteGeneratedFile(Path.Combine(directory, shortcutName));
            }
        }
    }

    private static void TryDeleteGeneratedFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static string QuoteArgument(string value)
    {
        return "\"" + value.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
    }

    private static string MakeSafeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            builder.Append(invalid.Contains(ch) ? '_' : ch);
        }

        return builder.ToString();
    }

    private static bool IsCursorExecutable(string executablePath, string displayName)
    {
        return Path.GetFileNameWithoutExtension(executablePath).Equals("Cursor", StringComparison.OrdinalIgnoreCase)
            || displayName.Contains("Cursor", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAntigravityIdeExecutable(string executablePath, string displayName)
    {
        return Path.GetFileName(executablePath).Equals("Antigravity IDE.exe", StringComparison.OrdinalIgnoreCase)
            || displayName.Contains("Antigravity IDE", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsChatGptExecutable(string executablePath, string displayName)
    {
        var fileName = Path.GetFileNameWithoutExtension(executablePath);
        return fileName.Equals("Codex", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("ChatGPT", StringComparison.OrdinalIgnoreCase)
            || executablePath.Contains("OpenAI.Codex", StringComparison.OrdinalIgnoreCase)
            || displayName.Contains("ChatGPT", StringComparison.OrdinalIgnoreCase)
            || displayName.Contains("Codex", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsClaudeExecutable(string executablePath, string displayName)
    {
        return Path.GetFileNameWithoutExtension(executablePath).Equals("claude", StringComparison.OrdinalIgnoreCase)
            || executablePath.Contains("Claude", StringComparison.OrdinalIgnoreCase)
            || displayName.Contains("Claude", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCindyExecutable(string executablePath, string displayName)
    {
        return Path.GetFileNameWithoutExtension(executablePath).Equals("Cindy", StringComparison.OrdinalIgnoreCase)
            || displayName.Contains("Cindy", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryWriteShortcut(
        string shortcutPath,
        string targetPath,
        string arguments,
        string workingDirectory,
        string iconLocation)
    {
        object? shell = null;
        object? shortcut = null;
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null)
            {
                return false;
            }

            shell = Activator.CreateInstance(shellType);
            if (shell is null)
            {
                return false;
            }

            shortcut = shellType.InvokeMember(
                "CreateShortcut",
                BindingFlags.InvokeMethod,
                binder: null,
                target: shell,
                args: new object[] { shortcutPath });
            if (shortcut is null)
            {
                return false;
            }

            var shortcutType = shortcut.GetType();
            shortcutType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { targetPath });
            shortcutType.InvokeMember("Arguments", BindingFlags.SetProperty, null, shortcut, new object[] { arguments });
            shortcutType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, new object[] { workingDirectory });
            shortcutType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut, new object[] { iconLocation });
            shortcutType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, Array.Empty<object>());
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            ReleaseComObject(shortcut);
            ReleaseComObject(shell);
        }
    }

    private static void ReleaseComObject(object? value)
    {
        if (value is not null && Marshal.IsComObject(value))
        {
            Marshal.FinalReleaseComObject(value);
        }
    }
}
