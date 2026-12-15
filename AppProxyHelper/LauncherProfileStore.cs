using System.Text;
using System.Text.Json;

namespace AppProxyHelper;

internal static class LauncherProfileStore
{
    public sealed class LauncherSettings
    {
        public string ProxyUri { get; set; } = new AppProxyConfig().ProxyUri;
        public string[] NoProxy { get; set; } = new AppProxyConfig().NoProxy;
        public string? ConfigPath { get; set; }
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        WriteIndented = true
    };

    public static string GetDefaultStorePath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var directory = string.IsNullOrWhiteSpace(localAppData)
            ? AppContext.BaseDirectory
            : Path.Combine(localAppData, "EasyProxy");
        return Path.Combine(directory, "launcher-settings.json");
    }

    public static string GetDefaultConfigPath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var directory = string.IsNullOrWhiteSpace(localAppData)
            ? AppContext.BaseDirectory
            : Path.Combine(localAppData, "EasyProxy");
        return Path.Combine(directory, "app-proxy.json");
    }

    public static void Save(
        string proxyUri,
        string[]? noProxy = null,
        string? configPath = null,
        string? storePath = null)
    {
        if (string.IsNullOrWhiteSpace(proxyUri))
        {
            throw new InvalidOperationException("proxyUri 不能为空。");
        }

        var trimmedProxyUri = proxyUri.Trim();
        var endpoint = ProxyEndpoint.Parse(trimmedProxyUri);
        if (!ProxyEndpoint.IsSupportedScheme(endpoint.Scheme))
        {
            throw new InvalidOperationException("proxyUri 只支持 http、https、socks 或 socks5。");
        }

        var resolvedPath = string.IsNullOrWhiteSpace(storePath)
            ? GetDefaultStorePath()
            : Path.GetFullPath(storePath);
        var directory = Path.GetDirectoryName(resolvedPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var existing = TryLoadSettings(resolvedPath);
        var normalizedNoProxy = noProxy is { Length: > 0 }
            ? noProxy.Where(static entry => !string.IsNullOrWhiteSpace(entry))
                .Select(static entry => entry.Trim())
                .ToArray()
            : existing?.NoProxy is { Length: > 0 }
                ? existing.NoProxy
                : new AppProxyConfig().NoProxy;
        var resolvedConfigPath = !string.IsNullOrWhiteSpace(configPath)
            ? Path.GetFullPath(configPath)
            : existing?.ConfigPath;

        var settings = new LauncherSettings
        {
            ProxyUri = trimmedProxyUri,
            NoProxy = normalizedNoProxy,
            ConfigPath = resolvedConfigPath
        };

        var json = JsonSerializer.Serialize(settings, JsonOptions);
        WriteFileAtomically(resolvedPath, json);
    }

    public static (string ProxyUri, string[] NoProxy) ResolveProxyConfig(
        string? explicitProxyUri = null,
        string? explicitConfigPath = null,
        string? storePath = null)
    {
        var defaultConfig = new AppProxyConfig();
        var proxyUri = defaultConfig.ProxyUri;
        var noProxy = defaultConfig.NoProxy;

        var loadedFromExplicitConfig = false;
        if (!string.IsNullOrWhiteSpace(explicitConfigPath))
        {
            var fullExplicitConfigPath = Path.GetFullPath(explicitConfigPath);
            if (!File.Exists(fullExplicitConfigPath))
            {
                throw new FileNotFoundException("配置文件不存在。", fullExplicitConfigPath);
            }

            var loaded = ConfigLoader.Load(fullExplicitConfigPath).Value;
            proxyUri = loaded.ProxyUri;
            noProxy = NormalizeNoProxy(loaded.NoProxy, defaultConfig.NoProxy);
            loadedFromExplicitConfig = true;
        }

        if (!loadedFromExplicitConfig)
        {
            var resolvedStorePath = string.IsNullOrWhiteSpace(storePath)
                ? GetDefaultStorePath()
                : Path.GetFullPath(storePath);
            var settings = TryLoadSettings(resolvedStorePath);
            var loadedLinkedConfig = false;

            if (settings is not null && !string.IsNullOrWhiteSpace(settings.ConfigPath))
            {
                loadedLinkedConfig = TryLoadFromConfigFile(
                    settings.ConfigPath,
                    defaultConfig.NoProxy,
                    out proxyUri,
                    out noProxy);
            }

            if (!loadedLinkedConfig && settings is not null && !string.IsNullOrWhiteSpace(settings.ProxyUri))
            {
                proxyUri = settings.ProxyUri.Trim();
                noProxy = NormalizeNoProxy(settings.NoProxy, defaultConfig.NoProxy);
            }
            else if (!loadedLinkedConfig && settings is null)
            {
                var defaultConfigPath = GetDefaultConfigPath();
                if (TryLoadFromConfigFile(defaultConfigPath, defaultConfig.NoProxy, out var fileProxyUri, out var fileNoProxy))
                {
                    proxyUri = fileProxyUri;
                    noProxy = fileNoProxy;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(explicitProxyUri))
        {
            var trimmed = explicitProxyUri.Trim();
            var endpoint = ProxyEndpoint.Parse(trimmed);
            if (!ProxyEndpoint.IsSupportedScheme(endpoint.Scheme))
            {
                throw new InvalidOperationException("proxyUri 只支持 http、https、socks 或 socks5。");
            }

            proxyUri = trimmed;
        }

        return (proxyUri, noProxy);
    }

    private static bool TryLoadFromConfigFile(
        string configPath,
        string[] fallbackNoProxy,
        out string proxyUri,
        out string[] noProxy)
    {
        proxyUri = string.Empty;
        noProxy = fallbackNoProxy;
        try
        {
            var fullPath = Path.GetFullPath(configPath);
            if (!File.Exists(fullPath))
            {
                return false;
            }

            var loaded = ConfigLoader.Load(fullPath).Value;
            proxyUri = loaded.ProxyUri;
            noProxy = NormalizeNoProxy(loaded.NoProxy, fallbackNoProxy);
            return !string.IsNullOrWhiteSpace(proxyUri);
        }
        catch
        {
            return false;
        }
    }

    private static LauncherSettings? TryLoadSettings(string storePath)
    {
        try
        {
            if (!File.Exists(storePath))
            {
                return null;
            }

            var json = File.ReadAllText(storePath);
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            return JsonSerializer.Deserialize<LauncherSettings>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static string[] NormalizeNoProxy(string[]? candidate, string[] fallback)
    {
        if (candidate is not { Length: > 0 })
        {
            return fallback;
        }

        var normalized = candidate
            .Where(static item => !string.IsNullOrWhiteSpace(item))
            .Select(static item => item.Trim())
            .ToArray();
        return normalized.Length > 0 ? normalized : fallback;
    }

    private static void WriteFileAtomically(string destinationPath, string content)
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
}
