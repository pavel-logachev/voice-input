namespace VoiceInput.Windows.Transcription;

/// <summary>One encrypted API key as the settings window needs it: is it there, read, replace, remove.</summary>
public interface IApiKeyStore
{
    bool HasKey { get; }

    /// <summary>Returns the stored key, or throws <see cref="InvalidOperationException"/> with a user-facing message.</summary>
    string GetApiKey();

    /// <summary>Stores the key; throws <see cref="ArgumentException"/> with a user-facing message when it cannot be a key.</summary>
    void Save(string apiKey);

    void Delete();
}
