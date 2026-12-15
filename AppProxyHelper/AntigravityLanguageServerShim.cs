using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AppProxyHelper;

internal static class AntigravityLanguageServerShim
{
    private const int CurrentPatchSchemaVersion = 1;
    private const string RealLanguageServerEnv = "EASYPROXY_ANTIGRAVITY_REAL_LS";
    private const string OriginalLanguageServerName = "language_server.easyproxy-original.exe";
    private const string PristineLanguageServerName = "language_server.easyproxy-pristine.exe";
    private const string IdeLanguageServerName = "language_server_windows_x64.exe";
    private const string IdePatchedLanguageServerName = "language_server_windows_x64.easyproxy-patched.exe";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        WriteIndented = true
    };

    private sealed record AntigravityShimState(
        string LastInstalledShimHash,
        string LastPristineHash,
        int PatchSchemaVersion);

    private sealed record IdeCacheEntry(
        long Length,
        long LastWriteTimeUtcTicks,
        string SourceSha256,
        int PatchSchemaVersion,
        string PatchedPath);

    public static bool ShouldRun(string[] args)
    {
        return IsLanguageServerInvocation(args)
            && !string.IsNullOrWhiteSpace(ResolveRealLanguageServerPath());
    }

    public static int Run(string[] args)
    {
        var realLanguageServer = ResolveRealLanguageServerPath()
            ?? throw new InvalidOperationException(
                $"{RealLanguageServerEnv} is not set and no sibling Antigravity language server was found.");
        if (!File.Exists(realLanguageServer))
        {
            throw new FileNotFoundException("Antigravity real language server was not found.", realLanguageServer);
        }

        var rewrittenArgs = args.Any(arg => arg.Equals("--standalone", StringComparison.OrdinalIgnoreCase))
            ? RewriteArgs(args)
            : args;
        var startInfo = new ProcessStartInfo(realLanguageServer)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in rewrittenArgs)
        {
            startInfo.ArgumentList.Add(arg);
        }
        ApplyProxyEnvironment(startInfo);

        using var job = ChildProcessJob.Create();
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start Antigravity real language server.");
        job?.AssignProcess(process);

        var stdin = ForwardInputAsync(process);
        var stdout = process.StandardOutput.BaseStream.CopyToAsync(Console.OpenStandardOutput());
        var stderr = process.StandardError.BaseStream.CopyToAsync(Console.OpenStandardError());

        process.WaitForExit();
        Task.WaitAll(
            new[] { stdin, stdout, stderr },
            TimeSpan.FromSeconds(2));
        return process.ExitCode;
    }

    public static string? GetCurrentExecutablePath()
    {
        var processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath)
            && processPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            && File.Exists(processPath))
        {
            return processPath;
        }

        var candidate = Path.Combine(AppContext.BaseDirectory, "EasyProxy.exe");
        if (File.Exists(candidate))
        {
            return candidate;
        }

        var commandPath = Environment.GetCommandLineArgs().FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(commandPath))
        {
            try
            {
                var fullCommandPath = Path.GetFullPath(commandPath);
                if (fullCommandPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    && File.Exists(fullCommandPath))
                {
                    return fullCommandPath;
                }
            }
            catch
            {
            }
        }

        return null;
    }

    public static string GetRealLanguageServerPath(string antigravityExecutablePath)
    {
        var binDirectory = GetBinDirectory(antigravityExecutablePath);
        var patchedOriginal = Path.Combine(binDirectory, OriginalLanguageServerName);
        return File.Exists(patchedOriginal)
            ? patchedOriginal
            : Path.Combine(binDirectory, "language_server.exe");
    }

    public static void InstallForAntigravity(
        string antigravityExecutablePath,
        string shimExecutablePath,
        string? stateDirectory = null)
    {
        var binDirectory = GetBinDirectory(antigravityExecutablePath);
        var languageServerPath = Path.Combine(binDirectory, "language_server.exe");
        var patchedOriginalPath = Path.Combine(binDirectory, OriginalLanguageServerName);
        var pristineOriginalPath = Path.Combine(binDirectory, PristineLanguageServerName);
        if (!File.Exists(languageServerPath))
        {
            throw new FileNotFoundException("Antigravity language server was not found.", languageServerPath);
        }

        var shimHash = ComputeFileSha256(shimExecutablePath);
        var currentLanguageServerHash = ComputeFileSha256(languageServerPath);
        var stateFilePath = GetShimStateFilePath(binDirectory, stateDirectory);
        var previousState = TryLoadShimState(stateFilePath);

        var isCurrentShim = string.Equals(currentLanguageServerHash, shimHash, StringComparison.OrdinalIgnoreCase);
        var isKnownShim = isCurrentShim || IsInstalledShimBinary(languageServerPath, currentLanguageServerHash, previousState);

        if (isCurrentShim
            && File.Exists(patchedOriginalPath)
            && File.Exists(pristineOriginalPath)
            && previousState?.PatchSchemaVersion == CurrentPatchSchemaVersion)
        {
            return;
        }

        KillProcessesByPath(patchedOriginalPath, languageServerPath);

        RetryOnFileLock(() =>
        {
            if (!isKnownShim)
            {
                // First install, or Antigravity updated and overwrote language_server.exe with a new binary.
                File.Copy(languageServerPath, pristineOriginalPath, overwrite: true);
                File.Copy(pristineOriginalPath, patchedOriginalPath, overwrite: true);
                PatchCloudCodeUrls(patchedOriginalPath);
            }
            else
            {
                if (!File.Exists(pristineOriginalPath))
                {
                    if (!File.Exists(patchedOriginalPath))
                    {
                        throw new FileNotFoundException(
                            "Antigravity pristine language server backup was not found.",
                            pristineOriginalPath);
                    }

                    File.Copy(patchedOriginalPath, pristineOriginalPath, overwrite: false);
                }

                if (!File.Exists(patchedOriginalPath)
                    || previousState?.PatchSchemaVersion != CurrentPatchSchemaVersion)
                {
                    File.Copy(pristineOriginalPath, patchedOriginalPath, overwrite: true);
                    PatchCloudCodeUrls(patchedOriginalPath);
                }
            }

            if (!isCurrentShim)
            {
                File.Copy(shimExecutablePath, languageServerPath, overwrite: true);
            }

            var pristineHash = ComputeFileSha256(pristineOriginalPath);
            SaveShimState(stateFilePath, new AntigravityShimState(shimHash, pristineHash, CurrentPatchSchemaVersion));
        });
    }

    public static string InstallForAntigravityIde(
        string antigravityIdeExecutablePath,
        string? cacheRootDirectory = null)
    {
        var binDirectory = GetIdeBinDirectory(antigravityIdeExecutablePath);
        var languageServerPath = Path.GetFullPath(Path.Combine(binDirectory, IdeLanguageServerName));
        if (!File.Exists(languageServerPath))
        {
            throw new FileNotFoundException("Antigravity IDE language server was not found.", languageServerPath);
        }

        var resolvedCacheRoot = string.IsNullOrWhiteSpace(cacheRootDirectory)
            ? GetDefaultIdeCacheRootDirectory()
            : Path.GetFullPath(cacheRootDirectory);
        Directory.CreateDirectory(resolvedCacheRoot);

        var sourceInfo = new FileInfo(languageServerPath);
        var indexPath = Path.Combine(resolvedCacheRoot, "index.json");
        var index = TryLoadIdeCacheIndex(indexPath);
        if (index.TryGetValue(languageServerPath, out var existingEntry)
            && existingEntry.Length == sourceInfo.Length
            && existingEntry.LastWriteTimeUtcTicks == sourceInfo.LastWriteTimeUtc.Ticks
            && existingEntry.PatchSchemaVersion == CurrentPatchSchemaVersion
            && !string.IsNullOrWhiteSpace(existingEntry.PatchedPath)
            && File.Exists(existingEntry.PatchedPath))
        {
            return existingEntry.PatchedPath;
        }

        var sourceSha256 = ComputeFileSha256(languageServerPath);
        var versionFolderName = $"{sourceSha256[..16]}-v{CurrentPatchSchemaVersion}";
        var versionDirectory = Path.Combine(resolvedCacheRoot, versionFolderName);
        Directory.CreateDirectory(versionDirectory);

        var patchedLanguageServerPath = Path.Combine(versionDirectory, IdePatchedLanguageServerName);
        if (!File.Exists(patchedLanguageServerPath))
        {
            var tempPath = patchedLanguageServerPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.Copy(languageServerPath, tempPath, overwrite: true);
                PatchCloudCodeUrls(tempPath);
                try
                {
                    File.Move(tempPath, patchedLanguageServerPath, overwrite: false);
                }
                catch (IOException) when (File.Exists(patchedLanguageServerPath))
                {
                }
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try
                    {
                        File.Delete(tempPath);
                    }
                    catch
                    {
                    }
                }
            }
        }

        index[languageServerPath] = new IdeCacheEntry(
            sourceInfo.Length,
            sourceInfo.LastWriteTimeUtc.Ticks,
            sourceSha256,
            CurrentPatchSchemaVersion,
            patchedLanguageServerPath);
        SaveIdeCacheIndex(indexPath, index);
        PruneUnusedIdeCacheFolders(resolvedCacheRoot, index.Values);
        return patchedLanguageServerPath;
    }

    internal static string GetDefaultIdeCacheRootDirectory()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrWhiteSpace(localAppData)
            ? Path.Combine(AppContext.BaseDirectory, "AntigravityIDE", "cache")
            : Path.Combine(localAppData, "EasyProxy", "AntigravityIDE", "cache");
    }

    private static string GetShimStateFilePath(string binDirectory, string? stateDirectory)
    {
        var root = string.IsNullOrWhiteSpace(stateDirectory)
            ? GetDefaultShimStateDirectory()
            : Path.GetFullPath(stateDirectory);
        var key = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(binDirectory).ToUpperInvariant())))[..12];
        return Path.Combine(root, $"shim-state-{key}.json");
    }

    private static string GetDefaultShimStateDirectory()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrWhiteSpace(localAppData)
            ? Path.Combine(AppContext.BaseDirectory, "Antigravity")
            : Path.Combine(localAppData, "EasyProxy", "Antigravity");
    }

    private static bool IsInstalledShimBinary(
        string languageServerPath,
        string currentLanguageServerHash,
        AntigravityShimState? previousState)
    {
        if (previousState is not null
            && !string.IsNullOrWhiteSpace(previousState.LastInstalledShimHash)
            && string.Equals(currentLanguageServerHash, previousState.LastInstalledShimHash, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            var versionInfo = FileVersionInfo.GetVersionInfo(languageServerPath);
            if (string.Equals(versionInfo.ProductName, "EasyProxy", StringComparison.OrdinalIgnoreCase)
                || string.Equals(versionInfo.InternalName, "EasyProxy.dll", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        catch
        {
        }

        return false;
    }

    private static string ComputeFileSha256(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static AntigravityShimState? TryLoadShimState(string stateFilePath)
    {
        try
        {
            if (!File.Exists(stateFilePath))
            {
                return null;
            }

            var json = File.ReadAllText(stateFilePath);
            return string.IsNullOrWhiteSpace(json)
                ? null
                : JsonSerializer.Deserialize<AntigravityShimState>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static void SaveShimState(string stateFilePath, AntigravityShimState state)
    {
        var directory = Path.GetDirectoryName(stateFilePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        WriteTextAtomically(stateFilePath, JsonSerializer.Serialize(state, JsonOptions));
    }

    private static Dictionary<string, IdeCacheEntry> TryLoadIdeCacheIndex(string indexPath)
    {
        try
        {
            if (!File.Exists(indexPath))
            {
                return new Dictionary<string, IdeCacheEntry>(StringComparer.OrdinalIgnoreCase);
            }

            var json = File.ReadAllText(indexPath);
            var loaded = string.IsNullOrWhiteSpace(json)
                ? null
                : JsonSerializer.Deserialize<Dictionary<string, IdeCacheEntry>>(json, JsonOptions);
            return loaded is null
                ? new Dictionary<string, IdeCacheEntry>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, IdeCacheEntry>(loaded, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, IdeCacheEntry>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static void SaveIdeCacheIndex(string indexPath, Dictionary<string, IdeCacheEntry> index)
    {
        WriteTextAtomically(indexPath, JsonSerializer.Serialize(index, JsonOptions));
    }

    private static void PruneUnusedIdeCacheFolders(string cacheRoot, IEnumerable<IdeCacheEntry> activeEntries)
    {
        try
        {
            var activeDirectories = activeEntries
                .Select(entry => Path.GetDirectoryName(entry.PatchedPath))
                .Where(static path => !string.IsNullOrWhiteSpace(path))
                .Select(static path => Path.GetFullPath(path!))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var subDirectory in Directory.EnumerateDirectories(cacheRoot))
            {
                var fullSubDirectory = Path.GetFullPath(subDirectory);
                if (activeDirectories.Contains(fullSubDirectory))
                {
                    continue;
                }

                try
                {
                    Directory.Delete(fullSubDirectory, recursive: true);
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
    }

    private static void WriteTextAtomically(string destinationPath, string content)
    {
        var tempPath = destinationPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(
                tempPath,
                content,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, destinationPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                }
            }
        }
    }

    public static IEnumerable<KeyValuePair<string, string>> GetEnvironmentVariables(
        string antigravityExecutablePath,
        string shimExecutablePath)
    {
        yield return new KeyValuePair<string, string>("CODEIUM_LANGUAGE_SERVER_BIN", shimExecutablePath);
        yield return new KeyValuePair<string, string>(
            RealLanguageServerEnv,
            GetRealLanguageServerPath(antigravityExecutablePath));
    }

    private static string GetBinDirectory(string antigravityExecutablePath)
    {
        var appDirectory = Path.GetDirectoryName(Path.GetFullPath(antigravityExecutablePath))
            ?? throw new InvalidOperationException("Unable to resolve Antigravity app directory.");
        return Path.Combine(appDirectory, "resources", "bin");
    }

    private static string GetIdeBinDirectory(string antigravityIdeExecutablePath)
    {
        var appDirectory = Path.GetDirectoryName(Path.GetFullPath(antigravityIdeExecutablePath))
            ?? throw new InvalidOperationException("Unable to resolve Antigravity IDE app directory.");
        return Path.Combine(appDirectory, "resources", "app", "extensions", "antigravity", "bin");
    }

    internal static string[] RewriteArgs(string[] args)
    {
        var rewritten = args.ToArray();
        for (var i = 0; i < rewritten.Length - 1; i++)
        {
            if (rewritten[i].Equals("--cloud_code_endpoint", StringComparison.OrdinalIgnoreCase))
            {
                rewritten[i + 1] = AntigravityCloudCodeRelay.RelayUrl;
                i++;
            }
            else if (rewritten[i].Equals("--api_server_url", StringComparison.OrdinalIgnoreCase))
            {
                rewritten[i + 1] = AntigravityCloudCodeRelay.GenerativeLanguageRelayUrl;
                i++;
            }
        }

        return rewritten;
    }

    private static bool IsLanguageServerInvocation(string[] args)
    {
        return args.Any(arg =>
            arg.Equals("--standalone", StringComparison.OrdinalIgnoreCase)
            || arg.Equals("--stamp", StringComparison.OrdinalIgnoreCase));
    }

    private static string? ResolveRealLanguageServerPath()
    {
        var environmentValue = Environment.GetEnvironmentVariable(RealLanguageServerEnv);
        if (!string.IsNullOrWhiteSpace(environmentValue) && File.Exists(environmentValue))
        {
            return environmentValue;
        }

        var processPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(processPath))
        {
            processPath = Environment.GetCommandLineArgs().FirstOrDefault();
        }

        if (string.IsNullOrWhiteSpace(processPath)
            || !Path.GetFileName(processPath).Equals("language_server.exe", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(processPath));
        if (string.IsNullOrWhiteSpace(directory))
        {
            return null;
        }

        var sibling = Path.Combine(directory, OriginalLanguageServerName);
        return File.Exists(sibling) ? sibling : null;
    }

    internal static void PatchCloudCodeUrls(string filePath)
    {
        var pairs = new[]
        {
            new UrlPatch(
                "https://daily-cloudcode-pa.googleapis.com",
                "http://xxxxxxxxxxxxxxxxxx@127.0.0.1:18990"),
            new UrlPatch(
                "https://cloudcode-pa.googleapis.com",
                "http://xxxxxxxxxxxx@127.0.0.1:18990"),
            new UrlPatch(
                "https://www.googleapis.com/oauth2",
                "http://xxx@127.0.0.1:18990/oauth2"),
            new UrlPatch(
                "https://www.googleapis.com/drive",
                "http://xxx@127.0.0.1:18990/drive"),
            new UrlPatch(
                "https://www.googleapis.com/upload",
                "http://xxx@127.0.0.1:18990/upload"),
            new UrlPatch(
                "https://generativelanguage.googleapis.com",
                AntigravityCloudCodeRelay.GenerativeLanguageRelayUrl)
        };
        var bytes = File.ReadAllBytes(filePath);
        var encoding = Encoding.ASCII;
        foreach (var pair in pairs)
        {
            var source = encoding.GetBytes(pair.Source);
            var target = encoding.GetBytes(pair.Target);
            if (source.Length != target.Length)
            {
                throw new InvalidOperationException("Antigravity URL patch length mismatch.");
            }

            ReplaceAll(bytes, source, target);
        }

        File.WriteAllBytes(filePath, bytes);
    }

    private static void ReplaceAll(byte[] bytes, byte[] source, byte[] target)
    {
        for (var i = 0; i <= bytes.Length - source.Length; i++)
        {
            var match = true;
            for (var j = 0; j < source.Length; j++)
            {
                if (bytes[i + j] != source[j])
                {
                    match = false;
                    break;
                }
            }

            if (!match)
            {
                continue;
            }

            Buffer.BlockCopy(target, 0, bytes, i, target.Length);
            i += source.Length - 1;
        }
    }

    private static void ApplyProxyEnvironment(ProcessStartInfo startInfo)
    {
        var httpProxy = Environment.GetEnvironmentVariable("EASYPROXY_HTTP_PROXY");
        if (string.IsNullOrWhiteSpace(httpProxy))
        {
            httpProxy = Environment.GetEnvironmentVariable("HTTPS_PROXY")
                ?? Environment.GetEnvironmentVariable("HTTP_PROXY")
                ?? "http://127.0.0.1:7890";
        }

        foreach (var name in new[] { "HTTP_PROXY", "HTTPS_PROXY", "http_proxy", "https_proxy", "GRPC_PROXY", "grpc_proxy" })
        {
            startInfo.Environment[name] = httpProxy;
        }

        var noProxy = "localhost,127.0.0.1,::1";
        foreach (var name in new[] { "NO_PROXY", "no_proxy", "NO_GRPC_PROXY", "no_grpc_proxy" })
        {
            startInfo.Environment[name] = noProxy;
        }
    }

    private static async Task ForwardInputAsync(Process process)
    {
        try
        {
            await Console.OpenStandardInput().CopyToAsync(process.StandardInput.BaseStream);
        }
        catch
        {
        }

        try
        {
            process.StandardInput.Close();
        }
        catch
        {
        }
    }

    private sealed record UrlPatch(string Source, string Target);

    /// <summary>
    /// Kills any running processes whose executable path matches one of the specified file paths.
    /// This cleans up orphan language server processes that were left behind when their parent
    /// (the shim) was killed without a Job Object binding.
    /// </summary>
    private static void KillProcessesByPath(params string[] filePaths)
    {
        if (filePaths.Length == 0)
        {
            return;
        }

        var currentPid = Environment.ProcessId;
        var fullPaths = filePaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(Path.GetFullPath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (fullPaths.Count == 0)
        {
            return;
        }

        var killed = false;
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                if (process.Id == currentPid || process.HasExited)
                {
                    continue;
                }

                string? modulePath = null;
                try
                {
                    modulePath = process.MainModule?.FileName;
                }
                catch
                {
                    // Access denied for system/elevated processes — skip.
                }

                if (string.IsNullOrWhiteSpace(modulePath) || !fullPaths.Contains(modulePath))
                {
                    continue;
                }

                process.Kill();
                killed = true;
            }
            catch
            {
                // Best-effort: process may have already exited or we lack permissions.
            }
            finally
            {
                process.Dispose();
            }
        }

        if (killed)
        {
            // Give the OS time to release file handles after killing processes.
            Thread.Sleep(500);
        }
    }

    /// <summary>
    /// Executes a file operation with retry on sharing/lock violations.
    /// On the first failure, waits briefly for handles to be released, then retries.
    /// </summary>
    private static void RetryOnFileLock(Action action, int maxRetries = 2)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (IOException ex) when (
                attempt < maxRetries && IsFileLockError(ex))
            {
                Thread.Sleep(500 * (attempt + 1));
            }
        }
    }

    private static bool IsFileLockError(IOException ex)
    {
        // ERROR_SHARING_VIOLATION (0x80070020) or ERROR_LOCK_VIOLATION (0x80070021)
        var hr = ex.HResult;
        return hr == unchecked((int)0x80070020) || hr == unchecked((int)0x80070021);
    }
}
