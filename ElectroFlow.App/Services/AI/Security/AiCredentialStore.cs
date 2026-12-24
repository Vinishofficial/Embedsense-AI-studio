using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ElectroFlow.App.Services.AI.Models;

namespace ElectroFlow.App.Services.AI.Security;

public interface IDataProtector
{
    byte[] Protect(byte[] plaintext);
    byte[] Unprotect(byte[] ciphertext);
}

/// <summary>
/// Windows DPAPI protector using CryptProtectData/CryptUnprotectData strictly scoped to the current Windows user.
/// </summary>
public sealed partial class WindowsDpapiDataProtector : IDataProtector
{
    private const uint CryptProtectUiForbidden = 0x01;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public uint cbData;
        public nint pbData;
    }

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptProtectData(
        ref DataBlob pDataIn,
        nint szDataDescr,
        nint pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptUnprotectData(
        ref DataBlob pDataIn,
        nint ppszDataDescr,
        nint pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint hMem);

    public unsafe byte[] Protect(byte[] plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows DPAPI is only supported on Windows.");

        fixed (byte* pIn = plaintext.Length == 0 ? [0] : plaintext)
        {
            var blobIn = new DataBlob
            {
                cbData = (uint)plaintext.Length,
                pbData = plaintext.Length == 0 ? nint.Zero : (nint)pIn
            };

            if (!CryptProtectData(ref blobIn, nint.Zero, nint.Zero, nint.Zero, nint.Zero, CryptProtectUiForbidden, out var blobOut))
                throw new CryptographicException(Marshal.GetLastWin32Error());

            try
            {
                var result = new byte[blobOut.cbData];
                if (blobOut.cbData > 0)
                    Marshal.Copy(blobOut.pbData, result, 0, (int)blobOut.cbData);
                return result;
            }
            finally
            {
                if (blobOut.pbData != nint.Zero)
                    LocalFree(blobOut.pbData);
            }
        }
    }

    public unsafe byte[] Unprotect(byte[] ciphertext)
    {
        ArgumentNullException.ThrowIfNull(ciphertext);
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows DPAPI is only supported on Windows.");
        if (ciphertext.Length == 0)
            throw new CryptographicException("Encrypted credential payload is empty.");

        fixed (byte* pIn = ciphertext)
        {
            var blobIn = new DataBlob
            {
                cbData = (uint)ciphertext.Length,
                pbData = (nint)pIn
            };

            if (!CryptUnprotectData(ref blobIn, nint.Zero, nint.Zero, nint.Zero, nint.Zero, CryptProtectUiForbidden, out var blobOut))
                throw new CryptographicException(Marshal.GetLastWin32Error());

            try
            {
                var result = new byte[blobOut.cbData];
                if (blobOut.cbData > 0)
                    Marshal.Copy(blobOut.pbData, result, 0, (int)blobOut.cbData);
                return result;
            }
            finally
            {
                if (blobOut.pbData != nint.Zero)
                    LocalFree(blobOut.pbData);
            }
        }
    }
}

public static partial class SecretRedactor
{
    [GeneratedRegex(@"(sk-[A-Za-z0-9_\-]{12,}|AIza[0-9A-Za-z\-_]{20,}|Bearer\s+[A-Za-z0-9\._\-]{10,})", RegexOptions.IgnoreCase)]
    private static partial Regex TokenPattern();

    public static string Redact(string? input, params string?[] knownSecrets)
    {
        if (string.IsNullOrEmpty(input)) return "";
        string output = input;
        foreach (var secret in knownSecrets)
        {
            if (!string.IsNullOrWhiteSpace(secret) && secret.Length >= 4)
                output = output.Replace(secret, "***REDACTED***", StringComparison.Ordinal);
        }
        return TokenPattern().Replace(output, "***REDACTED***");
    }

    public static string MaskKeyPreview(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return "(not set)";
        string trimmed = key.Trim();
        if (trimmed.Length <= 8) return "••••••••";
        return $"{trimmed[..4]}••••••••{trimmed[^4..]}";
    }
}

/// <summary>
/// Persists user-owned AI provider API keys exclusively as DPAPI-encrypted current-user blobs.
/// Never stores plaintext keys in JSON, .eflow schematics, or logs.
/// </summary>
public sealed class AiCredentialStore
{
    private readonly string _storageDir;
    private readonly IDataProtector _protector;
    private readonly object _sync = new();

    public static string DefaultStorageDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ElectroFlow",
        "AI");

    public AiCredentialStore(string? storageDirectory = null, IDataProtector? protector = null)
    {
        _storageDir = storageDirectory ?? DefaultStorageDirectory;
        _protector = protector ?? new WindowsDpapiDataProtector();
    }

    public string CredentialFilePath => Path.Combine(_storageDir, "credentials.dpapi");

    public bool HasApiKey(AiProviderKind provider) => !string.IsNullOrWhiteSpace(GetApiKey(provider));

    public string? GetApiKey(AiProviderKind provider)
    {
        lock (_sync)
        {
            var dict = LoadDictionaryInternal();
            string key = provider.ToString();
            return dict.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val) ? val : null;
        }
    }

    public string GetMaskedKeyPreview(AiProviderKind provider)
        => SecretRedactor.MaskKeyPreview(GetApiKey(provider));

    public void SaveApiKey(AiProviderKind provider, string apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new ArgumentException("API key cannot be empty.", nameof(apiKey));

        lock (_sync)
        {
            var dict = LoadDictionaryInternal();
            dict[provider.ToString()] = apiKey.Trim();
            SaveDictionaryInternal(dict);
        }
    }

    public bool RemoveApiKey(AiProviderKind provider)
    {
        lock (_sync)
        {
            var dict = LoadDictionaryInternal();
            bool removed = dict.Remove(provider.ToString());
            if (removed)
                SaveDictionaryInternal(dict);
            return removed;
        }
    }

    public IReadOnlyCollection<string> GetAllStoredSecretsForRedaction()
    {
        lock (_sync)
        {
            return LoadDictionaryInternal().Values.Where(v => !string.IsNullOrWhiteSpace(v)).ToList();
        }
    }

    private Dictionary<string, string> LoadDictionaryInternal()
    {
        string path = CredentialFilePath;
        if (!File.Exists(path))
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            byte[] encrypted = File.ReadAllBytes(path);
            byte[] plainBytes = _protector.Unprotect(encrypted);
            string json = Encoding.UTF8.GetString(plainBytes);
            Array.Clear(plainBytes);
            var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            return dict is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(dict, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private void SaveDictionaryInternal(Dictionary<string, string> dict)
    {
        Directory.CreateDirectory(_storageDir);
        string json = JsonSerializer.Serialize(dict);
        byte[] plainBytes = Encoding.UTF8.GetBytes(json);
        try
        {
            byte[] encrypted = _protector.Protect(plainBytes);
            File.WriteAllBytes(CredentialFilePath, encrypted);
        }
        finally
        {
            Array.Clear(plainBytes);
        }
    }
}
