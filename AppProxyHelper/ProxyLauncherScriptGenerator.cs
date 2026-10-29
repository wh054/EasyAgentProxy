using System.Text;
using System.Reflection;
using System.Runtime.InteropServices;

namespace AppProxyHelper;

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
        string executablePath,
        string displayName,
        string proxyUri,
        string? outputDirectory = null,
        bool createShortcuts = true)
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

        if (isSteam)
        {
            return CreateSteamScripts(fullExecutablePath, profile, outputDirectory, createShortcuts);
        }

        var directory = string.IsNullOrWhiteSpace(outputDirectory)
            ? GetDefaultOutputDirectory(fullExecutablePath, displayName)
            : Path.GetFullPath(outputDirectory);
        try
        {
            Directory.CreateDirectory(directory);
        }
        catch (Exception ex) when (string.IsNullOrWhiteSpace(outputDirectory) && (ex is UnauthorizedAccessException or IOException))
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
            {
                throw;
            }

            directory = Path.Combine(localAppData, "EasyProxy", MakeSafeFileName(displayName));
            Directory.CreateDirectory(directory);
        }

        var isAntigravity = AntigravityCloudCodeRelay.IsAntigravityExecutable(fullExecutablePath);
        var usesAntigravityRelay = AntigravityCloudCodeRelay.UsesCloudCodeRelay(fullExecutablePath);
        var antigravityRelayUrl = usesAntigravityRelay
            ? AntigravityCloudCodeRelay.RelayUrl
            : null;
        var relayScriptPath = antigravityRelayUrl is null
            ? null
            : AntigravityCloudCodeRelay.WriteSharedRelayScript();
        var antigravityIdeLanguageServerPath = AntigravityCloudCodeRelay.IsAntigravityIdeExecutable(fullExecutablePath)
            ? AntigravityLanguageServerShim.InstallForAntigravityIde(fullExecutablePath)
            : null;
        KnownEditorProxySettings.WriteForExecutable(
            fullExecutablePath,
            profile.HttpProxyUri,
            antigravityRelayUrl,
            antigravityIdeLanguageServerPath);
        if (isAntigravity)
        {
            var shimPath = AntigravityLanguageServerShim.GetCurrentExecutablePath();
            if (!string.IsNullOrWhiteSpace(shimPath))
            {
                AntigravityLanguageServerShim.InstallForAntigravity(fullExecutablePath, shimPath);
            }
        }

        var isChatGpt = IsChatGptExecutable(fullExecutablePath, displayName);
        var isClaude = IsClaudeExecutable(fullExecutablePath, displayName);
        if (isChatGpt)
        {
            // Store activation does not inherit this launcher's environment.
            // ChatGPT desktop and its app-server load durable values from CODEX_HOME/.env.
            KnownEditorProxySettings.WriteCodexDotEnv(profile);
        }

        if (isChatGpt || isClaude)
        {
            WritePackagedAppLaunchHelper(directory);
        }

        var scripts = new List<string>();
        var proxyScriptPath = WriteLauncherVariant(
            directory,
            GetLauncherScriptName(fullExecutablePath, displayName),
            fullExecutablePath,
            profile,
            relayScriptPath,
            isAntigravity,
            isChatGpt,
            isClaude);
        scripts.Add(proxyScriptPath);
        if (createShortcuts)
        {
            PointShortcutsToScript(
                fullExecutablePath,
                displayName,
                Path.ChangeExtension(proxyScriptPath, ".vbs"));
        }

        RemoveLegacyCodexLauncher(directory, createShortcuts);
        return scripts;
    }

    private static string WriteLauncherVariant(
        string directory,
        string scriptName,
        string executablePath,
        ProxyEnvironmentProfile profile,
        string? antigravityRelayScriptPath,
        bool includeAntigravityLanguageServerShim,
        bool resolveChatGptAtLaunch,
        bool resolveClaudeAtLaunch)
    {
        var scriptPath = Path.Combine(directory, scriptName);
        var hiddenLauncherPath = Path.ChangeExtension(scriptPath, ".vbs");
        File.WriteAllText(
            scriptPath,
            BuildScript(
                executablePath,
                profile,
                antigravityRelayScriptPath,
                includeAntigravityLanguageServerShim,
                resolveChatGptAtLaunch,
                resolveClaudeAtLaunch),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.WriteAllText(
            hiddenLauncherPath,
            BuildHiddenLauncherScript(scriptPath),
            Encoding.ASCII);
        return scriptPath;
    }

    private static IReadOnlyList<string> CreateSteamScripts(
        string executablePath,
        ProxyEnvironmentProfile profile,
        string? outputDirectory,
        bool createShortcuts)
    {
        var (helperExecutablePath, helperAssemblyPath) = ResolveSteamHelperCommand();
        var script = BuildSteamScript(executablePath, profile, helperExecutablePath, helperAssemblyPath);
        var useDefaultDirectory = string.IsNullOrWhiteSpace(outputDirectory);
        var directory = useDefaultDirectory
            ? GetDefaultOutputDirectory(executablePath, "Steam")
            : Path.GetFullPath(outputDirectory!);

        string WriteScripts(string destination)
        {
            Directory.CreateDirectory(destination);
            var scriptPath = Path.Combine(destination, "SteamProxy.cmd");
            var hiddenLauncherPath = Path.ChangeExtension(scriptPath, ".vbs");
            File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.WriteAllText(hiddenLauncherPath, BuildSteamHiddenLauncherScript(), Encoding.Unicode);
            if (createShortcuts)
            {
                PointShortcutsToScript(executablePath, "Steam", hiddenLauncherPath);
            }

            return scriptPath;
        }

        try
        {
            return new[] { WriteScripts(directory) };
        }
        catch (Exception ex) when (useDefaultDirectory && (ex is UnauthorizedAccessException or IOException))
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
            {
                throw;
            }

            return new[] { WriteScripts(Path.Combine(localAppData, "EasyProxy", "Steam")) };
        }
    }

    internal static string BuildSteamScript(
        string executablePath,
        ProxyEnvironmentProfile profile,
        string helperExecutablePath,
        string? helperAssemblyPath = null)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(executablePath))
            ?? throw new InvalidOperationException("无法确定 Steam 安装目录。");
        var proxyUri = profile.Endpoint.ToUriString();
        SteamProxyCli.ValidateProxyUri(proxyUri);
        foreach (var value in new[] { executablePath, directory, proxyUri, helperExecutablePath, helperAssemblyPath })
        {
            if (value?.Any(character => character is '"' or '\r' or '\n' or '\0') == true)
            {
                throw new InvalidOperationException("Steam 启动参数不能包含引号或换行控制字符。");
            }
        }

        var assemblyLine = helperAssemblyPath is null
            ? ""
            : $"set \"EASYPROXY_STEAM_ASSEMBLY={EscapeSetValue(helperAssemblyPath)}\"{Environment.NewLine}";
        var assemblyArgument = helperAssemblyPath is null ? "" : "\"%EASYPROXY_STEAM_ASSEMBLY%\" ";
        // Quoted SET values protect CMD metacharacters; percent signs are doubled at generation,
        // and delayed expansion is disabled so literal exclamation marks survive both parsing stages.
        return "@echo off" + Environment.NewLine
            + "setlocal EnableExtensions DisableDelayedExpansion" + Environment.NewLine
            + "chcp 65001 >nul" + Environment.NewLine
            + $"set \"EASYPROXY_STEAM_HELPER={EscapeSetValue(helperExecutablePath)}\"" + Environment.NewLine
            + assemblyLine
            + $"set \"EASYPROXY_STEAM_TARGET={EscapeSetValue(executablePath)}\"" + Environment.NewLine
            + $"set \"EASYPROXY_STEAM_DIRECTORY={EscapeSetValue(directory)}\"" + Environment.NewLine
            + $"set \"EASYPROXY_STEAM_PROXY={EscapeSetValue(proxyUri)}\"" + Environment.NewLine
            + "cd /d \"%EASYPROXY_STEAM_DIRECTORY%\"" + Environment.NewLine
            + "if errorlevel 1 exit /b 1" + Environment.NewLine
            + "\"%EASYPROXY_STEAM_HELPER%\" " + assemblyArgument
            + "steam launch --target \"%EASYPROXY_STEAM_TARGET%\" --proxy \"%EASYPROXY_STEAM_PROXY%\"" + Environment.NewLine
            + "exit /b %ERRORLEVEL%" + Environment.NewLine;
    }

    private static (string ExecutablePath, string? AssemblyPath) ResolveSteamHelperCommand()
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

        throw new InvalidOperationException("无法定位 EasyProxy 启动程序，请从完整的 EasyProxy 程序目录运行后重新生成 Steam 入口。");
    }

    internal static string GetDefaultOutputDirectory(string executablePath, string displayName)
    {
        if (IsCindyExecutable(executablePath, displayName))
        {
            var cindyLocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(cindyLocalAppData))
            {
                return Path.Combine(cindyLocalAppData, "EasyProxy", "Cindy");
            }
        }

        if ((IsChatGptExecutable(executablePath, displayName) || IsClaudeExecutable(executablePath, displayName))
            && TryGetWindowsAppPackageLocalCache(executablePath, out var appDirectory))
        {
            return Path.Combine(appDirectory, "EasyProxy");
        }

        var executableDirectory = Path.GetDirectoryName(executablePath);
        if (!string.IsNullOrWhiteSpace(executableDirectory)
            && !IsWindowsAppsPath(executableDirectory))
        {
            return Path.Combine(executableDirectory, "EasyProxy");
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrWhiteSpace(localAppData)
            ? Environment.CurrentDirectory
            : Path.Combine(localAppData, "EasyProxy", MakeSafeFileName(displayName));
    }

    private static string GetLauncherScriptName(string executablePath, string displayName)
    {
        if (TargetApplicationCatalog.IsSteamExecutable(executablePath))
        {
            return "SteamProxy.cmd";
        }

        if (AntigravityCloudCodeRelay.IsAntigravityExecutable(executablePath))
        {
            return "AntigravityProxy.cmd";
        }

        if (IsAntigravityIdeExecutable(executablePath, displayName))
        {
            return "AntigravityIDEProxy.cmd";
        }

        if (IsCursorExecutable(executablePath, displayName))
        {
            return "CursorProxy.cmd";
        }

        if (IsChatGptExecutable(executablePath, displayName))
        {
            return "ChatGPTProxy.cmd";
        }

        if (IsClaudeExecutable(executablePath, displayName))
        {
            return "ClaudeProxy.cmd";
        }

        if (IsCindyExecutable(executablePath, displayName))
        {
            return "CindyProxy.cmd";
        }

        return MakeSafeFileName($"{displayName}Proxy.cmd");
    }

    public static IReadOnlyList<string> CreateScriptsForInstalledApps(
        string proxyUri,
        string? outputDirectory = null)
    {
        var scripts = new List<string>();
        foreach (var app in TargetApplicationCatalog.FindInstalled())
        {
            scripts.AddRange(CreateScripts(
                app.ExecutablePath,
                app.Name,
                proxyUri,
                outputDirectory));
        }

        return scripts;
    }

    internal static string BuildScript(
        string executablePath,
        ProxyEnvironmentProfile profile,
        string? antigravityRelayScriptPath,
        bool includeAntigravityLanguageServerShim,
        bool resolveChatGptAtLaunch,
        bool resolveClaudeAtLaunch)
    {
        var isCindy = IsCindyExecutable(executablePath, string.Empty);
        var chromiumProxyUri = resolveClaudeAtLaunch || isCindy
            ? profile.HttpProxyUri
            : profile.ChromiumProxyUri;
        var arguments = ConfigLoader.BuildDefaultChromiumProxyArguments(chromiumProxyUri)
            .Select(EscapeCommandArgument);
        var joinedArguments = string.Join(" ", arguments);
        var proxyEnvironmentVariables = resolveClaudeAtLaunch || isCindy
            ? profile.GetHttpProxyEnvironmentVariables()
            : profile.GetEnvironmentVariables();
        if (Path.GetFileName(executablePath).Equals("Cursor.exe", StringComparison.OrdinalIgnoreCase))
        {
            proxyEnvironmentVariables = proxyEnvironmentVariables.Concat(
                new[] { new KeyValuePair<string, string>("NODE_USE_ENV_PROXY", "1") });
        }
        var environmentLines = string.Join(
            Environment.NewLine,
            proxyEnvironmentVariables
                .Select(pair => "set \"" + pair.Key + "=" + EscapeSetValue(pair.Value) + "\""));
        var preLaunchLines = string.IsNullOrWhiteSpace(antigravityRelayScriptPath)
            ? string.Empty
            : Environment.NewLine + BuildAntigravityRelayLaunchLine(
                executablePath,
                antigravityRelayScriptPath,
                profile.HttpProxyUri,
                includeAntigravityLanguageServerShim);
        var targetExecutable = EscapePath(executablePath);
        if (resolveChatGptAtLaunch)
        {
            preLaunchLines = BuildChatGptDbHubLaunchLine() + BuildChatGptAppxResolutionLines(executablePath) + preLaunchLines;
            targetExecutable = "%EASYPROXY_TARGET_EXE%";
        }
        else if (resolveClaudeAtLaunch)
        {
            preLaunchLines = BuildClaudeAppxResolutionLines(executablePath) + BuildClaudeVmServiceStartLine() + preLaunchLines;
            targetExecutable = "%EASYPROXY_TARGET_EXE%";
        }

        else if (isCindy)
        {
            preLaunchLines = BuildCindySingleInstancePreLaunchLine() + preLaunchLines;
        }

        // Newer ChatGPT MSIX packages deny CreateProcess on the exe inside
        // WindowsApps, so store-packaged targets go through the PowerShell helper
        // that retries via package activation when the direct launch is denied.
        var launchLine = resolveChatGptAtLaunch || resolveClaudeAtLaunch
            ? $"powershell -NoProfile -STA -ExecutionPolicy Bypass -File \"%~dp0{PackagedAppLaunchHelperFileName}\" \"{targetExecutable}\" {joinedArguments}"
            : $"start \"\" \"{targetExecutable}\" {joinedArguments}";

        return $"""
            @echo off
            setlocal
            {environmentLines}
            {preLaunchLines}
            {launchLine}
            endlocal
            """;
    }

    internal const string PackagedAppLaunchHelperFileName = "Start-PackagedApp.ps1";

    internal static string WritePackagedAppLaunchHelper(string directory)
    {
        var path = Path.Combine(directory, PackagedAppLaunchHelperFileName);
        File.WriteAllText(path, BuildPackagedAppLaunchHelperScript(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return path;
    }

    internal static string BuildPackagedAppLaunchHelperScript()
    {
        return """
            param(
                [Parameter(Mandatory = $true, Position = 0)]
                [string]$ExecutablePath,
                [Parameter(ValueFromRemainingArguments = $true)]
                [string[]]$Arguments
            )

            $argumentList = @($Arguments | Where-Object { $_ })

            function Get-PackageLaunchIdentity([string]$Path) {
                # Package identity comes from the WindowsApps directory name. The AppX PowerShell cmdlet
                # can hang after a Store update and would leave this hidden launcher running with no window.
                $match = [regex]::Match($Path, '\\WindowsApps\\(?<name>.+?)_(?<version>[0-9]+(?:\.[0-9]+){1,3})_[^_]+__(?<publisher>[^\\]+)')
                if (-not $match.Success) { return $null }

                $root = Split-Path -Parent $Path
                while ($root -and -not (Test-Path -LiteralPath (Join-Path $root 'AppxManifest.xml'))) {
                    $parent = Split-Path -Parent $root
                    if (-not $parent -or $parent -eq $root) { $root = $null; break }
                    $root = $parent
                }

                $appId = 'App'
                if ($root) {
                    $text = Get-Content -LiteralPath (Join-Path $root 'AppxManifest.xml') -Raw -ErrorAction SilentlyContinue
                    if ($text) {
                        $exeName = [System.IO.Path]::GetFileName($Path)
                        $apps = [regex]::Matches($text, '<Application\s+Id="(?<id>[^"]+)"\s+Executable="(?<exe>[^"]+)"')
                        $chosen = $null
                        foreach ($app in $apps) {
                            $exe = $app.Groups['exe'].Value.Replace('/', '\')
                            if ($exe.EndsWith('\' + $exeName, [System.StringComparison]::OrdinalIgnoreCase) -or $exe.Equals($exeName, [System.StringComparison]::OrdinalIgnoreCase)) {
                                $chosen = $app
                                break
                            }
                        }
                        if (-not $chosen -and $apps.Count -gt 0) { $chosen = $apps[0] }
                        if ($chosen) { $appId = $chosen.Groups['id'].Value }
                    }
                }

                [pscustomobject]@{
                    FamilyName = "$($match.Groups['name'].Value)_$($match.Groups['publisher'].Value)"
                    AppId = $appId
                }
            }

            function Update-ProxyShortcutIcon([string]$Path) {
                $shell = New-Object -ComObject WScript.Shell
                $desired = "$Path,0"
                $fileName = [System.IO.Path]::GetFileName($Path)
                $names = @(([System.IO.Path]::GetFileNameWithoutExtension($Path) + '-Proxy.lnk'))
                if ($fileName -match '^(ChatGPT|Codex)\.exe$') { $names = @('ChatGPT-Proxy.lnk') }
                elseif ($fileName -match '^claude\.exe$') { $names = @('Claude-Proxy.lnk') }
                foreach ($directory in @(
                    [Environment]::GetFolderPath('Desktop'),
                    [Environment]::GetFolderPath('Programs')
                )) {
                    if (-not $directory) { continue }
                    foreach ($name in $names) {
                        $shortcutPath = Join-Path $directory $name
                        if (-not (Test-Path -LiteralPath $shortcutPath)) { continue }
                        $shortcut = $shell.CreateShortcut($shortcutPath)
                        if ($shortcut.IconLocation -ine $desired) {
                            $shortcut.IconLocation = $desired
                            $shortcut.Save()
                        }
                    }
                }
            }

            $package = Get-PackageLaunchIdentity $ExecutablePath
            Update-ProxyShortcutIcon $ExecutablePath

            # Direct launch has to come first. Package activation can block forever after a
            # Store update, and this script is started from a hidden window.
            try {
                if ($argumentList.Count -gt 0) {
                    Start-Process -FilePath $ExecutablePath -ArgumentList $argumentList -ErrorAction Stop | Out-Null
                } else {
                    Start-Process -FilePath $ExecutablePath -ErrorAction Stop | Out-Null
                }
                exit 0
            } catch {
                $directError = $_
            }

            if ($package) {
                Add-Type -TypeDefinition @'
            using System;
            using System.Runtime.InteropServices;
            namespace EasyProxy {
                [ComImport, Guid("2e941141-7f97-4756-ba1d-9decde894a3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
                public interface IApplicationActivationManager {
                    IntPtr ActivateApplication([In] string appUserModelId, [In] string arguments, [In] int options, [Out] out uint processId);
                }
                [ComImport, Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C")]
                public class ApplicationActivationManager {}
                public static class PackagedAppLauncher {
                    public static uint Launch(string appUserModelId, string arguments) {
                        var manager = (IApplicationActivationManager)new ApplicationActivationManager();
                        uint processId;
                        manager.ActivateApplication(appUserModelId, arguments, 0, out processId);
                        return processId;
                    }
                }
            }
            '@

                try {
                    $appUserModelId = "$($package.FamilyName)!$($package.AppId)"
                    [EasyProxy.PackagedAppLauncher]::Launch($appUserModelId, ($argumentList -join ' ')) | Out-Null
                    exit 0
                } catch {
                    # Keep the direct-launch error when package activation also fails.
                }
            }

            Write-Error "Failed to launch $($ExecutablePath): $directError"
            try {
                $popup = New-Object -ComObject WScript.Shell
                $popup.Popup("Failed to launch ${ExecutablePath}: $directError", 0, 'EasyProxy', 48) | Out-Null
            } catch {}
            exit 1
            """;
    }

    private static string BuildClaudeAppxResolutionLines(string fallbackExecutablePath)
    {
        return BuildAppxResolutionLines(
            fallbackExecutablePath,
            "Claude",
            new[] { @"app\claude.exe" },
            "claude.exe");
    }

    private static string BuildCindySingleInstancePreLaunchLine()
    {
        return "powershell -NoProfile -ExecutionPolicy Bypass -Command \""
            + "$procs = @(Get-Process -Name 'Cindy' -ErrorAction SilentlyContinue); "
            + "if ($procs.Count -gt 0) { "
            + "$proxied = Get-CimInstance Win32_Process -Filter \\\"Name = 'Cindy.exe'\\\" -ErrorAction SilentlyContinue "
            + "| Where-Object { $_.CommandLine -match '--proxy-server=' } | Select-Object -First 1; "
            + "if (-not $proxied) { "
            + "$procs | Stop-Process -Force -ErrorAction SilentlyContinue; "
            + "for ($i = 0; $i -lt 20; $i++) { if (-not (Get-Process -Name 'Cindy' -ErrorAction SilentlyContinue)) { break }; Start-Sleep -Milliseconds 200 } "
            + "} }\" >nul 2>nul"
            + Environment.NewLine;
    }

    private static string BuildClaudeVmServiceStartLine()
    {
        return "powershell -NoProfile -ExecutionPolicy Bypass -Command \""
            + "$svc = Get-Service -Name 'CoworkVMService' -ErrorAction SilentlyContinue; "
            + "if ($svc -and $svc.Status -ne 'Running') { "
            + "Start-Service -Name 'CoworkVMService' -ErrorAction SilentlyContinue; "
            + "try { $svc.WaitForStatus('Running', [TimeSpan]::FromSeconds(10)) } catch {} "
            + "}\" >nul 2>nul"
            + Environment.NewLine;
    }

    private static string BuildChatGptAppxResolutionLines(string fallbackExecutablePath)
    {
        return BuildAppxResolutionLines(
            fallbackExecutablePath,
            "OpenAI.Codex",
            new[] { @"app\ChatGPT.exe", @"app\Codex.exe" },
            "ChatGPT.exe");
    }

    private static string BuildAppxResolutionLines(
        string fallbackExecutablePath,
        string packageName,
        IReadOnlyList<string> relativeExecutables,
        string missingLabel)
    {
        var escapedFallback = EscapeSetValue(fallbackExecutablePath);
        var escapedPackageName = packageName.Replace("'", "''", StringComparison.Ordinal);
        var relativeList = string.Join(
            ",",
            relativeExecutables.Select(path => "'" + path.Replace("'", "''", StringComparison.Ordinal) + "'"));
        return "set \"EASYPROXY_TARGET_EXE=" + escapedFallback + "\"" + Environment.NewLine
            + "for /f \"usebackq delims=\" %%I in (`powershell -NoProfile -ExecutionPolicy Bypass -Command \""
            + "$base='HKCU:\\Software\\Classes\\Local Settings\\Software\\Microsoft\\Windows\\CurrentVersion\\AppModel\\Repository\\Packages'; "
            + "$prefix='" + escapedPackageName + "_'; "
            + "$pattern='^'+[regex]::Escape($prefix)+'(?<v>[0-9]+(?:\\.[0-9]+){1,3})_'; "
            + "$best=$null; "
            + "Get-ChildItem -LiteralPath $base -ErrorAction SilentlyContinue | Where-Object { $_.PSChildName.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase) } | ForEach-Object { "
            + "$match=[regex]::Match($_.PSChildName,$pattern); "
            + "if(-not $match.Success){ return }; "
            + "$ver=[version]$match.Groups['v'].Value; "
            + "$root=(Get-ItemProperty -LiteralPath $_.PSPath -Name PackageRootFolder -ErrorAction SilentlyContinue).PackageRootFolder; "
            + "if($root -and (($null -eq $best) -or ($ver -gt $best.Version))){ $best=[pscustomobject]@{ Version=$ver; Root=$root } } "
            + "}; "
            + "if($best){ foreach($relative in @(" + relativeList + ")){ $candidate=Join-Path $best.Root $relative; if(Test-Path -LiteralPath $candidate){ $candidate; break } } }"
            + "\"`) do set \"EASYPROXY_TARGET_EXE=%%I\"" + Environment.NewLine
            + "if not exist \"%EASYPROXY_TARGET_EXE%\" (" + Environment.NewLine
            + "  echo " + missingLabel + " was not found: %EASYPROXY_TARGET_EXE%" + Environment.NewLine
            + "  powershell -NoProfile -ExecutionPolicy Bypass -Command \"(New-Object -ComObject WScript.Shell).Popup('" + missingLabel + " was not found.',0,'EasyProxy',48) | Out-Null\"" + Environment.NewLine
            + "  pause" + Environment.NewLine
            + "  exit /b 1" + Environment.NewLine
            + ")" + Environment.NewLine;
    }

    private static string BuildChatGptDbHubLaunchLine()
    {
        var scriptPath = @"D:\CodeSpace\GamerUnit_Main\GamerUnitManagement\start-dbhub.bat";
        return "if exist \"" + EscapePath(scriptPath) + "\" call \"" + EscapePath(scriptPath) + "\" >nul 2>nul"
            + Environment.NewLine;
    }

    internal static string BuildAntigravityRelayLaunchLine(
        string executablePath,
        string relayScriptPath,
        string httpProxyUri,
        bool includeAntigravityLanguageServerShim)
    {
        var escapedRelayPath = relayScriptPath.Replace("'", "''", StringComparison.Ordinal);
        var escapedWorkingDirectory = Path.GetDirectoryName(relayScriptPath)?.Replace("'", "''", StringComparison.Ordinal) ?? ".";
        var escapedProxyUri = httpProxyUri.Replace("'", "''", StringComparison.Ordinal);
        var escapedHealthUrl = AntigravityCloudCodeRelay.HealthUrl.Replace("'", "''", StringComparison.Ordinal);
        var escapedRuntimeFileName = AntigravityCloudCodeRelay.RuntimeFileName.Replace("'", "''", StringComparison.Ordinal);
        var shimPath = includeAntigravityLanguageServerShim
            ? AntigravityLanguageServerShim.GetCurrentExecutablePath()
            : null;
        var realLanguageServerPath = includeAntigravityLanguageServerShim
            ? AntigravityLanguageServerShim.GetRealLanguageServerPath(executablePath)
            : null;
        var shimLines = string.IsNullOrWhiteSpace(shimPath) || string.IsNullOrWhiteSpace(realLanguageServerPath)
            ? string.Empty
            : "set \"CODEIUM_LANGUAGE_SERVER_BIN=" + EscapeSetValue(shimPath) + "\"" + Environment.NewLine
                + "set \"EASYPROXY_ANTIGRAVITY_REAL_LS=" + EscapeSetValue(realLanguageServerPath) + "\"" + Environment.NewLine;
        return "set \"EASYPROXY_HTTP_PROXY=" + EscapeSetValue(httpProxyUri) + "\"" + Environment.NewLine
            + shimLines
            + "powershell -NoProfile -ExecutionPolicy Bypass -Command \""
            + "$ErrorActionPreference = 'Stop'; $relay = '"
            + escapedRelayPath
            + "'; $relayFull = [System.IO.Path]::GetFullPath($relay); $healthUrl = '"
            + escapedHealthUrl
            + "'; "
            + "$node = (Get-Command node.exe -ErrorAction SilentlyContinue).Source; "
            + "if (-not $node) { "
            + "Write-Host 'Node.js is required for the Antigravity CloudCode relay. Installing Node.js LTS with winget...'; "
            + "$winget = (Get-Command winget.exe -ErrorAction SilentlyContinue).Source; "
            + "if (-not $winget) { Write-Error 'winget.exe was not found. Install Node.js LTS from https://nodejs.org, then run this launcher again.'; exit 1 }; "
            + "& $winget install --id OpenJS.NodeJS.LTS -e --accept-source-agreements --accept-package-agreements; "
            + "$nodeCandidates = @($env:ProgramFiles + '\\nodejs\\node.exe', $env:LOCALAPPDATA + '\\Programs\\nodejs\\node.exe'); "
            + "$node = ($nodeCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1); "
            + "if (-not $node) { $node = (Get-Command node.exe -ErrorAction SilentlyContinue).Source }; "
            + "if (-not $node) { Write-Error 'Node.js installation finished, but node.exe was not found. Reopen this launcher after Windows refreshes PATH.'; exit 1 } "
            + "}; "
            + "$runtimeHash = (Get-FileHash -LiteralPath $node -Algorithm SHA256).Hash; "
            + "$runtimeDirectory = Join-Path (Join-Path (Split-Path -Parent $relayFull) 'runtime') $runtimeHash; "
            + "$relayRuntime = Join-Path $runtimeDirectory '"
            + escapedRuntimeFileName
            + "'; "
            + "if (-not (Test-Path -LiteralPath $relayRuntime -PathType Leaf)) { "
            + "[System.IO.Directory]::CreateDirectory($runtimeDirectory) | Out-Null; "
            + "$stagingRuntime = $relayRuntime + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'; "
            + "try { Copy-Item -LiteralPath $node -Destination $stagingRuntime; "
            + "if ((Get-FileHash -LiteralPath $stagingRuntime -Algorithm SHA256).Hash -ne $runtimeHash) { throw 'Node.js changed while preparing the relay runtime. Run this launcher again.' }; "
            + "try { Move-Item -LiteralPath $stagingRuntime -Destination $relayRuntime } "
            + "catch { if (-not (Test-Path -LiteralPath $relayRuntime -PathType Leaf)) { throw } } "
            + "} finally { if (Test-Path -LiteralPath $stagingRuntime) { Remove-Item -LiteralPath $stagingRuntime -Force } }; "
            + "}; "
            + "$healthy = $false; $existingHealthy = $false; "
            + "$listener = Get-NetTCPConnection -LocalPort 18990 -State Listen -ErrorAction SilentlyContinue | Select-Object -First 1; "
            + "if ($listener) { "
            + "$proc = Get-CimInstance Win32_Process -Filter ('ProcessId = ' + $listener.OwningProcess) -ErrorAction SilentlyContinue; "
            + "$cmd = if ($proc) { [string]$proc.CommandLine } else { '' }; "
            + "$scriptToken = ([char]34) + $relayFull + ([char]34); "
            + "$executableToken = '(?:' + ([char]34) + '[^' + ([char]34) + ']+' + ([char]34) + '|\\S+)'; "
            + "$isRelay = $proc -and ($proc.Name -ieq 'node.exe' -or $proc.Name -ieq '"
            + escapedRuntimeFileName
            + "') -and [regex]::IsMatch($cmd, '^\\s*' + $executableToken + '\\s+' + [regex]::Escape($scriptToken) + '(?:\\s|$)', [System.Text.RegularExpressions.RegexOptions]::IgnoreCase); "
            + "if (-not $isRelay) { Write-Error ('Port 18990 is occupied by an unrecognized process: pid ' + $listener.OwningProcess); exit 1 }; "
            + "$usesCurrentRuntime = [string]::Equals([string]$proc.ExecutablePath, $relayRuntime, [System.StringComparison]::OrdinalIgnoreCase); "
            + "$procInfo = Get-Process -Id $listener.OwningProcess -ErrorAction SilentlyContinue; "
            + "if (-not $procInfo -or -not [string]::Equals([string]$procInfo.Path, [string]$proc.ExecutablePath, [System.StringComparison]::OrdinalIgnoreCase) -or -not $proc.CreationDate -or [Math]::Abs(($procInfo.StartTime - [datetime]$proc.CreationDate).TotalSeconds) -gt 1) { Write-Error 'Relay process changed during ownership validation. Run this launcher again.'; exit 1 }; "
            + "$scriptInfo = Get-Item -LiteralPath $relayFull -ErrorAction SilentlyContinue; "
            + "$isOld = $procInfo -and $scriptInfo -and $procInfo.StartTime -lt $scriptInfo.LastWriteTime; "
            + "try { $response = Invoke-WebRequest -UseBasicParsing -Uri $healthUrl -TimeoutSec 3; $healthy = ($response.StatusCode -eq 200 -and $response.Content -match 'easyproxy-antigravity-relay') } catch { $healthy = $false }; "
            + "if (-not $healthy -or $isOld -or -not $usesCurrentRuntime) { "
            + "$confirmed = Get-CimInstance Win32_Process -Filter ('ProcessId = ' + $listener.OwningProcess) -ErrorAction SilentlyContinue; "
            + "if (-not $confirmed -or $confirmed.CreationDate -ne $proc.CreationDate -or -not [string]::Equals([string]$confirmed.ExecutablePath, [string]$proc.ExecutablePath, [System.StringComparison]::OrdinalIgnoreCase) -or $confirmed.CommandLine -ne $cmd) { Write-Error 'Relay process changed before restart. Run this launcher again.'; exit 1 }; "
            + "Stop-Process -Id $listener.OwningProcess -Force; Start-Sleep -Milliseconds 300 } "
            + "elseif ($healthy) { $existingHealthy = $true } "
            + "}; "
            + "if (-not $existingHealthy) { $env:EASYPROXY_HTTP_PROXY = '"
            + escapedProxyUri
            + "'; Start-Process -WindowStyle Hidden -FilePath $relayRuntime -WorkingDirectory '"
            + escapedWorkingDirectory
            + "' -ArgumentList (([char]34) + $relayFull + ([char]34)); $healthy = $false; for ($i = 0; $i -lt 20 -and -not $healthy; $i++) { Start-Sleep -Milliseconds 250; try { $response = Invoke-WebRequest -UseBasicParsing -Uri $healthUrl -TimeoutSec 3; $healthy = ($response.StatusCode -eq 200 -and $response.Content -match 'easyproxy-antigravity-relay') } catch { $healthy = $false } }; "
            + "if (-not $healthy) { Write-Error 'Antigravity CloudCode relay failed health check on 127.0.0.1:18990.'; exit 1 } }\"" + Environment.NewLine
            + "if errorlevel 1 (" + Environment.NewLine
            + "  echo Failed to prepare the Antigravity CloudCode relay." + Environment.NewLine
            + "  pause" + Environment.NewLine
            + "  exit /b 1" + Environment.NewLine
            + ")";
    }

    private static string EscapeCommandArgument(string value)
    {
        return "\"" + value.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
    }

    private static string EscapePath(string path)
    {
        return path.Replace("\"", "\"\"", StringComparison.Ordinal);
    }

    private static string EscapeSetValue(string value)
    {
        return value.Replace("%", "%%", StringComparison.Ordinal);
    }

    private static string BuildHiddenLauncherScript(string scriptPath)
    {
        return "Set shell = CreateObject(\"WScript.Shell\")" + Environment.NewLine
            + "scriptPath = Left(WScript.ScriptFullName, Len(WScript.ScriptFullName) - 4) & \".cmd\"" + Environment.NewLine
            + "shell.Run Chr(34) & scriptPath & Chr(34), 0, False" + Environment.NewLine;
    }

    internal static string BuildSteamHiddenLauncherScript()
    {
        return "Option Explicit" + Environment.NewLine
            + "Dim shell, fileSystem, exitCode" + Environment.NewLine
            + "Set shell = CreateObject(\"WScript.Shell\")" + Environment.NewLine
            + "Set fileSystem = CreateObject(\"Scripting.FileSystemObject\")" + Environment.NewLine
            + "On Error Resume Next" + Environment.NewLine
            + "shell.CurrentDirectory = fileSystem.GetParentFolderName(WScript.ScriptFullName)" + Environment.NewLine
            + "If Err.Number = 0 Then" + Environment.NewLine
            + "  exitCode = shell.Run(\".\\SteamProxy.cmd\", 0, True)" + Environment.NewLine
            + "End If" + Environment.NewLine
            + "If Err.Number <> 0 Then" + Environment.NewLine
            + "  exitCode = 1" + Environment.NewLine
            + "  Err.Clear" + Environment.NewLine
            + "End If" + Environment.NewLine
            + "On Error GoTo 0" + Environment.NewLine
            + "If exitCode <> 0 Then" + Environment.NewLine
            + "  MsgBox \"Steam 代理启动或恢复失败，请查看 EasyProxy Steam 代理日志。\", vbExclamation, \"EasyProxy Steam\"" + Environment.NewLine
            + "End If" + Environment.NewLine
            + "WScript.Quit exitCode" + Environment.NewLine;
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

    private static void PointShortcutsToScript(
        string executablePath,
        string displayName,
        string scriptPath)
    {
        var shortcutName = GetShortcutName(executablePath, displayName);
        if (string.IsNullOrWhiteSpace(shortcutName))
        {
            return;
        }

        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        var interactiveLocalAppData = FindInteractiveLocalAppData(desktop);
        var shortcutTargetPath = RebaseLocalAppDataPath(scriptPath, interactiveLocalAppData);
        var workingDirectory = Path.GetDirectoryName(TargetApplicationCatalog.IsSteamExecutable(executablePath)
            ? executablePath
            : shortcutTargetPath) ?? "";
        foreach (var shortcutPath in new[]
        {
            string.IsNullOrWhiteSpace(desktop) ? null : Path.Combine(desktop, shortcutName),
            string.IsNullOrWhiteSpace(programs) ? null : Path.Combine(programs, shortcutName)
        })
        {
            if (string.IsNullOrWhiteSpace(shortcutPath))
            {
                continue;
            }

            TryWriteShortcut(shortcutPath, shortcutTargetPath, workingDirectory, executablePath + ",0");
        }
    }

    internal static string? GetShortcutName(string executablePath, string displayName)
    {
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

    private static void RemoveLegacyCodexLauncher(string directory, bool removeShortcuts)
    {
        TryDeleteGeneratedFile(Path.Combine(directory, "CodexProxy.cmd"));
        TryDeleteGeneratedFile(Path.Combine(directory, "CodexProxy.vbs"));
        TryDeleteGeneratedFile(Path.Combine(directory, "Start-CodexProxySkin.ps1"));
        if (removeShortcuts)
        {
            RemoveShortcuts("Codex-Proxy.lnk");
        }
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
            // Cleanup is best-effort; generating the current launchers still succeeds.
        }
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

    private static bool IsWindowsAppsPath(string path)
    {
        return path.Contains(
            Path.Combine("Program Files", "WindowsApps"),
            StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryGetWindowsAppPackageLocalCache(string executablePath, out string localCacheDirectory)
    {
        localCacheDirectory = "";
        var directory = Path.GetDirectoryName(executablePath);
        while (!string.IsNullOrWhiteSpace(directory))
        {
            var name = Path.GetFileName(directory);
            var separatorIndex = name.IndexOf("__", StringComparison.Ordinal);
            if (separatorIndex > 0)
            {
                var packageNameEnd = name.IndexOf('_', StringComparison.Ordinal);
                if (packageNameEnd > 0)
                {
                    var packageFamily = name[..packageNameEnd] + "_" + name[(separatorIndex + 2)..];
                    var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    if (!string.IsNullOrWhiteSpace(localAppData))
                    {
                        localCacheDirectory = Path.Combine(localAppData, "Packages", packageFamily, "LocalCache");
                        return true;
                    }
                }
            }

            directory = Path.GetDirectoryName(directory);
        }

        return false;
    }

    private static void TryWriteShortcut(
        string shortcutPath,
        string targetPath,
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
                return;
            }

            shell = Activator.CreateInstance(shellType);
            if (shell is null)
            {
                return;
            }

            shortcut = shellType.InvokeMember(
                "CreateShortcut",
                BindingFlags.InvokeMethod,
                binder: null,
                target: shell,
                args: new object[] { shortcutPath });
            if (shortcut is null)
            {
                return;
            }

            var shortcutType = shortcut.GetType();
            shortcutType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { targetPath });
            shortcutType.InvokeMember("Arguments", BindingFlags.SetProperty, null, shortcut, new object[] { "" });
            shortcutType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, new object[] { workingDirectory });
            shortcutType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut, new object[] { iconLocation });
            shortcutType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, Array.Empty<object>());
        }
        catch
        {
            // Shortcut repair is best-effort; script generation is still useful without it.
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
