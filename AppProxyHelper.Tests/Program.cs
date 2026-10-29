using AppProxyHelper;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

internal static class Program
{
    public static int Main()
    {
        var tests = new (string Name, Action Body)[]
        {
            ("catalog exposes claude and codex CLI tools", CatalogExposesClaudeAndCodex),
            ("launcher script injects proxy environment and starts terminal", LauncherScriptInjectsProxyEnvironment),
            ("codex launcher script keeps all proxy environment", CodexLauncherScriptKeepsAllProxyEnvironment),
            ("codex dotenv preserves unrelated values and replaces proxy values", CodexDotEnvPreservesUnrelatedValues),
            ("ChatGPT launcher generation creates one proxy entry", ChatGptLauncherGenerationCreatesOneEntry),
            ("shortcut target rebases away from sandbox profile", ShortcutTargetRebasesAwayFromSandboxProfile),
            ("cursor launcher enables Node environment proxy", CursorLauncherEnablesNodeEnvironmentProxy),
            ("cursor settings disable custom HTTP2 transport", CursorSettingsDisableCustomHttp2Transport),
            ("claude desktop launcher uses http proxy argument", ClaudeDesktopLauncherUsesHttpProxyArgument),
            ("claude code settings receive http proxy env", ClaudeCodeSettingsReceiveHttpProxyEnv),
            ("antigravity shim routes cloudcode and generative language", AntigravityShimRoutesAllPrimaryEndpoints),
            ("antigravity binary patch routes generative language", AntigravityBinaryPatchRoutesGenerativeLanguage),
            ("antigravity relay includes generative route and bounded retries", AntigravityRelayIncludesCoverageAndRetries),
            ("antigravity relay runtime copies and reuses a dedicated host", AntigravityRelayRuntimeCopiesAndReusesDedicatedHost),
            ("antigravity relay runtime separates changed Node versions", AntigravityRelayRuntimeSeparatesChangedNodeVersions),
            ("antigravity relay launcher starts the dedicated runtime", AntigravityRelayLauncherStartsDedicatedRuntime),
            ("antigravity relay process identification requires its entry script", AntigravityRelayProcessIdentificationRequiresEntryScript),
            ("context menu commands pass explorer directory tokens", ContextMenuCommandsPassExplorerDirectoryTokens),
            ("packaged app launch helper starts the executable before package activation", PackagedAppLaunchHelperStartsExecutableBeforeActivation),
            ("ChatGPT launcher resolves the current package without Get-AppxPackage", ChatGptLauncherResolvesCurrentPackageWithoutAppxCmdlet),
            ("AppX package roots prefer the newest registry package", AppxPackageRootsPreferNewestRegistryPackage),
            ("desktop discovery rejects standalone CLI executables", DesktopDiscoveryRejectsStandaloneCliExecutables),
            ("cindy candidates resolve standard and uninstall paths", CindyCandidatesResolveStandardAndUninstallPaths),
            ("cindy launcher uses http proxy and restarts unproxied instance", CindyLauncherUsesHttpProxyAndRestartsUnproxiedInstance)
        };

        var failures = 0;
        foreach (var test in tests.Concat(SteamProxyTests.Cases).Concat(SteamLauncherTests.Cases).Concat(SteamLifetimeTests.Cases).Concat(SteamControlTests.Cases).Concat(SteamWebPolicyTests.Cases))
        {
            try
            {
                test.Body();
                Console.WriteLine($"PASS {test.Name}");
            }
            catch (Exception ex)
            {
                failures++;
                Console.Error.WriteLine($"FAIL {test.Name}: {ex}");
            }
        }

        return failures == 0 ? 0 : 1;
    }

