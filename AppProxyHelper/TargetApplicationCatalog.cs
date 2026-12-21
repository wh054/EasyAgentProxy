using Microsoft.Win32;

namespace AppProxyHelper;

internal sealed record TargetApplicationPreset(string Id, string Name, string ExecutablePath)
{
    public override string ToString() => Name;
}

internal static class TargetApplicationCatalog
{
    public static IReadOnlyList<TargetApplicationPreset> FindInstalled()
    {
        var presets = new List<TargetApplicationPreset>();
        var chatGpt = FindFirstExistingFile(GetChatGptCandidates());
        if (chatGpt is not null)
        {
            presets.Add(new TargetApplicationPreset("chatgpt", "ChatGPT 应用", chatGpt));
        }
        AddTargetPreset(presets, "cursor", "Cursor 应用", GetCursorCandidates());
        AddTargetPreset(presets, "claude", "Claude 应用", GetClaudeCandidates());
        AddTargetPreset(presets, "cindy", "Cindy 应用", GetCindyCandidates());
        AddTargetPreset(presets, "antigravity", "Antigravity 应用", GetAntigravityCandidates());
        AddTargetPreset(presets, "antigravity-ide", "Antigravity IDE", GetAntigravityIdeCandidates());
        AddTargetPreset(presets, "steam", "Steam", GetSteamCandidates());
        return presets;
    }

    public static TargetApplicationPreset? FindInstalledById(string id)
    {
        if (id.Equals("codex", StringComparison.OrdinalIgnoreCase))
        {
            id = "chatgpt";
        }

        if (id.Equals("skydive", StringComparison.OrdinalIgnoreCase))
        {
            var chatGpt = FindFirstExistingFile(GetChatGptCandidates());
            return chatGpt is not null ? GetSkydivePreset(chatGpt) : null;
        }

        return FindInstalled()
            .FirstOrDefault(app => app.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
    }

    public static string GuessNameFromPath(string executablePath)
    {
        if (IsSteamExecutable(executablePath))
        {
            return "Steam";
        }

        var name = Path.GetFileNameWithoutExtension(executablePath);
        return string.IsNullOrWhiteSpace(name) ? "Electron App" : name;
    }

    private static void AddTargetPreset(
        ICollection<TargetApplicationPreset> presets,
        string id,
        string name,
        IEnumerable<string> candidates)
    {
        var executablePath = FindFirstExistingFile(candidates);
        if (executablePath is not null)
        {
            presets.Add(new TargetApplicationPreset(id, name, executablePath));
        }
    }

    internal static bool IsSteamExecutable(string executablePath)
    {
        return Path.GetFileName(executablePath).Equals("steam.exe", StringComparison.OrdinalIgnoreCase);
    }

    internal static string? FindFirstExistingFile(IEnumerable<string> candidates)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(candidate);
            }
            catch
            {
                continue;
            }

            if (!seen.Add(fullPath))
            {
                continue;
            }

