using System.Drawing;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace AppProxyHelper;

internal static class ShortcutIconCache
{
    private const uint LoadLibraryAsDatafile = 0x00000002;
    private const uint LoadLibraryAsImageResource = 0x00000020;
    private static readonly IntPtr RtIcon = new(3);
    private static readonly IntPtr RtGroupIcon = new(14);
    private const uint ShcneAssocChanged = 0x08000000;
    private const uint ShcnfIdList = 0x0000;

    private delegate bool EnumResNameProc(IntPtr hModule, IntPtr lpszType, IntPtr lpszName, IntPtr lParam);

    public static string GetDefaultIconsDirectory()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrWhiteSpace(localAppData)
            ? Path.Combine(AppContext.BaseDirectory, "Icons")
            : Path.Combine(localAppData, "EasyProxy", "Icons");
    }

    public static string GetIconKey(string? appId, string executablePath, string displayName)
    {
        if (!string.IsNullOrWhiteSpace(appId))
        {
            return MakeSafeKey(appId.ToLowerInvariant());
        }

        var fullPath = Path.GetFullPath(executablePath);
        var pathHash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(fullPath.ToUpperInvariant())))[..10];
        var baseName = !string.IsNullOrWhiteSpace(displayName)
            ? displayName
            : Path.GetFileNameWithoutExtension(fullPath);
        if (string.IsNullOrWhiteSpace(baseName))
        {
            baseName = "app";
        }

        return $"{MakeSafeKey(baseName)}-{pathHash}";
    }

    public static string EnsureIconCached(string executablePath, string iconKey, string? iconsDirectory = null)
    {
        var fullExecutablePath = Path.GetFullPath(executablePath);
        var directory = string.IsNullOrWhiteSpace(iconsDirectory)
            ? GetDefaultIconsDirectory()
            : Path.GetFullPath(iconsDirectory);
        var safeKey = MakeSafeKey(string.IsNullOrWhiteSpace(iconKey) ? "app" : iconKey);
        var iconPath = Path.Combine(directory, safeKey + ".ico");

        try
        {
            var skydiveIcon = Path.Combine(Path.GetDirectoryName(fullExecutablePath)!,
                "resources", "skydive", "SkydiveAppIcon.ico");
            var extractedBytes = iconKey.Equals("skydive", StringComparison.OrdinalIgnoreCase)
                && File.Exists(skydiveIcon)
                ? File.ReadAllBytes(skydiveIcon)
                : TryExtractIconBytes(fullExecutablePath);
            if (extractedBytes is { Length: > 0 })
            {
                Directory.CreateDirectory(directory);
                var hadExisting = File.Exists(iconPath);
                var unchanged = hadExisting && FileEquals(iconPath, extractedBytes);
                if (!unchanged)
                {
                    WriteFileAtomically(iconPath, extractedBytes);
                    if (hadExisting)
                    {
                        TryNotifyShellAssociationChanged();
                    }
                }

                return iconPath + ",0";
            }
        }
        catch
        {
            // Fall back to existing cache or executable path icon if extraction fails.
        }

        return File.Exists(iconPath)
            ? iconPath + ",0"
            : fullExecutablePath + ",0";
    }

    internal static byte[]? TryExtractIconBytes(string executablePath)
    {
        if (!File.Exists(executablePath))
        {
            return null;
        }

        if (OperatingSystem.IsWindows())
        {
            var peIcon = TryExtractGroupIconFromPe(executablePath);
            if (peIcon is { Length: > 0 })
            {
                return peIcon;
            }

            try
            {
                using var icon = Icon.ExtractAssociatedIcon(executablePath);
                if (icon is not null)
                {
                    using var stream = new MemoryStream();
                    icon.Save(stream);
                    var bytes = stream.ToArray();
                    if (bytes.Length > 0)
                    {
                        return bytes;
                    }
                }
            }
            catch
            {
            }
        }

        return null;
    }

    private static byte[]? TryExtractGroupIconFromPe(string executablePath)
    {
        var module = LoadLibraryEx(
            executablePath,
            IntPtr.Zero,
            LoadLibraryAsDatafile | LoadLibraryAsImageResource);
        if (module == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            IntPtr firstGroupName = IntPtr.Zero;
            EnumResNameProc callback = (_, _, lpszName, _) =>
            {
                firstGroupName = IsIntResource(lpszName)
                    ? lpszName
                    : Marshal.StringToHGlobalUni(Marshal.PtrToStringUni(lpszName) ?? string.Empty);
                return false;
            };

            EnumResourceNames(module, RtGroupIcon, callback, IntPtr.Zero);
            GC.KeepAlive(callback);

            if (firstGroupName == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                var groupBytes = ReadResourceBytes(module, RtGroupIcon, firstGroupName);
                if (groupBytes is null || groupBytes.Length < 6)
                {
                    return null;
                }

                var reserved = BitConverter.ToUInt16(groupBytes, 0);
                var resourceType = BitConverter.ToUInt16(groupBytes, 2);
                var count = BitConverter.ToUInt16(groupBytes, 4);
                if (reserved != 0 || resourceType != 1 || count == 0 || groupBytes.Length < 6 + count * 14)
                {
                    return null;
                }

                var entries = new List<(byte[] HeaderBytes, byte[] ImageBytes)>(count);
                for (var i = 0; i < count; i++)
                {
                    var offset = 6 + i * 14;
                    var iconId = BitConverter.ToUInt16(groupBytes, offset + 12);
                    var imageBytes = ReadResourceBytes(module, RtIcon, new IntPtr(iconId));
                    if (imageBytes is null || imageBytes.Length == 0)
                    {
                        continue;
                    }

                    var dirPrefix = new byte[12];
                    Buffer.BlockCopy(groupBytes, offset, dirPrefix, 0, 12);
                    entries.Add((dirPrefix, imageBytes));
                }

                if (entries.Count == 0)
                {
                    return null;
                }

                using var output = new MemoryStream();
                using var writer = new BinaryWriter(output);
                writer.Write((ushort)0);
                writer.Write((ushort)1);
                writer.Write((ushort)entries.Count);

                var dataOffset = 6 + entries.Count * 16;
                foreach (var (headerBytes, imageBytes) in entries)
                {
                    writer.Write(headerBytes, 0, 8);
                    writer.Write(imageBytes.Length);
                    writer.Write(dataOffset);
                    dataOffset += imageBytes.Length;
                }

                foreach (var (_, imageBytes) in entries)
                {
                    writer.Write(imageBytes);
                }

                writer.Flush();
                return output.ToArray();
            }
            finally
            {
                if (!IsIntResource(firstGroupName))
                {
                    Marshal.FreeHGlobal(firstGroupName);
                }
            }
        }
        finally
        {
            FreeLibrary(module);
        }
    }

    private static byte[]? ReadResourceBytes(IntPtr module, IntPtr type, IntPtr name)
    {
        var resourceInfo = FindResource(module, name, type);
        if (resourceInfo == IntPtr.Zero)
        {
            return null;
        }

        var size = SizeofResource(module, resourceInfo);
        if (size == 0)
        {
            return null;
        }

        var loaded = LoadResource(module, resourceInfo);
        if (loaded == IntPtr.Zero)
        {
            return null;
        }

        var pointer = LockResource(loaded);
        if (pointer == IntPtr.Zero)
        {
            return null;
        }

        var bytes = new byte[size];
        Marshal.Copy(pointer, bytes, 0, bytes.Length);
        return bytes;
    }

    private static bool IsIntResource(IntPtr value)
    {
        return ((ulong)value.ToInt64() >> 16) == 0;
    }

    private static bool FileEquals(string filePath, byte[] bytes)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length != bytes.Length)
            {
                return false;
            }

            return File.ReadAllBytes(filePath).AsSpan().SequenceEqual(bytes);
        }
        catch
        {
            return false;
        }
    }

    private static void WriteFileAtomically(string destinationPath, byte[] content)
    {
        var tempPath = destinationPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(tempPath, content);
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

    private static void TryNotifyShellAssociationChanged()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                SHChangeNotify(ShcneAssocChanged, ShcnfIdList, IntPtr.Zero, IntPtr.Zero);
            }
        }
        catch
        {
        }
    }

    private static string MakeSafeKey(string value)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            builder.Append(invalid.Contains(ch) || char.IsWhiteSpace(ch) ? '_' : ch);
        }

        return builder.ToString();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryEx(string lpFileName, IntPtr hFile, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeLibrary(IntPtr hModule);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumResourceNames(IntPtr hModule, IntPtr lpszType, EnumResNameProc lpEnumFunc, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindResource(IntPtr hModule, IntPtr lpName, IntPtr lpType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SizeofResource(IntPtr hModule, IntPtr hResInfo);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LoadResource(IntPtr hModule, IntPtr hResInfo);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LockResource(IntPtr hResData);

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(uint wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);
}