    private static void CatalogExposesClaudeAndCodex()
    {
        var tools = CliToolCatalog.All;
        AssertEqual(2, tools.Count, "tool count");

        var claude = tools.Single(tool => tool.Id == "claude-code");
        AssertEqual("Claude Code CLI", claude.DisplayName, "claude display name");
        AssertEqual("claude", claude.CommandName, "claude command");
        AssertEqual("在此处打开 Claude", claude.MenuTitle, "claude menu title");

        var codex = tools.Single(tool => tool.Id == "codex-cli");
        AssertEqual("Codex CLI", codex.DisplayName, "codex display name");
        AssertEqual("codex", codex.CommandName, "codex command");
        AssertEqual("在此处打开 Codex", codex.MenuTitle, "codex menu title");
    }

    private static void LauncherScriptInjectsProxyEnvironment()
    {
        var tool = CliToolCatalog.All.Single(tool => tool.Id == "claude-code");
        var profile = ProxyEnvironmentProfile.Create("socks5://127.0.0.1:7890");
        var script = CliProxyLauncherScriptGenerator.BuildScript(tool, profile);

        AssertContains(script, "set \"HTTP_PROXY=http://127.0.0.1:7890\"");
        AssertContains(script, "set \"HTTPS_PROXY=http://127.0.0.1:7890\"");
        AssertDoesNotContain(script, "set \"ALL_PROXY=socks5://127.0.0.1:7890\"");
        AssertDoesNotContain(script, "set \"all_proxy=socks5://127.0.0.1:7890\"");
        AssertContains(script, "if not exist \"%EASYPROXY_WORKDIR%\" set \"EASYPROXY_WORKDIR=%USERPROFILE%\"");
        AssertContains(script, "where wt.exe >nul 2>nul");
        AssertContains(script, "wt.exe -d \"%EASYPROXY_WORKDIR%\" powershell.exe -NoExit -NoProfile -ExecutionPolicy Bypass -Command \"claude\"");
        AssertContains(script, "start \"\" /D \"%EASYPROXY_WORKDIR%\" powershell.exe -NoExit -NoProfile -ExecutionPolicy Bypass -Command \"claude\"");
        AssertDoesNotContain(script, "Set-Location");
        AssertDoesNotContain(script, "; &");
        AssertDoesNotContain(script, "& claude");
    }

    private static void CodexLauncherScriptKeepsAllProxyEnvironment()
    {
        var tool = CliToolCatalog.All.Single(tool => tool.Id == "codex-cli");
        var profile = ProxyEnvironmentProfile.Create("socks5://127.0.0.1:7890");
        var script = CliProxyLauncherScriptGenerator.BuildScript(tool, profile);

        AssertContains(script, "set \"HTTP_PROXY=http://127.0.0.1:7890\"");
        AssertContains(script, "set \"HTTPS_PROXY=http://127.0.0.1:7890\"");
        AssertContains(script, "set \"ALL_PROXY=socks5://127.0.0.1:7890\"");
        AssertContains(script, "set \"all_proxy=socks5://127.0.0.1:7890\"");
        AssertContains(script, "wt.exe -d \"%EASYPROXY_WORKDIR%\" powershell.exe -NoExit -NoProfile -ExecutionPolicy Bypass -Command \"codex\"");
    }

    private static void CodexDotEnvPreservesUnrelatedValues()
    {
        WithTempDirectory(tempDirectory =>
        {
            var dotEnvPath = Path.Combine(tempDirectory, ".env");
            File.WriteAllText(dotEnvPath, "KEEP_ME=1\nexport HTTP_PROXY=\"http://old-proxy:8080\"\nall_proxy=socks5://old-proxy:1080\nHTTPS PROXY=http://invalid-proxy:8080\n");

            KnownEditorProxySettings.WriteCodexDotEnv(
                dotEnvPath,
                ProxyEnvironmentProfile.Create("socks5://127.0.0.1:7890"));

            var dotEnv = File.ReadAllText(dotEnvPath);
            AssertContains(dotEnv, "KEEP_ME=1");
            AssertContains(dotEnv, "HTTP_PROXY=\"http://127.0.0.1:7890\"");
            AssertContains(dotEnv, "HTTPS_PROXY=\"http://127.0.0.1:7890\"");
            AssertContains(dotEnv, "ALL_PROXY=\"socks5://127.0.0.1:7890\"");
            AssertContains(dotEnv, "all_proxy=\"socks5://127.0.0.1:7890\"");
            AssertDoesNotContain(dotEnv, "old-proxy");
            AssertDoesNotContain(dotEnv, "invalid-proxy");
        });
    }

