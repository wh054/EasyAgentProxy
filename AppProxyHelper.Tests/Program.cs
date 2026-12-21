using AppProxyHelper;
using System.Security.Cryptography;
using System.Text;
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
            ("ChatGPT launcher generation creates one proxy shortcut", ChatGptLauncherGenerationCreatesOneEntry),
            ("Skydive is detected only with its companion and shares the proxied ChatGPT host", SkydiveUsesChatGptHost),
            ("Skydive builds narrow WinDivert interception config for TCP and SOCKS5 UDP", SkydiveTests.Config),
            ("Skydive disposes WinDivert session when launcher pipe disconnects", SkydiveTests.Lease),
            ("Skydive shares one SOCKS5 UDP association per local port with Full-Cone inbound injection", SkydiveTests.SharedUdpRelay),
            ("Skydive bypasses LAN/multicast, excludes self PID, and drops tracked IPv6", SkydiveTests.PacketRewriterAndIPv6),
            ("Skydive retries complete TLS ClientHello before response when upstream closes", SkydiveTests.TcpTlsRetry),
            ("ChatGPT launch mode resolves ask, normal, skydive, and unified catalog", SkydiveTests.ChatGptModeResolution),
            ("shortcut target rebases away from sandbox profile", ShortcutTargetRebasesAwayFromSandboxProfile),
            ("shortcut specification targets EasyProxy launch for known and custom apps", ShortcutSpecificationTargetsEasyProxyLaunch),
            ("cursor launch plan enables Node environment proxy", CursorLauncherEnablesNodeEnvironmentProxy),
            ("ChatGPT launch plan enables Node environment proxy", ChatGptLauncherEnablesNodeEnvironmentProxy),
            ("cursor settings disable custom HTTP2 transport", CursorSettingsDisableCustomHttp2Transport),
            ("claude desktop launch plan uses http proxy argument and service check", ClaudeDesktopLauncherUsesHttpProxyArgument),
            ("claude code settings receive http proxy env", ClaudeCodeSettingsReceiveHttpProxyEnv),
            ("antigravity shim routes cloudcode and generative language", AntigravityShimRoutesAllPrimaryEndpoints),
            ("antigravity binary patch routes generative language", AntigravityBinaryPatchRoutesGenerativeLanguage),
            ("antigravity shim self-heals on app update and preserves pristine on EasyProxy update", AntigravityShimSelfHealsAcrossUpdates),
            ("antigravity IDE cache isolates patched server outside install dir and updates on change", AntigravityIdeCacheIsolatesAndUpdates),
            ("antigravity relay includes generative route, proxy hash header, and bounded retries", AntigravityRelayIncludesCoverageAndRetries),
            ("antigravity relay runtime copies and reuses a dedicated host", AntigravityRelayRuntimeCopiesAndReusesDedicatedHost),
            ("antigravity relay runtime separates changed Node versions", AntigravityRelayRuntimeSeparatesChangedNodeVersions),
            ("antigravity relay process identification requires its entry script", AntigravityRelayProcessIdentificationRequiresEntryScript),
            ("context menu commands pass explorer directory tokens", ContextMenuCommandsPassExplorerDirectoryTokens),
            ("packaged app identity parses WindowsApps path and manifest without Get-AppxPackage", PackagedAppIdentityParsesWithoutAppxCmdlet),
            ("launcher profile store resolves precedence across explicit, config, and saved settings", LauncherProfileStoreResolvesPrecedence),
            ("shortcut icon cache extracts PE icon bytes and falls back cleanly on dummy files", ShortcutIconCacheExtractsAndFallsBackCleanly),
            ("AppX package roots prefer the newest registry package", AppxPackageRootsPreferNewestRegistryPackage),
            ("desktop discovery rejects standalone CLI executables", DesktopDiscoveryRejectsStandaloneCliExecutables),
            ("cindy candidates resolve standard and uninstall paths", CindyCandidatesResolveStandardAndUninstallPaths),
            ("cindy launch plan uses http proxy and restarts unproxied instance", CindyLauncherUsesHttpProxyAndRestartsUnproxiedInstance),
            ("packaged app identity parses execution alias for matched application", PackagedAppIdentityParsesExecutionAliasForMatchedApplication),
            ("packaged execution alias resolution prefers package-scoped path", PackagedExecutionAliasResolutionPrefersPackageScopedPath),
            ("classify app recognizes ChatGPT execution alias", ClassifyAppRecognizesChatGptExecutionAlias),
            ("ChatGPT process evaluation classifies main, children, and CLI", ChatGptProcessEvaluationClassifiesMainChildrenAndCli),
            ("ChatGPT launch plan enables unproxied restart and update watcher", ChatGptLaunchPlanEnablesUnproxiedRestartAndUpdateWatcher),
            ("ChatGPT watcher exits cleanly on normal close", ChatGptWatcherExitsCleanlyOnNormalClose),
            ("ChatGPT watcher takes over unproxied update restart", ChatGptWatcherTakesOverUnproxiedUpdateRestart)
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
            var appDirectory = Path.Combine(tempDirectory, "app");
            Directory.CreateDirectory(appDirectory);
            var executablePath = Path.Combine(appDirectory, "ChatGPT.exe");
            var outputDirectory = Path.Combine(tempDirectory, "launchers");
            var iconsDirectory = Path.Combine(tempDirectory, "icons");
            var codexHome = Path.Combine(tempDirectory, ".codex");
            File.WriteAllBytes(executablePath, Array.Empty<byte>());
            var previousCodexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
            try
            {
                Environment.SetEnvironmentVariable("CODEX_HOME", codexHome);
                var shortcuts = ProxyLauncherScriptGenerator.CreateScripts(
                    executablePath,
                    "ChatGPT 应用",
                    "socks5://127.0.0.1:7890",
                    outputDirectory,
                    createShortcuts: true,
                    persistSettings: false,
                    iconsDirectory: iconsDirectory);

                AssertEqual(1, shortcuts.Count, "shortcut count");
                AssertEqual("ChatGPT-Proxy.lnk", Path.GetFileName(shortcuts[0]), "shortcut name");
                AssertEqual(true, File.Exists(shortcuts[0]), "shortcut file exists");
                AssertEqual(false, Directory.Exists(Path.Combine(appDirectory, "EasyProxy")), "no scripts written inside app directory");
                AssertEqual(true, File.Exists(Path.Combine(codexHome, ".env")), "codex .env written");
            }
            finally
            {
                Environment.SetEnvironmentVariable("CODEX_HOME", previousCodexHome);
            }
        });
    }

    private static void SkydiveUsesChatGptHost()
    {
        WithTempDirectory(root =>
        {
            var host = Path.Combine(root, "ChatGPT.exe");
            File.WriteAllBytes(host, []);
            AssertEqual(null, TargetApplicationCatalog.GetSkydivePreset(host), "older ChatGPT");
            var resources = Directory.CreateDirectory(Path.Combine(root, "resources", "skydive")).FullName;
            File.WriteAllBytes(Path.Combine(resources, "Skydive.exe"), []);
            var preset = TargetApplicationCatalog.GetSkydivePreset(host)!;
            AssertEqual("skydive", preset.Id, "separate app id");
            AssertEqual(host, preset.ExecutablePath, "host executable");
            var profile = ProxyEnvironmentProfile.Create("socks5://127.0.0.1:7890");
            var chat = AppProxyLauncher.BuildLaunchPlan(host, "chatgpt", "ChatGPT", profile);
            var sky = AppProxyLauncher.BuildLaunchPlan(host, preset.Id, preset.Name, profile, ["--extra"]);
            AssertEqual(false, chat.Arguments.Contains("--open-skydive"), "regular ChatGPT unchanged");
            AssertEqual(true, sky.Arguments.SequenceEqual([.. chat.Arguments, "--open-skydive", "--extra"]), "proxy flags and extra args");
            AssertEqual(true, sky.WriteCodexDotEnv && sky.RestartUnproxiedChatGptInstance && sky.WatchChatGptUpdateRestart, "host proxy lifecycle");
            AssertEqual("1", sky.EnvironmentVariables["NODE_USE_ENV_PROXY"], "Node proxy");
            AssertEqual("http://127.0.0.1:7890", sky.EnvironmentVariables["HTTPS_PROXY"], "HTTPS proxy");
            AssertEqual("skydive", sky.IconKey, "separate icon");
            var replay = AppProxyLauncher.BuildLaunchPlan(host, preset.Id, preset.Name, profile, ["--open-skydive"]);
            AssertEqual(1, replay.Arguments.Count(a => a == "--open-skydive"), "one switch");
            var spec = ProxyLauncherScriptGenerator.BuildShortcutSpecification(
                host, preset.Name, Path.Combine(root, "EasyProxy.exe"), null, "skydive.ico,0", preset.Id);
            AssertEqual("Skydive-Proxy.lnk", spec.ShortcutName, "does not overwrite ChatGPT");
            AssertEqual("skydive start --tray", spec.Arguments, "Method 2 tray entry with no versioned path");
        });
    }

    private static void ShortcutTargetRebasesAwayFromSandboxProfile()
    {
        var rebased = ProxyLauncherScriptGenerator.RebaseLocalAppDataPath(
            @"C:\Users\CodexSandboxOffline\AppData\Local\EasyProxy\Icons\chatgpt.ico",
            @"C:\Users\me\AppData\Local");

        AssertEqual(
            @"C:\Users\me\AppData\Local\EasyProxy\Icons\chatgpt.ico",
            rebased,
            "rebased shortcut icon");
    }

    private static void ShortcutSpecificationTargetsEasyProxyLaunch()
    {
        var knownSpec = ProxyLauncherScriptGenerator.BuildShortcutSpecification(
            @"C:\Program Files\WindowsApps\OpenAI.Codex_26.519.2736.0_x64__2p2nqsd0c76g0\app\ChatGPT.exe",
            "ChatGPT 应用",
            @"C:\Program Files\EasyProxy\EasyProxy.exe",
            helperAssemblyPath: null,
            @"C:\Users\me\AppData\Local\EasyProxy\Icons\chatgpt.ico,0",
            appId: "chatgpt",
            configPath: null,
            includeFallbackTarget: false);

        AssertEqual("ChatGPT-Proxy.lnk", knownSpec.ShortcutName, "known shortcut name");
        AssertEqual(@"C:\Program Files\EasyProxy\EasyProxy.exe", knownSpec.TargetPath, "known target path");
        AssertEqual("launch --app chatgpt", knownSpec.Arguments, "known launch args omit versioned path");
        AssertEqual(@"C:\Users\me\AppData\Local\EasyProxy\Icons\chatgpt.ico,0", knownSpec.IconLocation, "cached icon location");

        var customSpec = ProxyLauncherScriptGenerator.BuildShortcutSpecification(
            @"D:\Tools\MyApp\MyApp.exe",
            "MyApp",
            @"C:\Program Files\dotnet\dotnet.exe",
            @"D:\Repo\EasyProxy.dll",
            @"C:\Users\me\AppData\Local\EasyProxy\Icons\MyApp-1234.ico,0",
            appId: null,
            configPath: @"C:\Users\me\AppData\Local\EasyProxy\app-proxy.json",
            includeFallbackTarget: true);

        AssertEqual("MyApp-Proxy.lnk", customSpec.ShortcutName, "custom shortcut name");
        AssertContains(customSpec.Arguments, "\"D:\\Repo\\EasyProxy.dll\" launch --target \"D:\\Tools\\MyApp\\MyApp.exe\" --name \"MyApp\"");
        AssertContains(customSpec.Arguments, "--config \"C:\\Users\\me\\AppData\\Local\\EasyProxy\\app-proxy.json\"");
    }

    private static void CursorLauncherEnablesNodeEnvironmentProxy()
    {
        var profile = ProxyEnvironmentProfile.Create("socks5://127.0.0.1:7890");
        var plan = AppProxyLauncher.BuildLaunchPlan(
            @"C:\Users\me\AppData\Local\Programs\cursor\Cursor.exe",
            appId: "cursor",
            "Cursor 应用",
            profile);

        AssertEqual("1", plan.EnvironmentVariables["NODE_USE_ENV_PROXY"], "NODE_USE_ENV_PROXY");
        AssertEqual(true, plan.Arguments.Contains("--proxy-server=socks5://127.0.0.1:7890", StringComparer.Ordinal), "chromium socks5 arg");
    }

    private static void ChatGptLauncherEnablesNodeEnvironmentProxy()
    {
        var profile = ProxyEnvironmentProfile.Create("socks5://127.0.0.1:7890");
        var plan = AppProxyLauncher.BuildLaunchPlan(
            @"C:\Program Files\WindowsApps\OpenAI.Codex_26.1209.5187.0_x64__2p2nqsd0c76g0\app\ChatGPT.exe",
            appId: "chatgpt",
            "ChatGPT 应用",
            profile);

        AssertEqual("1", plan.EnvironmentVariables["NODE_USE_ENV_PROXY"], "ChatGPT NODE_USE_ENV_PROXY");
        AssertEqual("http://127.0.0.1:7890", plan.EnvironmentVariables["HTTP_PROXY"], "ChatGPT HTTP_PROXY");
        AssertEqual("http://127.0.0.1:7890", plan.EnvironmentVariables["HTTPS_PROXY"], "ChatGPT HTTPS_PROXY");
        AssertEqual(true, plan.Arguments.Contains("--proxy-server=socks5://127.0.0.1:7890", StringComparer.Ordinal), "ChatGPT chromium socks5 arg");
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
        var plan = AppProxyLauncher.BuildLaunchPlan(
            @"C:\Program Files\WindowsApps\Claude_1.0.0.0_x64__pzs8sxrjxfjjc\app\claude.exe",
            appId: "claude",
            "Claude 应用",
            profile);

        AssertEqual(true, plan.Arguments.Contains("--proxy-server=http://127.0.0.1:7890", StringComparer.Ordinal), "http proxy arg");
        AssertEqual(false, plan.Arguments.Contains("--proxy-server=socks5://127.0.0.1:7890", StringComparer.Ordinal), "no socks5 proxy arg");
        AssertEqual(false, plan.EnvironmentVariables.ContainsKey("ALL_PROXY"), "no ALL_PROXY");
        AssertEqual(true, plan.EnsureCoworkVmService, "CoworkVMService check enabled");
        AssertEqual(true, plan.IsPackagedApp, "packaged app activation enabled");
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
                Encoding.ASCII);

            AntigravityLanguageServerShim.PatchCloudCodeUrls(binaryPath);

            var patched = File.ReadAllText(binaryPath, Encoding.ASCII);
            AssertContains(patched, AntigravityCloudCodeRelay.GenerativeLanguageRelayUrl);
            AssertDoesNotContain(patched, "https://generativelanguage.googleapis.com");
            AssertEqual(
                "https://generativelanguage.googleapis.com".Length,
                AntigravityCloudCodeRelay.GenerativeLanguageRelayUrl.Length,
                "binary patch URL length");
        });
    }

    private static void AntigravityShimSelfHealsAcrossUpdates()
    {
        WithTempDirectory(tempDirectory =>
        {
            var appDir = Path.Combine(tempDirectory, "Antigravity");
            var binDir = Path.Combine(appDir, "resources", "bin");
            Directory.CreateDirectory(binDir);
            var appExe = Path.Combine(appDir, "Antigravity.exe");
            File.WriteAllBytes(appExe, Array.Empty<byte>());

            var languageServerPath = Path.Combine(binDir, "language_server.exe");
            var pristinePath = Path.Combine(binDir, "language_server.easyproxy-pristine.exe");
            var originalPath = Path.Combine(binDir, "language_server.easyproxy-original.exe");
            var stateDir = Path.Combine(tempDirectory, "state");

            var shimV1Path = Path.Combine(tempDirectory, "shim-v1.exe");
            var shimV2Path = Path.Combine(tempDirectory, "shim-v2.exe");
            File.WriteAllText(shimV1Path, "EASYPROXY_SHIM_V1", Encoding.ASCII);
            File.WriteAllText(shimV2Path, "EASYPROXY_SHIM_V2", Encoding.ASCII);

            // Initial install with app v1.
            var realV1Content = "REAL_LS_V1:https://cloudcode-pa.googleapis.com";
            File.WriteAllText(languageServerPath, realV1Content, Encoding.ASCII);
            AntigravityLanguageServerShim.InstallForAntigravity(appExe, shimV1Path, stateDir);

            AssertEqual("EASYPROXY_SHIM_V1", File.ReadAllText(languageServerPath, Encoding.ASCII), "shim v1 installed");
            AssertEqual(realV1Content, File.ReadAllText(pristinePath, Encoding.ASCII), "pristine v1 backed up");
            AssertDoesNotContain(File.ReadAllText(originalPath, Encoding.ASCII), "https://cloudcode-pa.googleapis.com");

            // Fast-path idempotent check should not touch file timestamp.
            var originalTime = new DateTime(2005, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(originalPath, originalTime);
            AntigravityLanguageServerShim.InstallForAntigravity(appExe, shimV1Path, stateDir);
            AssertEqual(originalTime, File.GetLastWriteTimeUtc(originalPath), "fast path skips rewrite");

            // Simulate Antigravity app update overwriting language_server.exe with v2 real binary.
            var realV2Content = "REAL_LS_V2:https://daily-cloudcode-pa.googleapis.com";
            File.WriteAllText(languageServerPath, realV2Content, Encoding.ASCII);
            AntigravityLanguageServerShim.InstallForAntigravity(appExe, shimV1Path, stateDir);

            AssertEqual(realV2Content, File.ReadAllText(pristinePath, Encoding.ASCII), "pristine refreshed to v2");
            AssertContains(File.ReadAllText(originalPath, Encoding.ASCII), "REAL_LS_V2:");
            AssertDoesNotContain(File.ReadAllText(originalPath, Encoding.ASCII), "https://daily-cloudcode-pa.googleapis.com");
            AssertEqual("EASYPROXY_SHIM_V1", File.ReadAllText(languageServerPath, Encoding.ASCII), "shim v1 reinstalled after app update");

            // Simulate EasyProxy upgrade (shim v1 -> shim v2): updates shim without losing v2 pristine!
            AntigravityLanguageServerShim.InstallForAntigravity(appExe, shimV2Path, stateDir);
            AssertEqual("EASYPROXY_SHIM_V2", File.ReadAllText(languageServerPath, Encoding.ASCII), "shim upgraded to v2");
            AssertEqual(realV2Content, File.ReadAllText(pristinePath, Encoding.ASCII), "pristine v2 preserved across EasyProxy upgrade");
        });
    }

    private static void AntigravityIdeCacheIsolatesAndUpdates()
    {
        WithTempDirectory(tempDirectory =>
        {
            var ideDir = Path.Combine(tempDirectory, "Antigravity IDE");
            var ideBinDir = Path.Combine(ideDir, "resources", "app", "extensions", "antigravity", "bin");
            Directory.CreateDirectory(ideBinDir);
            var ideExe = Path.Combine(ideDir, "Antigravity IDE.exe");
            File.WriteAllBytes(ideExe, Array.Empty<byte>());

            var sourceServer = Path.Combine(ideBinDir, "language_server_windows_x64.exe");
            var cacheRoot = Path.Combine(tempDirectory, "ide-cache");

            File.WriteAllText(sourceServer, "IDE_V1:https://cloudcode-pa.googleapis.com", Encoding.ASCII);
            var patchedV1 = AntigravityLanguageServerShim.InstallForAntigravityIde(ideExe, cacheRoot);

            AssertEqual(true, File.Exists(patchedV1), "cached patched v1 exists");
            AssertEqual(true, patchedV1.StartsWith(cacheRoot, StringComparison.OrdinalIgnoreCase), "patched server resides inside cache dir");
            AssertEqual(1, Directory.GetFiles(ideBinDir).Length, "IDE bin dir not polluted with extra files");
            AssertDoesNotContain(File.ReadAllText(patchedV1, Encoding.ASCII), "https://cloudcode-pa.googleapis.com");

            // Unchanged source reuses the exact same cached binary.
            var patchedV1Again = AntigravityLanguageServerShim.InstallForAntigravityIde(ideExe, cacheRoot);
            AssertEqual(patchedV1, patchedV1Again, "reused cached v1 path");

            // Updating source server produces a new hashed cache binary.
            File.WriteAllText(sourceServer, "IDE_V2_UPDATED:https://generativelanguage.googleapis.com", Encoding.ASCII);
            var patchedV2 = AntigravityLanguageServerShim.InstallForAntigravityIde(ideExe, cacheRoot);
            AssertEqual(false, string.Equals(patchedV1, patchedV2, StringComparison.OrdinalIgnoreCase), "updated IDE produces new cached path");
            AssertContains(File.ReadAllText(patchedV2, Encoding.ASCII), "IDE_V2_UPDATED:");
            AssertDoesNotContain(File.ReadAllText(patchedV2, Encoding.ASCII), "https://generativelanguage.googleapis.com");
            AssertEqual(1, Directory.GetFiles(ideBinDir).Length, "IDE bin dir remains untouched after update");
        });
    }

    private static void AntigravityRelayIncludesCoverageAndRetries()
    {
        var script = AntigravityCloudCodeRelay.ScriptContent;
        AssertContains(script, "https://generativelanguage.googleapis.com");
        AssertContains(script, "const GENERATIVE_LANGUAGE_PREFIX = \"/__easyproxy/gemini\"");
        AssertContains(script, "x-easyproxy-proxy-sha256");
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

    private static void PackagedAppIdentityParsesWithoutAppxCmdlet()
    {
        WithTempDirectory(tempDirectory =>
        {
            var packageRoot = Path.Combine(
                tempDirectory,
                "WindowsApps",
                "OpenAI.Codex_26.1016.6573.0_x64__2p2nqsd0c76g0");
            var appDir = Path.Combine(packageRoot, "app");
            Directory.CreateDirectory(appDir);
            var exePath = Path.Combine(appDir, "ChatGPT.exe");
            File.WriteAllBytes(exePath, Array.Empty<byte>());
            File.WriteAllText(
                Path.Combine(packageRoot, "AppxManifest.xml"),
                """
                <Package>
                  <Applications>
                    <Application Id="Codex" Executable="app\Codex.exe" />
                    <Application Id="Skydive" Executable="app/ChatGPT.exe" xmlns:uap10="urn:uap10" uap10:Parameters="--open-skydive" />
                    <Application Id="ChatGPT" Executable="app\ChatGPT.exe" />
                  </Applications>
                </Package>
                """);

            var identity = AppProxyLauncher.TryParsePackagedAppIdentity(exePath);
            AssertEqual("OpenAI.Codex_2p2nqsd0c76g0!ChatGPT", identity?.AppUserModelId, "parsed AUMID");
        });
    }

    private static void LauncherProfileStoreResolvesPrecedence()
    {
        WithTempDirectory(tempDirectory =>
        {
            var storePath = Path.Combine(tempDirectory, "launcher-settings.json");
            var configPath = Path.Combine(tempDirectory, "app-proxy.json");

            ConfigLoader.Save(configPath, new AppProxyConfig
            {
                ProxyUri = "http://127.0.0.1:8888",
                NoProxy = new[] { "localhost", "10.0.0.1" }
            });
            LauncherProfileStore.Save("socks5://127.0.0.1:7890", new[] { "localhost" }, configPath, storePath);

            // Linked ConfigPath takes precedence when it exists and is valid.
            var fromLinkedConfig = LauncherProfileStore.ResolveProxyConfig(storePath: storePath);
            AssertEqual("http://127.0.0.1:8888", fromLinkedConfig.ProxyUri, "linked config proxy");
            AssertEqual(true, fromLinkedConfig.NoProxy.Contains("10.0.0.1", StringComparer.Ordinal), "linked config noProxy");

            // Explicit --proxy overrides everything else.
            var fromExplicitProxy = LauncherProfileStore.ResolveProxyConfig(
                explicitProxyUri: "socks5://127.0.0.1:10808",
                storePath: storePath);
            AssertEqual("socks5://127.0.0.1:10808", fromExplicitProxy.ProxyUri, "explicit proxy override");

            // Deleting linked config falls back to launcher-settings.json stored values.
            File.Delete(configPath);
            var fromSavedStore = LauncherProfileStore.ResolveProxyConfig(storePath: storePath);
            AssertEqual("socks5://127.0.0.1:7890", fromSavedStore.ProxyUri, "saved store fallback proxy");
        });
    }

    private static void ShortcutIconCacheExtractsAndFallsBackCleanly()
    {
        WithTempDirectory(tempDirectory =>
        {
            var iconsDir = Path.Combine(tempDirectory, "icons");

            // Missing executable falls back gracefully to executablePath,0 without throwing.
            var missingExe = Path.Combine(tempDirectory, "missing.exe");
            var missingFallback = ShortcutIconCache.EnsureIconCached(missingExe, "missing", iconsDir);
            AssertEqual(missingExe + ",0", missingFallback, "missing exe icon fallback");

            // Empty/non-PE dummy exe does not throw even though PE icon extraction yields no resources.
            var dummyExe = Path.Combine(tempDirectory, "dummy.exe");
            File.WriteAllBytes(dummyExe, Array.Empty<byte>());
            var dummyLocation = ShortcutIconCache.EnsureIconCached(dummyExe, "dummy", iconsDir);
            AssertEqual(true, dummyLocation.EndsWith(",0", StringComparison.Ordinal), "dummy exe icon location suffix");

            // Real PE with embedded icon (EasyProxy.exe itself or cmd.exe / notepad.exe) caches a valid .ico.
            var peCandidate = new[]
            {
                Path.Combine(AppContext.BaseDirectory, "EasyProxy.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "notepad.exe")
            }.FirstOrDefault(File.Exists);

            if (peCandidate is not null)
            {
                var iconBytes = ShortcutIconCache.TryExtractIconBytes(peCandidate);
                AssertEqual(true, iconBytes is { Length: > 6 }, "extracted ICO bytes");
                var cachedLocation = ShortcutIconCache.EnsureIconCached(peCandidate, "realapp", iconsDir);
                var expectedIconPath = Path.Combine(iconsDir, "realapp.ico");
                AssertEqual(expectedIconPath + ",0", cachedLocation, "cached icon location");
                AssertEqual(true, File.Exists(expectedIconPath), "cached icon file written");

                var fixedTime = new DateTime(2004, 5, 6, 7, 8, 9, DateTimeKind.Utc);
                File.SetLastWriteTimeUtc(expectedIconPath, fixedTime);
                ShortcutIconCache.EnsureIconCached(peCandidate, "realapp", iconsDir);
                AssertEqual(fixedTime, File.GetLastWriteTimeUtc(expectedIconPath), "unchanged icon cache not rewritten");
            }
        });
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
        var plan = AppProxyLauncher.BuildLaunchPlan(
            executablePath,
            appId: "cindy",
            "Cindy 应用",
            profile);

        AssertEqual("http://127.0.0.1:7890", plan.EnvironmentVariables["HTTP_PROXY"], "Cindy HTTP_PROXY");
        AssertEqual("http://127.0.0.1:7890", plan.EnvironmentVariables["HTTPS_PROXY"], "Cindy HTTPS_PROXY");
        AssertEqual(false, plan.EnvironmentVariables.ContainsKey("ALL_PROXY"), "Cindy omits ALL_PROXY");
        AssertEqual(true, plan.Arguments.Contains("--proxy-server=http://127.0.0.1:7890", StringComparer.Ordinal), "Cindy chromium http proxy");
        AssertEqual(true, plan.RestartUnproxiedCindyInstance, "Cindy restarts unproxied instance");
        AssertEqual("Cindy-Proxy.lnk", ProxyLauncherScriptGenerator.GetShortcutName(executablePath, "Cindy 应用")!, "cindy shortcut name");
    }

    private static void PackagedAppIdentityParsesExecutionAliasForMatchedApplication()
    {
        WithTempDirectory(tempDirectory =>
        {
            var packageRoot = Path.Combine(
                tempDirectory,
                "WindowsApps",
                "OpenAI.Codex_26.1201.5006.0_x64__2p2nqsd0c76g0");
            var appDir = Path.Combine(packageRoot, "app");
            var helperDir = Path.Combine(appDir, "resources");
            Directory.CreateDirectory(helperDir);

            var chatGptExe = Path.Combine(appDir, "ChatGPT.exe");
            var runnerExe = Path.Combine(helperDir, "codex-command-runner.exe");
            var codexExe = Path.Combine(appDir, "Codex.exe");
            File.WriteAllBytes(chatGptExe, Array.Empty<byte>());
            File.WriteAllBytes(runnerExe, Array.Empty<byte>());
            File.WriteAllBytes(codexExe, Array.Empty<byte>());

            var manifestPath = Path.Combine(packageRoot, "AppxManifest.xml");
            File.WriteAllText(
                manifestPath,
                """
                <?xml version="1.0" encoding="utf-8"?>
                <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"
                         xmlns:uap3="http://schemas.microsoft.com/appx/manifest/uap/windows10/3"
                         xmlns:desktop="http://schemas.microsoft.com/appx/manifest/desktop/windows10">
                  <Applications>
                    <Application Id="App" Executable="app/ChatGPT.exe" EntryPoint="Windows.FullTrustApplication">
                      <Extensions>
                        <uap3:Extension Category="windows.appExecutionAlias">
                          <uap3:AppExecutionAlias>
                            <desktop:ExecutionAlias Alias="chatgpt-desktop.exe" />
                          </uap3:AppExecutionAlias>
                        </uap3:Extension>
                      </Extensions>
                    </Application>
                    <Application Id="NoAliasApp" Executable="app/Codex.exe" EntryPoint="Windows.FullTrustApplication" />
                    <Application Id="CodexCoreCommandRunner" Executable="app/resources/codex-command-runner.exe" EntryPoint="Windows.FullTrustApplication">
                      <Extensions>
                        <uap3:Extension Category="windows.appExecutionAlias" Executable="app/resources/codex-command-runner.exe">
                          <uap3:AppExecutionAlias>
                            <desktop:ExecutionAlias Alias="codex-core-command-runner.exe" />
                          </uap3:AppExecutionAlias>
                        </uap3:Extension>
                      </Extensions>
                    </Application>
                  </Applications>
                </Package>
                """);

            var chatGptIdentity = AppProxyLauncher.TryParsePackagedAppIdentity(chatGptExe);
            AssertEqual("OpenAI.Codex_2p2nqsd0c76g0!App", chatGptIdentity?.AppUserModelId, "ChatGPT AUMID");
            AssertEqual("chatgpt-desktop.exe", chatGptIdentity?.ExecutionAlias, "ChatGPT execution alias");

            var noAliasIdentity = AppProxyLauncher.TryParsePackagedAppIdentity(codexExe);
            AssertEqual("OpenAI.Codex_2p2nqsd0c76g0!NoAliasApp", noAliasIdentity?.AppUserModelId, "NoAlias AUMID");
            AssertEqual<string?>(null, noAliasIdentity?.ExecutionAlias, "NoAlias execution alias");

            var runnerIdentity = AppProxyLauncher.TryParsePackagedAppIdentity(runnerExe);
            AssertEqual("codex-core-command-runner.exe", runnerIdentity?.ExecutionAlias, "Runner execution alias");

            File.WriteAllText(
                manifestPath,
                """
                <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"
                         xmlns:uap3="http://schemas.microsoft.com/appx/manifest/uap/windows10/3"
                         xmlns:desktop="http://schemas.microsoft.com/appx/manifest/desktop/windows10">
                  <Applications>
                    <Application Id="App" Executable="app/ChatGPT.exe">
                      <Extensions>
                        <uap3:Extension Category="windows.appExecutionAlias">
                          <uap3:AppExecutionAlias>
                            <desktop:ExecutionAlias Alias="..\evil.exe" />
                          </uap3:AppExecutionAlias>
                        </uap3:Extension>
                      </Extensions>
                    </Application>
                  </Applications>
                </Package>
                """);

            var invalidAliasIdentity = AppProxyLauncher.TryParsePackagedAppIdentity(chatGptExe);
            AssertEqual<string?>(null, invalidAliasIdentity?.ExecutionAlias, "invalid traversal alias rejected");
        });
    }

    private static void PackagedExecutionAliasResolutionPrefersPackageScopedPath()
    {
        WithTempDirectory(localAppData =>
        {
            var identity = new PackagedAppIdentity(
                "OpenAI.Codex_2p2nqsd0c76g0",
                "App",
                "chatgpt-desktop.exe");

            var windowsApps = Path.Combine(localAppData, "Microsoft", "WindowsApps");
            var scopedDir = Path.Combine(windowsApps, identity.FamilyName);
            Directory.CreateDirectory(scopedDir);

            var scopedAlias = Path.Combine(scopedDir, "chatgpt-desktop.exe");
            var globalAlias = Path.Combine(windowsApps, "chatgpt-desktop.exe");
            File.WriteAllBytes(scopedAlias, Array.Empty<byte>());
            File.WriteAllBytes(globalAlias, Array.Empty<byte>());

            AssertEqual(
                scopedAlias,
                AppProxyLauncher.TryResolvePackagedExecutionAliasPath(identity, localAppData),
                "prefers package-scoped execution alias");

            File.Delete(scopedAlias);
            AssertEqual(
                globalAlias,
                AppProxyLauncher.TryResolvePackagedExecutionAliasPath(identity, localAppData),
                "falls back to global execution alias");

            File.Delete(globalAlias);
            AssertEqual<string?>(
                null,
                AppProxyLauncher.TryResolvePackagedExecutionAliasPath(identity, localAppData),
                "returns null when no execution alias exists");
        });
    }

    private static void ClassifyAppRecognizesChatGptExecutionAlias()
    {
        var kind = AppProxyLauncher.ClassifyApp(
            @"C:\Users\me\AppData\Local\Microsoft\WindowsApps\chatgpt-desktop.exe",
            appId: null,
            displayName: string.Empty);
        AssertEqual(TargetAppKind.ChatGpt, kind, "chatgpt-desktop alias classification");
    }

    private static void ChatGptProcessEvaluationClassifiesMainChildrenAndCli()
    {
        var snapshot = new ChatGptProcessSnapshot[]
        {
            new(101, "ChatGPT", "\"C:\\Users\\me\\AppData\\Local\\Microsoft\\WindowsApps\\OpenAI.Codex_2p2nqsd0c76g0\\chatgpt-desktop.exe\" --disable-quic --proxy-server=socks5://127.0.0.1:7890"),
            new(102, "ChatGPT", "\"C:\\Program Files\\WindowsApps\\OpenAI.Codex_26.1212.2500.0_x64__2p2nqsd0c76g0\\app\\ChatGPT.exe\" --type=renderer --lang=zh-CN"),
            new(103, "ChatGPT", "\"C:\\Program Files\\WindowsApps\\OpenAI.Codex_26.1212.2500.0_x64__2p2nqsd0c76g0\\app\\ChatGPT.exe\" --codex-update-attempt=00081950-a128-4b96-917b-3cbdfe8877a8"),
            new(104, "codex", "\"C:\\Program Files\\WindowsApps\\OpenAI.Codex_26.1212.2500.0_x64__2p2nqsd0c76g0\\app\\resources\\codex.exe\" app-server"),
            new(105, "codex", "\"C:\\Users\\me\\AppData\\Roaming\\npm\\codex.exe\" --help")
        };

        var eval = ChatGptUpdateRestartWatcher.EvaluateProcesses(snapshot);
        AssertEqual(1, eval.ProxiedMainProcessIds.Count, "proxied main count");
        AssertEqual(101, eval.ProxiedMainProcessIds[0], "proxied main pid");
        AssertEqual(1, eval.UnproxiedMainProcessIds.Count, "unproxied main count");
        AssertEqual(103, eval.UnproxiedMainProcessIds[0], "unproxied main pid");
        AssertEqual(true, eval.HasUpdateRestartProcess, "detected update restart arg");
        AssertEqual(3, eval.AllDesktopProcessIds.Count, "desktop process count excludes standalone codex CLI");
        AssertEqual(false, eval.AllDesktopProcessIds.Contains(104), "bundled codex.exe excluded");
        AssertEqual(false, eval.AllDesktopProcessIds.Contains(105), "standalone codex CLI excluded");
    }

    private static void ChatGptLaunchPlanEnablesUnproxiedRestartAndUpdateWatcher()
    {
        var profile = ProxyEnvironmentProfile.Create("socks5://127.0.0.1:7890");
        var chatGptPlan = AppProxyLauncher.BuildLaunchPlan(
            @"C:\Program Files\WindowsApps\OpenAI.Codex_26.1212.2500.0_x64__2p2nqsd0c76g0\app\ChatGPT.exe",
            appId: "chatgpt",
            "ChatGPT 应用",
            profile);
        var cursorPlan = AppProxyLauncher.BuildLaunchPlan(
            @"C:\Users\me\AppData\Local\Programs\cursor\Cursor.exe",
            appId: "cursor",
            "Cursor 应用",
            profile);

        AssertEqual(true, chatGptPlan.RestartUnproxiedChatGptInstance, "ChatGPT restarts unproxied instance");
        AssertEqual(true, chatGptPlan.WatchChatGptUpdateRestart, "ChatGPT enables update restart watcher");
        AssertEqual(false, cursorPlan.RestartUnproxiedChatGptInstance, "Cursor does not restart ChatGPT");
        AssertEqual(false, cursorPlan.WatchChatGptUpdateRestart, "Cursor does not enable ChatGPT watcher");
    }

    private static void ChatGptWatcherExitsCleanlyOnNormalClose()
    {
        var current = new List<ChatGptProcessSnapshot>
        {
            new(100, "ChatGPT", "\"chatgpt-desktop.exe\" --proxy-server=socks5://127.0.0.1:7890")
        };
        var terminated = 0;
        var relaunched = 0;
        var waitedPids = new List<int>();

        ChatGptUpdateRestartWatcher.RunWatcherLoopAsync(
            initialProcessId: 100,
            captureProcesses: () => current.ToArray(),
            waitForProcessExitAsync: (pid, _) =>
            {
                waitedPids.Add(pid);
                current.Clear();
                return Task.CompletedTask;
            },
            terminateUnproxiedAsync: _ =>
            {
                terminated++;
                return Task.CompletedTask;
            },
            relaunchWithProxyAsync: () =>
            {
                relaunched++;
                return Task.FromResult<int?>(null);
            },
            delayAsync: (_, _) => Task.CompletedTask,
            logger: null,
            CancellationToken.None,
            startupWaitWindow: TimeSpan.FromMilliseconds(50),
            restartWatchWindow: TimeSpan.FromMilliseconds(100),
            updateReplayGracePeriod: TimeSpan.FromMilliseconds(10),
            pollInterval: TimeSpan.FromMilliseconds(25)).GetAwaiter().GetResult();

        AssertEqual(1, waitedPids.Count, "waited once");
        AssertEqual(100, waitedPids[0], "waited pid 100");
        AssertEqual(0, terminated, "no unproxied termination on normal close");
        AssertEqual(0, relaunched, "no relaunch on normal close");
    }

    private static void ChatGptWatcherTakesOverUnproxiedUpdateRestart()
    {
        var current = new List<ChatGptProcessSnapshot>
        {
            new(100, "ChatGPT", "\"chatgpt-desktop.exe\" --proxy-server=socks5://127.0.0.1:7890")
        };
        var terminatedPids = new List<int>();
        var relaunched = 0;
        var waitedPids = new List<int>();

        ChatGptUpdateRestartWatcher.RunWatcherLoopAsync(
            initialProcessId: 100,
            captureProcesses: () => current.ToArray(),
            waitForProcessExitAsync: (pid, _) =>
            {
                waitedPids.Add(pid);
                current.Clear();
                if (pid == 100)
                {
                    // Simulate sihost.exe relaunching an unproxied ChatGPT after MSIX update.
                    current.Add(new ChatGptProcessSnapshot(
                        200,
                        "ChatGPT",
                        "\"C:\\Program Files\\WindowsApps\\OpenAI.Codex_26.1212.2500.0_x64__2p2nqsd0c76g0\\app\\ChatGPT.exe\" --codex-update-attempt=abc"));
                }

                return Task.CompletedTask;
            },
            terminateUnproxiedAsync: pids =>
            {
                terminatedPids.AddRange(pids);
                current.RemoveAll(p => pids.Contains(p.ProcessId));
                return Task.CompletedTask;
            },
            relaunchWithProxyAsync: () =>
            {
                relaunched++;
                current.Add(new ChatGptProcessSnapshot(
                    300,
                    "ChatGPT",
                    "\"chatgpt-desktop.exe\" --proxy-server=socks5://127.0.0.1:7890"));
                return Task.FromResult<int?>(300);
            },
            delayAsync: (_, _) => Task.CompletedTask,
            logger: null,
            CancellationToken.None,
            startupWaitWindow: TimeSpan.FromMilliseconds(50),
            restartWatchWindow: TimeSpan.FromMilliseconds(100),
            updateReplayGracePeriod: TimeSpan.FromMilliseconds(10),
            pollInterval: TimeSpan.FromMilliseconds(25)).GetAwaiter().GetResult();

        AssertEqual(2, waitedPids.Count, "tracked initial and relaunched pids");
        AssertEqual(100, waitedPids[0], "first tracked pid");
        AssertEqual(300, waitedPids[1], "second tracked pid after takeover");
        AssertEqual(1, terminatedPids.Count, "terminated unproxied pid count");
        AssertEqual(200, terminatedPids[0], "terminated unproxied pid 200");
        AssertEqual(1, relaunched, "relaunched once");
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