            try
            {
                if (File.Exists(fullPath))
                {
                    return fullPath;
                }
            }
            catch
            {
                // Some packaged app directories can be permission-restricted.
            }
        }

        return null;
    }

    internal static TargetApplicationPreset? GetSkydivePreset(string chatGptPath)
    {
        // The MSIX entry point is ChatGPT.exe --open-skydive. The companion
        // needs the host to establish its settings connection and account.
        var directory = Path.GetDirectoryName(chatGptPath);
        return directory is not null
            && Path.GetFileName(chatGptPath).Equals("ChatGPT.exe", StringComparison.OrdinalIgnoreCase)
            && File.Exists(Path.Combine(directory, "resources", "skydive", "Skydive.exe"))
            ? new TargetApplicationPreset("skydive", "Skydive", chatGptPath)
            : null;
    }

    private static IEnumerable<string> GetChatGptCandidates()
    {
        // The ChatGPT desktop app still uses the OpenAI.Codex package identity.
        // Prefer ChatGPT.exe, but keep Codex.exe candidates as a compatibility fallback for
        // installs that haven't updated yet.
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(programFiles))
        {
            foreach (var packageDirectory in GetAppxPackageInstallLocations("OpenAI.Codex"))
            {
                yield return Path.Combine(packageDirectory, "app", "ChatGPT.exe");
                yield return Path.Combine(packageDirectory, "app", "Codex.exe");
            }

            var windowsApps = Path.Combine(programFiles, "WindowsApps");
            foreach (var packageDirectory in EnumerateWindowsAppPackageDirectories(
                windowsApps,
                "OpenAI.Codex",
                "2p2nqsd0c76g0"))
            {
                yield return Path.Combine(packageDirectory, "app", "ChatGPT.exe");
                yield return Path.Combine(packageDirectory, "app", "Codex.exe");
            }
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            yield return Path.Combine(localAppData, "Programs", "ChatGPT", "ChatGPT.exe");
            yield return Path.Combine(localAppData, "Programs", "Codex", "Codex.exe");
            yield return Path.Combine(localAppData, "Programs", "codex", "Codex.exe");
        }

        foreach (var fileName in new[] { "ChatGPT.exe", "Codex.exe" })
        {
            foreach (var executable in FindExecutablesOnPath(fileName))
            {
                var desktopExecutable = GetDesktopExecutableCandidate(executable);
                if (desktopExecutable is not null)
                {
                    yield return desktopExecutable;
                }
            }
        }
    }

    internal static string? GetDesktopExecutableCandidate(string executable)
    {
        var directory = Path.GetDirectoryName(executable);
        if (string.IsNullOrWhiteSpace(directory))
        {
            return null;
        }

        // Electron desktop apps have resources beside the main executable. PATH can
        // instead contain standalone Codex/Claude CLI binaries with the same name.
        var appDirectory = Path.GetFileName(directory).Equals("resources", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(directory)
            : directory;
        return !string.IsNullOrWhiteSpace(appDirectory)
            && Directory.Exists(Path.Combine(appDirectory, "resources"))
            ? Path.Combine(appDirectory, Path.GetFileName(executable))
            : null;
    }

    private static IEnumerable<string> FindExecutablesOnPath(string fileName)
    {
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(path))
        {
            yield break;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in path.Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                continue;
            }

            string candidate;
            try
            {
                candidate = Path.Combine(directory.Trim(), fileName);
            }
            catch
            {
                continue;
            }

            if (!seen.Add(candidate))
            {
                continue;
            }

            if (File.Exists(candidate))
            {
                yield return candidate;
            }
        }
    }

    private static IEnumerable<string> GetCursorCandidates()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            yield return Path.Combine(localAppData, "Programs", "cursor", "Cursor.exe");
            yield return Path.Combine(localAppData, "Programs", "Cursor", "Cursor.exe");
        }

        foreach (var programFiles in GetProgramFilesDirectories())
        {
            yield return Path.Combine(programFiles, "Cursor", "Cursor.exe");
        }
    }

    private static IEnumerable<string> GetClaudeCandidates()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(programFiles))
        {
            foreach (var packageDirectory in GetAppxPackageInstallLocations("Claude"))
            {
                yield return Path.Combine(packageDirectory, "app", "claude.exe");
            }

            var windowsApps = Path.Combine(programFiles, "WindowsApps");
            foreach (var packageDirectory in EnumerateWindowsAppPackageDirectories(
                windowsApps,
                "Claude",
                "pzs8sxrjxfjjc"))
            {
                yield return Path.Combine(packageDirectory, "app", "claude.exe");
            }
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            yield return Path.Combine(localAppData, "Programs", "Claude", "claude.exe");
            yield return Path.Combine(localAppData, "Programs", "claude", "claude.exe");
        }

        foreach (var executable in FindExecutablesOnPath("claude.exe"))
        {
            var desktopExecutable = GetDesktopExecutableCandidate(executable);
            if (desktopExecutable is not null)
            {
                yield return desktopExecutable;
            }
        }
    }

    private static IEnumerable<string> GetCindyCandidates()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidates = BuildCindyCandidates(
            string.IsNullOrWhiteSpace(localAppData) ? Array.Empty<string?>() : new string?[] { localAppData },
            GetProgramFilesDirectories(),
            ReadCindyUninstallLocations());
        foreach (var candidate in candidates)
        {
            yield return candidate;
        }

        foreach (var executable in FindExecutablesOnPath("Cindy.exe"))
        {
            var desktopExecutable = GetDesktopExecutableCandidate(executable);
            if (desktopExecutable is not null)
            {
                yield return desktopExecutable;
            }
        }
    }

    internal static IReadOnlyList<string> BuildCindyCandidates(
        IEnumerable<string?> localAppDataDirectories,
        IEnumerable<string?> programFilesDirectories,
        IEnumerable<string?> uninstallLocations)
    {
        var candidates = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddDirectoryCandidate(string? directory)
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                return;
            }

            try
            {
                var path = directory.Trim().Trim('"').Replace('/', Path.DirectorySeparatorChar);
                if (!Path.IsPathFullyQualified(path))
                {
                    return;
                }

                var candidate = Path.GetFullPath(Path.Combine(path, "Cindy.exe"));
                if (Path.GetFileName(candidate).Equals("Cindy.exe", StringComparison.OrdinalIgnoreCase)
                    && seen.Add(candidate))
                {
                    candidates.Add(candidate);
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Ignore malformed paths from registry entries.
            }
        }

        void AddUninstallHint(string? rawValue)
        {
            if (string.IsNullOrWhiteSpace(rawValue))
            {
                return;
            }

            var trimmed = rawValue.Trim();
            string pathPart;
            if (trimmed.StartsWith("\"", StringComparison.Ordinal))
            {
                var closingQuote = trimmed.IndexOf('"', 1);
                pathPart = closingQuote > 1 ? trimmed[1..closingQuote] : trimmed.Trim('"');
            }
            else
            {
                var commaIndex = trimmed.IndexOf(',', StringComparison.Ordinal);
                if (commaIndex > 0)
                {
                    trimmed = trimmed[..commaIndex];
                }

                var exeIndex = trimmed.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                pathPart = exeIndex > 0 ? trimmed[..(exeIndex + 4)] : trimmed;
            }

            try
            {
                pathPart = pathPart.Trim().Replace('/', Path.DirectorySeparatorChar);
                if (!Path.IsPathFullyQualified(pathPart))
                {
                    return;
                }

                var fullPath = Path.GetFullPath(pathPart);
                var extension = Path.GetExtension(fullPath);
                var directory = extension.Equals(".exe", StringComparison.OrdinalIgnoreCase)
                    || extension.Equals(".ico", StringComparison.OrdinalIgnoreCase)
                    ? Path.GetDirectoryName(fullPath)
                    : fullPath;
                AddDirectoryCandidate(directory);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Ignore malformed registry hints.
            }
        }

        foreach (var localAppData in localAppDataDirectories.Where(static path => !string.IsNullOrWhiteSpace(path)))
        {
            AddDirectoryCandidate(Path.Combine(localAppData!, "Programs", "Cindy"));
            AddDirectoryCandidate(Path.Combine(localAppData!, "Programs", "cindy"));
        }

        foreach (var programFiles in programFilesDirectories.Where(static path => !string.IsNullOrWhiteSpace(path)))
        {
            AddDirectoryCandidate(Path.Combine(programFiles!, "Cindy"));
        }

        foreach (var hint in uninstallLocations)
        {
            AddUninstallHint(hint);
        }

        return candidates;
    }

    private static IReadOnlyList<string> ReadCindyUninstallLocations()
    {
        var values = new List<string>();
        if (!OperatingSystem.IsWindows())
        {
            return values;
        }

        const string uninstallKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using var root = RegistryKey.OpenBaseKey(hive, view);
                    using var uninstallKey = root.OpenSubKey(uninstallKeyPath, writable: false);
                    if (uninstallKey is null)
                    {
                        continue;
                    }

                    foreach (var subKeyName in uninstallKey.GetSubKeyNames())
                    {
                        using var subKey = uninstallKey.OpenSubKey(subKeyName, writable: false);
                        var displayName = subKey?.GetValue("DisplayName") as string;
                        if (string.IsNullOrWhiteSpace(displayName)
                            || (!displayName.Equals("Cindy", StringComparison.OrdinalIgnoreCase)
                                && !displayName.StartsWith("Cindy ", StringComparison.OrdinalIgnoreCase)))
                        {
                            continue;
                        }

                        foreach (var field in new[] { "InstallLocation", "DisplayIcon", "UninstallString" })
                        {
                            if (subKey?.GetValue(field) is string value && !string.IsNullOrWhiteSpace(value))
                            {
                                values.Add(value);
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
                {
                    // Registry discovery is optional; retain standard installation fallbacks.
                }
            }
        }

        return values;
    }

    private static IEnumerable<string> GetAntigravityCandidates()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            yield return Path.Combine(localAppData, "Programs", "Antigravity", "Antigravity.exe");
            yield return Path.Combine(localAppData, "Programs", "antigravity", "Antigravity.exe");
        }

        foreach (var programFiles in GetProgramFilesDirectories())
        {
            yield return Path.Combine(programFiles, "Antigravity", "Antigravity.exe");
        }
    }

    private static IEnumerable<string> GetAntigravityIdeCandidates()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            yield return Path.Combine(localAppData, "Programs", "Antigravity IDE", "Antigravity IDE.exe");
            yield return Path.Combine(localAppData, "Programs", "antigravity ide", "Antigravity IDE.exe");
        }

        foreach (var programFiles in GetProgramFilesDirectories())
        {
            yield return Path.Combine(programFiles, "Antigravity IDE", "Antigravity IDE.exe");
        }
    }

    internal static IReadOnlyList<string> GetSteamCandidates()
    {
        var userExecutables = ReadSteamRegistryValues(RegistryHive.CurrentUser, "SteamExe");
        var directories = ReadSteamRegistryValues(RegistryHive.CurrentUser, "SteamPath")
            .Concat(ReadSteamRegistryValues(RegistryHive.LocalMachine, "InstallPath"));
        return BuildSteamCandidates(userExecutables, directories, new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)
        });
    }

    internal static IReadOnlyList<string> BuildSteamCandidates(
        IEnumerable<string?> steamExecutables,
        IEnumerable<string?> steamDirectories,
        IEnumerable<string?> programFilesDirectories)
    {
        var candidates = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddCandidate(string? value, bool isExecutable)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            try
            {
                var path = value.Trim().Trim('"').Replace('/', Path.DirectorySeparatorChar);
                if (!Path.IsPathFullyQualified(path))
                {
                    return;
                }

                var candidate = Path.GetFullPath(isExecutable ? path : Path.Combine(path, "steam.exe"));
                if (Path.GetFileName(candidate).Equals("steam.exe", StringComparison.OrdinalIgnoreCase)
                    && seen.Add(candidate))
                {
                    candidates.Add(candidate);
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // A malformed registry path must not prevent discovering other applications.
            }
        }

        foreach (var executable in steamExecutables)
        {
            AddCandidate(executable, isExecutable: true);
        }

        foreach (var directory in steamDirectories)
        {
            AddCandidate(directory, isExecutable: false);
        }

        foreach (var directory in programFilesDirectories.Where(path => !string.IsNullOrWhiteSpace(path)))
        {
            AddCandidate(Path.Combine(directory!, "Steam"), isExecutable: false);
        }

        return candidates;
    }

    private static IReadOnlyList<string> ReadSteamRegistryValues(RegistryHive hive, string valueName)
    {
        var values = new List<string>();
        if (!OperatingSystem.IsWindows())
        {
            return values;
        }

        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var key = root.OpenSubKey(@"SOFTWARE\Valve\Steam", writable: false);
                if (key?.GetValue(valueName) is string value && !string.IsNullOrWhiteSpace(value))
                {
                    values.Add(value);
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            {
                // Registry discovery is optional; retain the standard installation fallbacks.
            }
        }

        return values;
    }

    private static IEnumerable<string> GetProgramFilesDirectories()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        })
        {
            if (!string.IsNullOrWhiteSpace(folder) && seen.Add(folder))
            {
                yield return folder;
            }
        }
    }

    private static IEnumerable<string> EnumerateDirectories(string root, string pattern)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            yield break;
        }

        List<string> directories;
        try
        {
            directories = Directory
                .EnumerateDirectories(root, pattern, SearchOption.TopDirectoryOnly)
                .OrderByDescending(GetSafeLastWriteTimeUtc)
                .ToList();
        }
        catch
        {
            yield break;
        }

        foreach (var directory in directories)
        {
            yield return directory;
        }
    }

    internal static IEnumerable<string> OrderAppxPackageRoots(
        string packageName,
        IEnumerable<(string KeyName, string? Root)> packages)
    {
        return packages
            .Select(package => (
                package.Root,
                Version: TryGetAppxPackageVersion(package.KeyName, packageName)))
            .Where(package => package.Version is not null && !string.IsNullOrWhiteSpace(package.Root))
            .OrderByDescending(package => package.Version)
            .Select(package => package.Root!)
            .Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> GetAppxPackageInstallLocations(string packageName)
    {
        if (!OperatingSystem.IsWindows())
        {
            yield break;
        }

        const string packagesKeyPath = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";
        RegistryKey? packagesKey;
        try
        {
            packagesKey = Registry.CurrentUser.OpenSubKey(packagesKeyPath);
        }
        catch
        {
            yield break;
        }

        using (packagesKey)
        {
            if (packagesKey is null)
            {
                yield break;
            }

            var found = new List<(string KeyName, string? Root)>();
            foreach (var keyName in packagesKey.GetSubKeyNames())
            {
                if (!keyName.StartsWith(packageName + "_", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                using var packageKey = packagesKey.OpenSubKey(keyName);
                var root = packageKey?.GetValue("PackageRootFolder") as string;
                found.Add((keyName, root));
            }

            foreach (var root in OrderAppxPackageRoots(packageName, found))
            {
                yield return root;
            }
        }
    }

    private static Version? TryGetAppxPackageVersion(string keyName, string packageName)
    {
        var pattern = "^"
            + System.Text.RegularExpressions.Regex.Escape(packageName)
            + "_(?<version>[0-9]+(?:\\.[0-9]+){1,3})_";
        var match = System.Text.RegularExpressions.Regex.Match(
            keyName,
            pattern,
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return match.Success && Version.TryParse(match.Groups["version"].Value, out var version)
            ? version
            : null;
    }

    private static IEnumerable<string> EnumerateWindowsAppPackageDirectories(
        string root,
        string packageName,
        string publisherId)
    {
        var pattern = $"{packageName}_*__{publisherId}";
        foreach (var directory in EnumerateDirectories(root, pattern)
            .Select(directory => (
                Directory: directory,
                Version: TryGetWindowsAppPackageVersion(Path.GetFileName(directory), packageName, publisherId),
                LastWriteTimeUtc: GetSafeLastWriteTimeUtc(directory)))
            .OrderByDescending(item => item.Version ?? new Version(0, 0))
            .ThenByDescending(item => item.LastWriteTimeUtc)
            .Select(item => item.Directory))
        {
            yield return directory;
        }
    }

    private static Version? TryGetWindowsAppPackageVersion(
        string directoryName,
        string packageName,
        string publisherId)
    {
        var pattern = "^"
            + System.Text.RegularExpressions.Regex.Escape(packageName)
            + "_(?<version>[0-9]+(?:\\.[0-9]+){1,3})_[^_]+__"
            + System.Text.RegularExpressions.Regex.Escape(publisherId)
            + "$";
        var match = System.Text.RegularExpressions.Regex.Match(
            directoryName,
            pattern,
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        return match.Success && Version.TryParse(match.Groups["version"].Value, out var version)
            ? version
            : null;
    }

    private static DateTime GetSafeLastWriteTimeUtc(string path)
    {
        try
        {
            return Directory.GetLastWriteTimeUtc(path);
        }
        catch
        {
            return DateTime.MinValue;
        }
    }
}
