using System.Runtime.InteropServices;
using System.Text;

namespace VSScope.App;

internal static partial class FileAssociationHelper
{
    private const string ExtensionKey = @"Software\Classes\.vpy";
    private const string OpenWithKey = @"Software\Classes\.vpy\OpenWithProgids";
    private const string UserChoiceKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.vpy\UserChoice";
    private const string ProgId = "VSScope.Script";
    private const string ProgIdKey = @"Software\Classes\VSScope.Script";
    private const string IconKey = @"Software\Classes\VSScope.Script\DefaultIcon";
    private const string CommandKey = @"Software\Classes\VSScope.Script\shell\open\command";

    private static readonly IntPtr HkeyCurrentUser = new(unchecked((int)0x80000001));
    private const uint KeyRead = 0x20019;
    private const uint KeyWrite = 0x20006;
    private const uint RegSz = 1;
    private const uint RegExpandSz = 2;
    private const int ShcneAssocChanged = 0x08000000;

    public static bool IsSupported => OperatingSystem.IsWindows();

    public static string? ResolveCurrentExecutablePath()
    {
        var path = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(path)) return null;
        return Path.GetFileName(path).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase) ? null : path;
    }

    public static bool IsVpyAssociated()
    {
        if (!OperatingSystem.IsWindows()) return false;
        var currentExe = ResolveCurrentExecutablePath();
        if (string.IsNullOrWhiteSpace(currentExe)) return false;

        var userChoice = ReadStringValue(UserChoiceKey, "ProgId");
        if (!string.IsNullOrWhiteSpace(userChoice) && !string.Equals(userChoice, ProgId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var extDefault = ReadStringValue(ExtensionKey, null);
        if (!string.Equals(extDefault, ProgId, StringComparison.OrdinalIgnoreCase)) return false;

        var cmd = ReadStringValue(CommandKey, null);
        return cmd is not null && cmd.StartsWith($"\"{currentExe}\"", StringComparison.OrdinalIgnoreCase);
    }

    public static (bool Ok, string Message) RegisterVpyAssociation()
    {
        if (!OperatingSystem.IsWindows())
        {
            return (false, L.T("仅支持 Windows 系统。", "Windows only."));
        }
        var exe = ResolveCurrentExecutablePath();
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
        {
            return (false, L.T("未能定位 VSScope.exe，请直接运行独立版程序。", "Could not locate VSScope.exe. Please run the standalone executable directly."));
        }

        try
        {
            WriteStringValue(ExtensionKey, null, ProgId);
            WriteStringValue(OpenWithKey, ProgId, string.Empty);
            WriteStringValue(ProgIdKey, null, "VapourSynth Script");
            WriteStringValue(IconKey, null, $"\"{exe}\",0");
            WriteStringValue(CommandKey, null, $"\"{exe}\" \"%1\"");
            NotifyShellAssociationChanged();

            var userChoice = ReadStringValue(UserChoiceKey, "ProgId");
            if (!string.IsNullOrWhiteSpace(userChoice) && !string.Equals(userChoice, ProgId, StringComparison.OrdinalIgnoreCase))
            {
                return (true, L.T(
                    "已注册 VSScope 打开方式；检测到 Windows 已将 .vpy 锁定为其他默认应用，请在系统“默认应用”或右键“打开方式”中选择 VSScope。",
                    "Registered VSScope handler. Windows currently pins .vpy to another default app — choose VSScope in Windows Default Apps or Open With."));
            }

            return (true, L.T("已将 .vpy 文件关联到 VSScope（双击直接打开编辑）。", "Associated .vpy files with VSScope (double-click to open in editor)."));
        }
        catch
        {
            return (false, L.T("写入注册表失败，请检查当前用户权限。", "Failed to update Windows registry. Check user permissions."));
        }
    }

    public static (bool Ok, string Message) UnregisterVpyAssociation()
    {
        if (!OperatingSystem.IsWindows())
        {
            return (false, L.T("仅支持 Windows 系统。", "Windows only."));
        }

        try
        {
            if (string.Equals(ReadStringValue(ExtensionKey, null), ProgId, StringComparison.OrdinalIgnoreCase))
            {
                DeleteValue(ExtensionKey, null);
            }
            DeleteValue(OpenWithKey, ProgId);
            RegDeleteTreeW(HkeyCurrentUser, ProgIdKey);
            NotifyShellAssociationChanged();
            return (true, L.T("已取消 .vpy 文件关联。", "Removed .vpy file association."));
        }
        catch
        {
            return (false, L.T("清理注册表失败，请检查当前用户权限。", "Failed to remove registry keys. Check user permissions."));
        }
    }

    private static void WriteStringValue(string subKey, string? valueName, string value)
    {
        var rc = RegCreateKeyExW(HkeyCurrentUser, subKey, 0, null, 0, KeyWrite, IntPtr.Zero, out var hKey, out _);
        if (rc != 0) throw new InvalidOperationException($"RegCreateKeyExW failed ({rc}) for {subKey}");
        try
        {
            var bytes = Encoding.Unicode.GetBytes(value + '\0');
            var setRc = RegSetValueExW(hKey, valueName, 0, RegSz, bytes, (uint)bytes.Length);
            if (setRc != 0) throw new InvalidOperationException($"RegSetValueExW failed ({setRc}) for {subKey}");
        }
        finally
        {
            RegCloseKey(hKey);
        }
    }

    private static string? ReadStringValue(string subKey, string? valueName)
    {
        var rc = RegOpenKeyExW(HkeyCurrentUser, subKey, 0, KeyRead, out var hKey);
        if (rc != 0) return null;
        try
        {
            uint size = 0;
            if (RegQueryValueExW(hKey, valueName, IntPtr.Zero, out var type, null, ref size) != 0 || (type != RegSz && type != RegExpandSz) || size == 0)
            {
                return null;
            }
            var buf = new byte[size];
            if (RegQueryValueExW(hKey, valueName, IntPtr.Zero, out _, buf, ref size) != 0) return null;
            return Encoding.Unicode.GetString(buf, 0, (int)size).TrimEnd('\0');
        }
        finally
        {
            RegCloseKey(hKey);
        }
    }

    private static void DeleteValue(string subKey, string? valueName)
    {
        if (RegOpenKeyExW(HkeyCurrentUser, subKey, 0, KeyWrite, out var hKey) != 0) return;
        try
        {
            RegDeleteValueW(hKey, valueName);
        }
        finally
        {
            RegCloseKey(hKey);
        }
    }

    private static void NotifyShellAssociationChanged() => SHChangeNotify(ShcneAssocChanged, 0, IntPtr.Zero, IntPtr.Zero);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegCreateKeyExW(
        IntPtr hKey, string lpSubKey, uint reserved, string? lpClass, uint dwOptions,
        uint samDesired, IntPtr lpSecurityAttributes, out IntPtr phkResult, out uint lpdwDisposition);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegOpenKeyExW(
        IntPtr hKey, string lpSubKey, uint ulOptions, uint samDesired, out IntPtr phkResult);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegSetValueExW(
        IntPtr hKey, string? lpValueName, uint reserved, uint dwType, byte[] lpData, uint cbData);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegQueryValueExW(
        IntPtr hKey, string? lpValueName, IntPtr lpReserved, out uint lpType, byte[]? lpData, ref uint lpcbData);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegDeleteValueW(IntPtr hKey, string? lpValueName);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegDeleteTreeW(IntPtr hKey, string lpSubKey);

    [LibraryImport("advapi32.dll")]
    private static partial int RegCloseKey(IntPtr hKey);

    [LibraryImport("shell32.dll")]
    private static partial void SHChangeNotify(int wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);
}
