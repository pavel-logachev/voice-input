namespace VoiceInput.Windows.Transcription;

/// <summary>A type of its own, so a key of another service can never be sent to Google by mistake.</summary>
public interface IGeminiApiKeyProvider
{
    /// <summary>Returns the stored API key, or throws <see cref="InvalidOperationException"/> with a user-facing message.</summary>
    string GetApiKey();
}
