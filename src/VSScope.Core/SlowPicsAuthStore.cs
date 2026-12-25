using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VSScope.Core;

public sealed record SavedSlowPicsCredentials(string Username, string Password);

internal sealed record StoredSlowPicsAuthDto(
    [property: JsonPropertyName("username")] string Username,
    [property: JsonPropertyName("protected_password_b64")] string? ProtectedPasswordBase64);

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(StoredSlowPicsAuthDto))]
internal sealed partial class SlowPicsAuthJsonContext : JsonSerializerContext;

/// <summary>
/// Persists slow.pics credentials encrypted at rest using Windows DPAPI (CurrentUser scope,
/// zero external NuGet dependencies, NativeAOT-compatible).
/// </summary>
public static partial class SlowPicsAuthStore
{
    private static readonly Lock Sync = new();
    private static readonly byte[] Entropy = "VSScope.SlowPicsAuth.v1"u8.ToArray();

    public static bool SupportsSecurePasswordStorage => OperatingSystem.IsWindows();

    public static string GetDefaultPath() => Path.Combine(AppSettingsStore.GetConfigDirectory(), "slowpics-auth.json");

    public static SavedSlowPicsCredentials? Load(string? filePath = null)
    {
        var path = filePath ?? GetDefaultPath();
        if (string.IsNullOrWhiteSpace(path)) return null;
        lock (Sync)
        {
            if (!File.Exists(path)) return null;
            try
            {
                var json = File.ReadAllText(path);
                var dto = JsonSerializer.Deserialize(json, SlowPicsAuthJsonContext.Default.StoredSlowPicsAuthDto);
                if (dto is null || string.IsNullOrWhiteSpace(dto.Username)) return null;

                var password = string.Empty;
                if (OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(dto.ProtectedPasswordBase64))
                {
                    var encrypted = Convert.FromBase64String(dto.ProtectedPasswordBase64);
                    var plainBytes = UnprotectWindows(encrypted);
                    if (plainBytes is not null)
                    {
                        password = Encoding.UTF8.GetString(plainBytes);
                        Array.Clear(plainBytes);
                    }
                }
                return new SavedSlowPicsCredentials(dto.Username.Trim(), password);
            }
            catch
            {
                return null;
            }
        }
    }

    public static void Save(string username, string password, string? filePath = null)
    {
        if (string.IsNullOrWhiteSpace(username)) return;
        var path = filePath ?? GetDefaultPath();
        string? protectedB64 = null;
        if (OperatingSystem.IsWindows() && !string.IsNullOrEmpty(password))
        {
            var plainBytes = Encoding.UTF8.GetBytes(password);
            try
            {
                var encrypted = ProtectWindows(plainBytes)
                                ?? throw new InvalidOperationException("Windows DPAPI CryptProtectData failed while encrypting slow.pics password.");
                protectedB64 = Convert.ToBase64String(encrypted);
            }
            finally
            {
                Array.Clear(plainBytes);
            }
        }

        var dto = new StoredSlowPicsAuthDto(username.Trim(), protectedB64);
        var json = JsonSerializer.Serialize(dto, SlowPicsAuthJsonContext.Default.StoredSlowPicsAuthDto);
        lock (Sync)
        {
            AppSettingsStore.WriteAllTextAtomic(path, json);
        }
    }

    public static void Clear(string? filePath = null)
    {
        var path = filePath ?? GetDefaultPath();
        lock (Sync)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch { }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptProtectData(
        ref DataBlob pDataIn,
        IntPtr szDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr LocalFree(IntPtr hMem);

    private static unsafe byte[]? ProtectWindows(byte[] plain)
    {
        if (plain.Length == 0) return [];
        fixed (byte* pIn = plain)
        fixed (byte* pEnt = Entropy)
        {
            var inBlob = new DataBlob { cbData = plain.Length, pbData = (IntPtr)pIn };
            var entBlob = new DataBlob { cbData = Entropy.Length, pbData = (IntPtr)pEnt };
            if (!CryptProtectData(ref inBlob, IntPtr.Zero, ref entBlob, IntPtr.Zero, IntPtr.Zero, 0x01 /* CRYPTPROTECT_UI_FORBIDDEN */, out var outBlob))
            {
                return null;
            }
            try
            {
                if (outBlob.cbData <= 0 || outBlob.pbData == IntPtr.Zero) return [];
                var result = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
                return result;
            }
            finally
            {
                if (outBlob.pbData != IntPtr.Zero)
                {
                    if (outBlob.cbData > 0)
                    {
                        NativeMemory.Clear((void*)outBlob.pbData, (nuint)outBlob.cbData);
                    }
                    LocalFree(outBlob.pbData);
                }
            }
        }
    }

    private static unsafe byte[]? UnprotectWindows(byte[] encrypted)
    {
        if (encrypted.Length == 0) return [];
        fixed (byte* pIn = encrypted)
        fixed (byte* pEnt = Entropy)
        {
            var inBlob = new DataBlob { cbData = encrypted.Length, pbData = (IntPtr)pIn };
            var entBlob = new DataBlob { cbData = Entropy.Length, pbData = (IntPtr)pEnt };
            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entBlob, IntPtr.Zero, IntPtr.Zero, 0x01, out var outBlob))
            {
                return null;
            }
            try
            {
                if (outBlob.cbData <= 0 || outBlob.pbData == IntPtr.Zero) return [];
                var result = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
                return result;
            }
            finally
            {
                if (outBlob.pbData != IntPtr.Zero)
                {
                    if (outBlob.cbData > 0)
                    {
                        NativeMemory.Clear((void*)outBlob.pbData, (nuint)outBlob.cbData);
                    }
                    LocalFree(outBlob.pbData);
                }
            }
        }
    }
}