    private static void ChatGptLauncherGenerationCreatesOneEntry()
    {
        WithTempDirectory(tempDirectory =>
        {
            var executablePath = Path.Combine(tempDirectory, "ChatGPT.exe");
            var outputDirectory = Path.Combine(tempDirectory, "launchers");
            var codexHome = Path.Combine(tempDirectory, ".codex");
            File.WriteAllBytes(executablePath, Array.Empty<byte>());
            var previousCodexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
            try
            {
                Environment.SetEnvironmentVariable("CODEX_HOME", codexHome);
                var scripts = ProxyLauncherScriptGenerator.CreateScripts(
                    executablePath,
                    "ChatGPT 应用",
                    "socks5://127.0.0.1:7890",
                    outputDirectory,
                    createShortcuts: false);

                AssertEqual(1, scripts.Count, "launcher count");
                AssertEqual("ChatGPTProxy.cmd", Path.GetFileName(scripts[0]), "launcher name");
            }
            finally
            {
                Environment.SetEnvironmentVariable("CODEX_HOME", previousCodexHome);
            }
        });
    }
    private static void ShortcutTargetRebasesAwayFromSandboxProfile()
    {
        var rebased = ProxyLauncherScriptGenerator.RebaseLocalAppDataPath(
            @"C:\Users\CodexSandboxOffline\AppData\Local\Packages\OpenAI.Codex_test\LocalCache\EasyProxy\ChatGPTProxy.vbs",
            @"C:\Users\me\AppData\Local");

        AssertEqual(
            @"C:\Users\me\AppData\Local\Packages\OpenAI.Codex_test\LocalCache\EasyProxy\ChatGPTProxy.vbs",
            rebased,
            "rebased shortcut target");
    }

    private static void CursorLauncherEnablesNodeEnvironmentProxy()
    {
        var profile = ProxyEnvironmentProfile.Create("socks5://127.0.0.1:7890");
        var script = ProxyLauncherScriptGenerator.BuildScript(
            @"C:\Users\me\AppData\Local\Programs\cursor\Cursor.exe",
            profile,
            antigravityRelayScriptPath: null,
            includeAntigravityLanguageServerShim: false,
            resolveChatGptAtLaunch: false,
            resolveClaudeAtLaunch: false);

        AssertContains(script, "set \"NODE_USE_ENV_PROXY=1\"");
        AssertContains(script, "\"--proxy-server=socks5://127.0.0.1:7890\"");
    }

    private static void CursorSettingsDisableCustomHttp2Transport()
    {
        WithTempDirectory(tempDirectory =>
        {
            var settingsPath = Path.Combine(tempDirectory, "settings.json");
            File.WriteAllText(settingsPath, """
                {
                  "KEEP_ME": "1",
                  "cursor.general.disableHttp2": false
                }
                """);

            KnownEditorProxySettings.WriteVsCodeStyleSettings(
                settingsPath,
                "http://127.0.0.1:7890",
                antigravityCloudCodeUrl: null,
                antigravityIdeLanguageServerPath: null,
                disableHttp2ForCursor: true);

            var root = JsonNode.Parse(File.ReadAllText(settingsPath))!.AsObject();
            var languageServerEnvironment = root["codeiumDev.languageServerEnv"]!.AsObject();
            AssertEqual("1", root["KEEP_ME"]!.GetValue<string>(), "existing setting preserved");
            AssertEqual(true, root["cursor.general.disableHttp2"]!.GetValue<bool>(), "HTTP2 disabled");
            AssertEqual("1", languageServerEnvironment["NODE_USE_ENV_PROXY"]!.GetValue<string>(), "language server Node proxy");
        });
    }

