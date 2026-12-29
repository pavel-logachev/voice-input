using System.Text;
using VoiceInput.Windows.Transcription;

namespace VoiceInput.Windows.Tests.Transcription;

public sealed class DpapiGeminiApiKeyProviderTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "voiceinput-gemini-key-" + Guid.NewGuid().ToString("N"));

    private string CredentialPath => Path.Combine(directory, "secrets", "gemini-api-key.dpapi");

    public void Dispose()
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(GeminiAnswers.ApiKey)]
    // Google AI Studio issues keys of another kind since May 2026; a fixed "AIza" prefix would lock them out.
    [InlineData("AQ.Test0123456789_abcdefghijklmnopqrstuvwxyz-0123456789")]
    public void SavedKeyRoundTripsAndIsNotStoredAsPlainText(string key)
    {
        var provider = new DpapiGeminiApiKeyProvider(CredentialPath);

        provider.Save($"  {key}\r\n");

        Assert.True(provider.HasKey);
        Assert.Equal(key, provider.GetApiKey());
        Assert.DoesNotContain(key, File.ReadAllText(CredentialPath, Encoding.Latin1), StringComparison.Ordinal);
        Assert.False(File.Exists(CredentialPath + ".tmp"));
    }

    [Fact]
    public void KeyLivesInItsOwnFileAndOtherKeysCannotBeReadAsGeminis()
    {
        Assert.Equal("gemini-api-key.dpapi", Path.GetFileName(DpapiGeminiApiKeyProvider.DefaultCredentialPath));
        Assert.Equal("secrets", Path.GetFileName(Path.GetDirectoryName(DpapiGeminiApiKeyProvider.DefaultCredentialPath)));

        // The same file under another service's entropy stays closed.
        new DpapiCustomApiKeyProvider(CredentialPath).Save(GeminiAnswers.ApiKey);
        var error = Assert.Throws<InvalidOperationException>(new DpapiGeminiApiKeyProvider(CredentialPath).GetApiKey);
        Assert.Equal(VoiceInputStrings.Get("gemini.key.error.readFailed"), error.Message);
    }

    [Theory]
    [InlineData("", "не похоже")]
    [InlineData("   ", "не похоже")]
    [InlineData("AIzaShort", "не похоже")]
    [InlineData("AIzaTest-0123456789 abcdefghijklmnopqrs", "без пробелов")]
    [InlineData("AIzaTest-0123456789\nabcdefghijklmnopqrs", "без пробелов")]
    [InlineData("ключ-ключ-ключ-ключ-ключ-ключ-ключ-ключ", "не похоже")]
    [InlineData("sk-proj-0123456789abcdefghijklmnopqrstuvwxyz0123", "Это ключ OpenAI")]
    public void ThingsThatAreNotGeminiKeysAreRejectedInPlainWords(string candidate, string fragment)
    {
        var provider = new DpapiGeminiApiKeyProvider(CredentialPath);

        var error = Assert.Throws<ArgumentException>(() => provider.Save(candidate));

        Assert.Contains(fragment, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Parameter", error.Message, StringComparison.Ordinal);
        Assert.False(provider.HasKey);
    }

    [Fact]
    public void MissingAndDamagedKeysExplainWhatToDo()
    {
        var provider = new DpapiGeminiApiKeyProvider(CredentialPath);
        Assert.Contains("Добавьте его в настройках", Assert.Throws<InvalidOperationException>(provider.GetApiKey).Message, StringComparison.Ordinal);

        Directory.CreateDirectory(Path.GetDirectoryName(CredentialPath)!);
        File.WriteAllBytes(CredentialPath, [1, 2, 3, 4, 5]);
        Assert.Contains("Сохраните его заново", Assert.Throws<InvalidOperationException>(provider.GetApiKey).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DeleteRemovesTheKeyAndIsSafeWhenNothingIsStored()
    {
        var provider = new DpapiGeminiApiKeyProvider(CredentialPath);
        provider.Delete();
        provider.Save(GeminiAnswers.ApiKey);

        provider.Delete();

        Assert.False(provider.HasKey);
    }
}
