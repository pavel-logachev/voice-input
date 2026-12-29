using System.Security.Cryptography;
using System.Text;
using VoiceInput.Windows.Settings;

namespace VoiceInput.Windows.Transcription;

/// <summary>
/// Stores the Gemini API key encrypted with DPAPI for the current Windows user, in its own file and with its own
/// entropy. The key leaves this computer only in the header of a request to Google.
/// </summary>
public sealed class DpapiGeminiApiKeyProvider(string? credentialPath = null) : IGeminiApiKeyProvider, IApiKeyStore
{
    private const int MinimumKeyLength = 30;
    private static readonly byte[] Entropy = "VoiceInput.Gemini.v1"u8.ToArray();

    public static string DefaultCredentialPath => Path.Combine(AppDataPaths.Root, "secrets", "gemini-api-key.dpapi");

    public string FilePath { get; } = credentialPath ?? DefaultCredentialPath;

    public bool HasKey => File.Exists(FilePath);

    /// <summary>
    /// Only rules out what cannot be a key. The prefix is not checked: older keys start with "AIza", but in May 2026
    /// Google AI Studio switched to keys of another kind, and Google documents no prefix for them.
    /// </summary>
    public static bool LooksLikeApiKey(string? value) => FormatErrorKey(value) is null;

    public void Save(string apiKey)
    {
        var key = apiKey?.Trim();
        if (FormatErrorKey(key) is { } error)
        {
            throw new ArgumentException(VoiceInputStrings.Get(error));
        }

        var plain = Encoding.UTF8.GetBytes(key!);
        try
        {
            var encrypted = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var temporary = FilePath + ".tmp";
            File.WriteAllBytes(temporary, encrypted);
            File.Move(temporary, FilePath, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public void Delete()
    {
        if (HasKey)
        {
            File.Delete(FilePath);
        }
    }

    public string GetApiKey()
    {
        if (!HasKey)
        {
            throw new InvalidOperationException(VoiceInputStrings.Get("gemini.key.error.notConfigured"));
        }

        string key;
        try
        {
            var plain = ProtectedData.Unprotect(File.ReadAllBytes(FilePath), Entropy, DataProtectionScope.CurrentUser);
            try
            {
                key = Encoding.UTF8.GetString(plain).Trim();
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }
        catch (Exception exception) when (exception is IOException or CryptographicException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(VoiceInputStrings.Get("gemini.key.error.readFailed"));
        }

        return LooksLikeApiKey(key)
            ? key
            : throw new InvalidOperationException(VoiceInputStrings.Get("gemini.key.error.readFailed"));
    }

    /// <summary>The text key of what is wrong with the typed value, or null when it can be a Gemini key.</summary>
    internal static string? FormatErrorKey(string? value) =>
        value is null || value.Length < MinimumKeyLength || !value.All(static c => c is > ' ' and < '\u007f')
            ? "gemini.key.error.notAKey"
            : value.StartsWith("sk-", StringComparison.Ordinal) ? "gemini.key.error.openAiKey" : null;
}