    private static void ClaudeDesktopLauncherUsesHttpProxyArgument()
    {
        var profile = ProxyEnvironmentProfile.Create("socks5://127.0.0.1:7890");
        var script = ProxyLauncherScriptGenerator.BuildScript(
            @"C:\Program Files\WindowsApps\Claude_1.0.0.0_x64__pzs8sxrjxfjjc\app\claude.exe",
            profile,
            antigravityRelayScriptPath: null,
            includeAntigravityLanguageServerShim: false,
            resolveChatGptAtLaunch: false,
            resolveClaudeAtLaunch: true);

        AssertContains(script, "\"--proxy-server=http://127.0.0.1:7890\"");
        AssertContains(script, "Get-Service -Name 'CoworkVMService'");
        AssertDoesNotContain(script, "\"--proxy-server=socks5://127.0.0.1:7890\"");
        AssertDoesNotContain(script, "set \"ALL_PROXY=socks5://127.0.0.1:7890\"");
    }

    private static void ClaudeCodeSettingsReceiveHttpProxyEnv()
    {
        WithTempDirectory(tempDirectory =>
        {
            var settingsPath = Path.Combine(tempDirectory, "settings.json");
            File.WriteAllText(settingsPath, """
                {
                  "env": {
                    "KEEP_ME": "1",
                    "ALL_PROXY": "socks5://127.0.0.1:7890",
                    "all_proxy": "socks5://127.0.0.1:7890",
                    "CLOUDSDK_PROXY_TYPE": "http"
                  },
                  "model": "opus"
                }
                """);

            KnownEditorProxySettings.WriteClaudeCodeSettings(settingsPath, "http://127.0.0.1:7890");

            var root = JsonNode.Parse(File.ReadAllText(settingsPath))!.AsObject();
            var env = root["env"]!.AsObject();
            AssertEqual("1", env["KEEP_ME"]!.GetValue<string>(), "existing env preserved");
            AssertEqual("opus", root["model"]!.GetValue<string>(), "existing setting preserved");
            AssertEqual("http://127.0.0.1:7890", env["HTTP_PROXY"]!.GetValue<string>(), "HTTP_PROXY");
            AssertEqual("http://127.0.0.1:7890", env["HTTPS_PROXY"]!.GetValue<string>(), "HTTPS_PROXY");
            AssertEqual("localhost,127.0.0.1,::1", env["NO_PROXY"]!.GetValue<string>(), "NO_PROXY");
            AssertEqual(false, env.ContainsKey("ALL_PROXY"), "ALL_PROXY removed");
            AssertEqual(false, env.ContainsKey("all_proxy"), "all_proxy removed");
            AssertEqual(false, env.ContainsKey("CLOUDSDK_PROXY_TYPE"), "CLOUDSDK_PROXY_TYPE removed");
        });
    }

    private static void AntigravityShimRoutesAllPrimaryEndpoints()
    {
        var rewritten = AntigravityLanguageServerShim.RewriteArgs(new[]
        {
            "--standalone",
            "--api_server_url",
            "https://generativelanguage.googleapis.com",
            "--cloud_code_endpoint",
            "https://daily-cloudcode-pa.googleapis.com",
            "--host_bridge_url=http://127.0.0.1:50000"
        });

        AssertEqual(AntigravityCloudCodeRelay.GenerativeLanguageRelayUrl, rewritten[2], "api server relay");
        AssertEqual(AntigravityCloudCodeRelay.RelayUrl, rewritten[4], "cloudcode relay");
        AssertEqual("--host_bridge_url=http://127.0.0.1:50000", rewritten[5], "unrelated argument");
    }

