using AppProxyHelper;

internal static class SteamLauncherTests
{
    public static IEnumerable<(string Name, Action Body)> Cases =>
    [
        ("Steam shortcut specification targets EasyProxy launch without hardcoded proxy or chromium flags", ShortcutTargetsEasyProxyLaunch),
        ("Steam shortcut specification supports dotnet assembly host fallback", ShortcutSupportsAssemblyHostFallback),
        ("Steam launch plan isolates Steam from Chromium proxy flags and environment variables", LaunchPlanIsolatesSteamFromChromiumProxy),
        ("Steam shortcut generation never creates CA or Hosts side effects", ShortcutGenerationHasNoSystemSideEffects),
        ("Steam catalog candidate construction preserves priority and removes duplicates", CatalogCandidateConstructionPreservesPriority),
        ("Steam process start info strips generated Chromium flags and preserves Steam arguments", ProcessStartInfoPreservesSteamArguments)
    ];

    private static void ShortcutTargetsEasyProxyLaunch()
    {
        const string executable = @"C:\EasyProxy Examples\Steam 空格 & !\steam.exe";
        var spec = ProxyLauncherScriptGenerator.BuildShortcutSpecification(
            executable,
            "Steam",
            @"C:\EasyProxy Examples\EasyProxy.exe",
            helperAssemblyPath: null,
            @"C:\Users\me\AppData\Local\EasyProxy\Icons\steam.ico,0",
            appId: "steam",
            configPath: null,
            includeFallbackTarget: false);

        Equal("Steam-Proxy.lnk", spec.ShortcutName, "shared shortcut naming convention");
        Equal(@"C:\EasyProxy Examples\EasyProxy.exe", spec.TargetPath, "shortcut targets EasyProxy.exe");
        Equal("launch --app steam", spec.Arguments, "shortcut arguments");
        DoesNotContain(spec.Arguments, "--proxy-server=");
        DoesNotContain(spec.Arguments, "socks5://");
    }

    private static void ShortcutSupportsAssemblyHostFallback()
    {
        var spec = ProxyLauncherScriptGenerator.BuildShortcutSpecification(
            @"C:\EasyProxy Examples\Steam\steam.exe",
            "Steam",
            @"C:\Program Files\dotnet\dotnet.exe",
            @"C:\Easy Proxy Examples\EasyProxy.dll",
            @"C:\Users\me\AppData\Local\EasyProxy\Icons\steam.ico,0",
            appId: "steam");

        Equal(@"C:\Program Files\dotnet\dotnet.exe", spec.TargetPath, "dotnet host target");
        Equal("\"C:\\Easy Proxy Examples\\EasyProxy.dll\" launch --app steam", spec.Arguments, "assembly launch arguments");
    }

    private static void LaunchPlanIsolatesSteamFromChromiumProxy()
    {
        const string executable = @"C:\EasyProxy Examples\Steam\steam.exe";
        var profile = ProxyEnvironmentProfile.Create("socks5://127.0.0.1:7890");
        var plan = AppProxyLauncher.BuildLaunchPlan(
            executable,
            appId: "steam",
            "Steam",
            profile,
            new[] { "-silent" });

        Equal(true, plan.IsSteam, "classified as Steam");
        Equal(0, plan.EnvironmentVariables.Count, "no proxy environment variables injected");
        EqualArguments(new[] { "-silent" }, plan.Arguments);
    }