    private static void AntigravityBinaryPatchRoutesGenerativeLanguage()
    {
        WithTempDirectory(tempDirectory =>
        {
            var binaryPath = Path.Combine(tempDirectory, "language_server.exe");
            File.WriteAllText(
                binaryPath,
                "prefix:https://generativelanguage.googleapis.com:suffix",
                System.Text.Encoding.ASCII);

            AntigravityLanguageServerShim.PatchCloudCodeUrls(binaryPath);

            var patched = File.ReadAllText(binaryPath, System.Text.Encoding.ASCII);
            AssertContains(patched, AntigravityCloudCodeRelay.GenerativeLanguageRelayUrl);
            AssertDoesNotContain(patched, "https://generativelanguage.googleapis.com");
            AssertEqual(
                "https://generativelanguage.googleapis.com".Length,
                AntigravityCloudCodeRelay.GenerativeLanguageRelayUrl.Length,
                "binary patch URL length");
        });
    }

    private static void AntigravityRelayIncludesCoverageAndRetries()
    {
        var script = AntigravityCloudCodeRelay.ScriptContent;
        AssertContains(script, "https://generativelanguage.googleapis.com");
        AssertContains(script, "const GENERATIVE_LANGUAGE_PREFIX = \"/__easyproxy/gemini\"");
        AssertContains(script, "function proxyBufferedWithRetries");
        AssertContains(script, "function isSafeToRetry");
        AssertContains(script, "requestCommitted");
        AssertContains(script, "isIdempotentOrGenerative");
        AssertContains(script, "socket.setKeepAlive(true, 10000);");
        AssertContains(script, "tlsSocket.setKeepAlive(true, 10000);");
        AssertContains(script, "if (completed)");

        WithTempDirectory(tempDirectory =>
        {
            var deployedPath = AntigravityCloudCodeRelay.WriteRelayScript(tempDirectory);
            AssertEqual(true, File.Exists(deployedPath), "relay script exists");
            AssertEqual(script, File.ReadAllText(deployedPath), "relay script content matches");

            var unchangedTimestamp = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(deployedPath, unchangedTimestamp);
            AssertEqual(deployedPath, AntigravityCloudCodeRelay.WriteRelayScript(tempDirectory), "existing relay script path");
            AssertEqual(unchangedTimestamp, File.GetLastWriteTimeUtc(deployedPath), "unchanged relay script timestamp");

            File.WriteAllText(deployedPath, "old relay script");
            AntigravityCloudCodeRelay.WriteRelayScript(tempDirectory);
            AssertEqual(script, File.ReadAllText(deployedPath), "changed relay script refreshed");
        });
    }