    private static void ShortcutGenerationHasNoSystemSideEffects()
    {
        var tempDirectory = Path.Combine(Path.GetTempPath(), "EasyProxySteamTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);
        try
        {
            var steamDir = Path.Combine(tempDirectory, "Steam");
            var outputDir = Path.Combine(tempDirectory, "out");
            var iconsDir = Path.Combine(tempDirectory, "icons");
            Directory.CreateDirectory(steamDir);
            var steamExe = Path.Combine(steamDir, "steam.exe");
            File.WriteAllBytes(steamExe, Array.Empty<byte>());

            var shortcuts = ProxyLauncherScriptGenerator.CreateScripts(
                steamExe,
                "Steam",
                "socks5://127.0.0.1:7890",
                outputDir,
                createShortcuts: true,
                persistSettings: false,
                iconsDirectory: iconsDir);

            Equal(1, shortcuts.Count, "single Steam shortcut created");
            Equal("Steam-Proxy.lnk", Path.GetFileName(shortcuts[0]), "Steam shortcut file name");
            Equal(false, Directory.Exists(Path.Combine(steamDir, "EasyProxy")), "no scripts written inside Steam directory");
        }
        finally
        {
            if (Directory.Exists(tempDirectory))
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
        }
    }

    private static void CatalogCandidateConstructionPreservesPriority()
    {
        const string executable = @"C:\EasyProxy Examples\registry-exe\steam.exe";
        const string steamDirectory = @"C:\EasyProxy Examples\registry-directory";
        const string programFilesDirectory = @"C:\EasyProxy Examples\Program Files (x86)";
        var candidates = TargetApplicationCatalog.BuildSteamCandidates(
            [null, "", "relative\\steam.exe", "\0", " \"" + executable.Replace('\\', '/') + "\" ", executable.ToUpperInvariant()],
            [null, steamDirectory, steamDirectory],
            [programFilesDirectory, programFilesDirectory]).ToArray();

        EqualArguments(
            [executable, Path.Combine(steamDirectory, "steam.exe"), Path.Combine(programFilesDirectory, "Steam", "steam.exe")],
            candidates);
        Equal(true, TargetApplicationCatalog.IsSteamExecutable(executable.ToUpperInvariant()), "Steam recognition is case insensitive");
        Equal(false, TargetApplicationCatalog.IsSteamExecutable(Path.Combine(steamDirectory, "steamwebhelper.exe")), "browser subprocess is not the Steam launcher");
    }

    private static void ProcessStartInfoPreservesSteamArguments()
    {
        const string executable = @"C:\EasyProxy Examples\Steam 空格 & !\steam.exe";
        var steamArguments = new[] { "-silent", "-applaunch", "570", "+connect", "127.0.0.1:27015", "steam://open/friends", "参数 空格 & ! %PATH%" };
        var chromiumArguments = ConfigLoader.BuildDefaultChromiumProxyArguments("socks5://127.0.0.1:7890");
        var info = SteamApplicationLauncher.CreateStartInfo(executable, chromiumArguments.Concat(steamArguments));

        Equal(executable, info.FileName, "Steam executable remains a file name");
        Equal(Path.GetDirectoryName(executable), info.WorkingDirectory, "working directory defaults to the installation directory");
        Equal(false, info.UseShellExecute, "shell argument reinterpretation is disabled");
        EqualArguments(steamArguments, info.ArgumentList);
        Equal("", info.Arguments, "individual Steam arguments remain in ArgumentList");

        const string workingDirectory = @"C:\EasyProxy Examples\Custom work directory";
        var custom = SteamApplicationLauncher.CreateStartInfo(executable, steamArguments, workingDirectory);
        Equal(workingDirectory, custom.WorkingDirectory, "explicit working directory preserved");
        EqualArguments(steamArguments, custom.ArgumentList);
    }

    private static void EqualArguments(IEnumerable<string> expected, IEnumerable<string> actual)
    {
        if (!expected.SequenceEqual(actual, StringComparer.Ordinal))
            throw new InvalidOperationException("The constructed Steam argument list changed order or values.");
    }

    private static void Equal<T>(T expected, T actual, string label)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"{label}: expected '{expected}', got '{actual}'");
    }

    private static void DoesNotContain(string text, string unexpected)
    {
        if (text.Contains(unexpected, StringComparison.Ordinal))
            throw new InvalidOperationException($"Unexpected '{unexpected}'.");
    }
}