    private static void AntigravityRelayRuntimeCopiesAndReusesDedicatedHost()
    {
        WithTempDirectory(tempDirectory =>
        {
            var nodePath = Path.Combine(tempDirectory, "node.exe");
            var relayDirectory = Path.Combine(tempDirectory, "relay");
            var nodeBytes = new byte[] { 0x4d, 0x5a, 0, 17, 29, 255 };
            File.WriteAllBytes(nodePath, nodeBytes);
            var sourceTimestamp = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(nodePath, sourceTimestamp);

            var runtimePath = AntigravityCloudCodeRelay.PrepareRelayRuntime(nodePath, relayDirectory);
            var nodeHash = Convert.ToHexString(SHA256.HashData(nodeBytes));
            AssertEqual("EasyProxyRelayHost.exe", Path.GetFileName(runtimePath), "dedicated host file name");
            AssertEqual(
                Path.Combine(relayDirectory, "runtime", nodeHash, AntigravityCloudCodeRelay.RuntimeFileName),
                runtimePath,
                "runtime isolated by Node content hash");
            AssertEqual(true, nodeBytes.SequenceEqual(File.ReadAllBytes(runtimePath)), "runtime bytes match Node");

            var runtimeTimestamp = new DateTime(2002, 3, 4, 5, 6, 7, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(runtimePath, runtimeTimestamp);
            AssertEqual(runtimePath, AntigravityCloudCodeRelay.PrepareRelayRuntime(nodePath, relayDirectory), "existing runtime path reused");
            AssertEqual(runtimeTimestamp, File.GetLastWriteTimeUtc(runtimePath), "unchanged runtime timestamp");
            AssertEqual(true, nodeBytes.SequenceEqual(File.ReadAllBytes(nodePath)), "original Node bytes preserved");
            AssertEqual(sourceTimestamp, File.GetLastWriteTimeUtc(nodePath), "original Node timestamp preserved");
        });
    }

    private static void AntigravityRelayRuntimeSeparatesChangedNodeVersions()
    {
        WithTempDirectory(tempDirectory =>
        {
            var nodePath = Path.Combine(tempDirectory, "node.exe");
            var relayDirectory = Path.Combine(tempDirectory, "relay");
            var originalBytes = new byte[] { 0x4d, 0x5a, 1, 2, 3 };
            var updatedBytes = new byte[] { 0x4d, 0x5a, 4, 5, 6 };
            File.WriteAllBytes(nodePath, originalBytes);
            var originalRuntimePath = AntigravityCloudCodeRelay.PrepareRelayRuntime(nodePath, relayDirectory);

            File.WriteAllBytes(nodePath, updatedBytes);
            var updatedRuntimePath = AntigravityCloudCodeRelay.PrepareRelayRuntime(nodePath, relayDirectory);
            AssertEqual(false, originalRuntimePath == updatedRuntimePath, "updated Node uses a new runtime path");
            AssertEqual(true, updatedBytes.SequenceEqual(File.ReadAllBytes(updatedRuntimePath)), "updated runtime uses current Node bytes");
            AssertEqual(true, originalBytes.SequenceEqual(File.ReadAllBytes(originalRuntimePath)), "previous runtime remains available");
        });
    }

    private static void AntigravityRelayLauncherStartsDedicatedRuntime()
    {
        var launchLine = ProxyLauncherScriptGenerator.BuildAntigravityRelayLaunchLine(
            @"C:\Program Files\Antigravity\Antigravity.exe",
            @"C:\Users\me\AppData\Local\EasyProxy\AntigravityRelay\Antigravity CloudCode Relay.js",
            "http://127.0.0.1:7890",
            includeAntigravityLanguageServerShim: false);

        AssertContains(launchLine, AntigravityCloudCodeRelay.RuntimeFileName);
        AssertContains(launchLine, "-FilePath $relayRuntime");
        AssertDoesNotContain(launchLine, "-FilePath $node");
    }

    private static void AntigravityRelayProcessIdentificationRequiresEntryScript()
    {
        var relayPath = @"C:\Users\me\AppData\Local\EasyProxy\AntigravityRelay\Antigravity CloudCode Relay.js";
        var nodePath = @"C:\Program Files\nodejs\node.exe";
        var runtimePath = @"C:\Users\me\AppData\Local\EasyProxy\AntigravityRelay\runtime\ABC\EasyProxyRelayHost.exe";
        var cases = new (string Name, string? Executable, string? CommandLine, bool Expected)[]
        {
            ("legacy Node relay", nodePath, $"\"{nodePath}\" \"{relayPath}\"", true),
            ("dedicated runtime relay", runtimePath, $"\"{runtimePath}\" \"{relayPath}\"", true),
            ("unrelated executable", @"C:\Windows\System32\cmd.exe", $"cmd.exe \"{relayPath}\"", false),
            ("relay path only in a later argument", nodePath, $"\"{nodePath}\" \"C:\\work\\server.js\" \"{relayPath}\"", false),
            ("relay file name prefix", nodePath, $"\"{nodePath}\" \"{relayPath}.backup\"", false),
            ("missing process metadata", null, null, false)
        };

        foreach (var testCase in cases)
        {
            AssertEqual(
                testCase.Expected,
                AntigravityCloudCodeRelay.IsRelayProcess(testCase.Executable, testCase.CommandLine, relayPath),
                testCase.Name);
        }
    }

    private static void ContextMenuCommandsPassExplorerDirectoryTokens()
    {
        var commandForBackground = ExplorerContextMenuManager.BuildCommand(
            @"C:\Users\me\AppData\Local\EasyProxy\CliContextMenu\OpenClaudeHere.cmd",
            ExplorerContextMenuTarget.DirectoryBackground);
        var commandForDirectory = ExplorerContextMenuManager.BuildCommand(
            @"C:\Users\me\AppData\Local\EasyProxy\CliContextMenu\OpenClaudeHere.cmd",
            ExplorerContextMenuTarget.DirectoryItem);

        AssertContains(commandForBackground, "\"%V\"");
        AssertContains(commandForDirectory, "\"%1\"");
        AssertContains(commandForBackground, "cmd.exe /d /c");
    }

    private static void PackagedAppLaunchHelperStartsExecutableBeforeActivation()
    {
        var script = ProxyLauncherScriptGenerator.BuildPackagedAppLaunchHelperScript();
        AssertContains(script, "if ($package)");
        AssertContains(script, "[EasyProxy.PackagedAppLauncher]::Launch");
        AssertContains(script, "Write-Error \"Failed to launch $($ExecutablePath): $directError\"");
        AssertContains(script, "IconLocation");
        AssertDoesNotContain(script, "Get-AppxPackage");
        var startProcessIndex = script.IndexOf("Start-Process -FilePath $ExecutablePath", StringComparison.Ordinal);
        var activationIndex = script.IndexOf("[EasyProxy.PackagedAppLauncher]::Launch", StringComparison.Ordinal);
        if (startProcessIndex < 0 || activationIndex < 0 || startProcessIndex >= activationIndex)
        {
            throw new InvalidOperationException("Packaged app helper must try Start-Process before package activation.");
        }
    }

    private static void ChatGptLauncherResolvesCurrentPackageWithoutAppxCmdlet()
    {
        var profile = ProxyEnvironmentProfile.Create("socks5://127.0.0.1:7890");
        var script = ProxyLauncherScriptGenerator.BuildScript(
            @"C:\Program Files\WindowsApps\OpenAI.Codex_26.1016.6573.0_x64__2p2nqsd0c76g0\app\ChatGPT.exe",
            profile,
            antigravityRelayScriptPath: null,
            includeAntigravityLanguageServerShim: false,
            resolveChatGptAtLaunch: true,
            resolveClaudeAtLaunch: false);

        AssertContains(script, "PackageRootFolder");
        AssertContains(script, "OpenAI.Codex_");
        AssertContains(script, "app\\ChatGPT.exe");
        AssertDoesNotContain(script, "Get-AppxPackage");
    }

    private static void AppxPackageRootsPreferNewestRegistryPackage()
    {
        var roots = TargetApplicationCatalog.OrderAppxPackageRoots(
            "OpenAI.Codex",
            new (string KeyName, string? Root)[]
            {
                ("OpenAI.Codex_26.1016.6573.0_x64__2p2nqsd0c76g0", @"C:\old"),
                ("Claude_1.0.0.0_x64__pzs8sxrjxfjjc", @"C:\claude"),
                ("OpenAI.Codex_26.1016.8120.0_x64__2p2nqsd0c76g0", @"C:\new"),
                ("OpenAI.Codex_26.1016.9000.0_x64__2p2nqsd0c76g0", " ")
            }).ToArray();

        AssertEqual(2, roots.Length, "package count");
        AssertEqual(@"C:\new", roots[0], "newest package");
        AssertEqual(@"C:\old", roots[1], "previous package");
    }

    private static void DesktopDiscoveryRejectsStandaloneCliExecutables()
    {
        WithTempDirectory(directory =>
        {
            foreach (var name in new[] { "Codex.exe", "claude.exe" })
            {
                var cli = Path.Combine(directory, name);
                File.WriteAllText(cli, "");
                if (TargetApplicationCatalog.GetDesktopExecutableCandidate(cli) is not null)
                {
                    throw new InvalidOperationException("Standalone CLI must not be detected as a desktop app.");
                }
            }

            Directory.CreateDirectory(Path.Combine(directory, "resources"));
            var desktop = Path.Combine(directory, "ChatGPT.exe");
            File.WriteAllText(desktop, "");
            AssertEqual(desktop, TargetApplicationCatalog.GetDesktopExecutableCandidate(desktop)!, "desktop candidate");
            AssertEqual(desktop, TargetApplicationCatalog.GetDesktopExecutableCandidate(
                Path.Combine(directory, "resources", "ChatGPT.exe"))!, "bundled CLI resolves desktop");
        });
    }

    private static void CindyCandidatesResolveStandardAndUninstallPaths()
    {
        var candidates = TargetApplicationCatalog.BuildCindyCandidates(
            new[] { @"C:\Users\me\AppData\Local" },
            new[] { @"C:\Program Files" },
            new[]
            {
                "\"D:\\Custom\\Cindy\\Uninstall Cindy.exe\" /allusers",
                @"E:\Icons\Cindy\uninstallerIcon.ico,0",
                @"F:\Direct\Cindy"
            });

        AssertEqual(@"C:\Users\me\AppData\Local\Programs\Cindy\Cindy.exe", candidates[0], "local appdata candidate");
        AssertEqual(@"C:\Program Files\Cindy\Cindy.exe", candidates[1], "program files candidate");
        AssertEqual(@"D:\Custom\Cindy\Cindy.exe", candidates[2], "uninstall string candidate");
        AssertEqual(@"E:\Icons\Cindy\Cindy.exe", candidates[3], "display icon candidate");
        AssertEqual(@"F:\Direct\Cindy\Cindy.exe", candidates[4], "install location candidate");
    }

    private static void CindyLauncherUsesHttpProxyAndRestartsUnproxiedInstance()
    {
        var profile = ProxyEnvironmentProfile.Create("socks5://127.0.0.1:7890");
        var executablePath = @"C:\Program Files\Cindy\Cindy.exe";
        var script = ProxyLauncherScriptGenerator.BuildScript(
            executablePath,
            profile,
            antigravityRelayScriptPath: null,
            includeAntigravityLanguageServerShim: false,
            resolveChatGptAtLaunch: false,
            resolveClaudeAtLaunch: false);

        AssertContains(script, "set \"HTTP_PROXY=http://127.0.0.1:7890\"");
        AssertContains(script, "set \"HTTPS_PROXY=http://127.0.0.1:7890\"");
        AssertContains(script, "\"--proxy-server=http://127.0.0.1:7890\"");
        AssertContains(script, "Get-Process -Name 'Cindy'");
        AssertContains(script, "$_.CommandLine -match '--proxy-server='");
        AssertDoesNotContain(script, "set \"ALL_PROXY=socks5://127.0.0.1:7890\"");
        AssertEqual("Cindy-Proxy.lnk", ProxyLauncherScriptGenerator.GetShortcutName(executablePath, "Cindy 应用")!, "cindy shortcut name");
        AssertContains(
            ProxyLauncherScriptGenerator.GetDefaultOutputDirectory(executablePath, "Cindy 应用"),
            Path.Combine("EasyProxy", "Cindy"));
    }

    private static void WithTempDirectory(Action<string> body)
    {
        var tempDirectory = Path.Combine(Path.GetTempPath(), "EasyProxyTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);
        try
        {
            body(tempDirectory);
        }
        finally
        {
            if (Directory.Exists(tempDirectory))
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
        }
    }

    private static void AssertEqual<T>(T expected, T actual, string label)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new InvalidOperationException($"{label}: expected '{expected}', got '{actual}'");
        }
    }

    private static void AssertContains(string text, string expected)
    {
        if (!text.Contains(expected, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"expected to find '{expected}'");
        }
    }

    private static void AssertDoesNotContain(string text, string unexpected)
    {
        if (text.Contains(unexpected, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"did not expect to find '{unexpected}'");
        }
    }
}
