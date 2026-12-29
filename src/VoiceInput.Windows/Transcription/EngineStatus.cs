using VoiceInput.Windows.Settings;

namespace VoiceInput.Windows.Transcription;

public enum EngineReadiness { Ready, LocalModelNotInstalled, CustomNotConfigured, OpenAiKeyMissing, GeminiKeyMissing, GeminiKeyRejected, GeminiPaymentRequired, GeminiNoAccess }

/// <summary>Temporary product strings grouped for the writer. No endpoint or credential is interpolated.</summary>
public static class EngineStrings
{
    public static string LocalModelNotInstalled => VoiceInputStrings.Get("tray.status.localModelMissing");
    public static string CustomNotConfigured => VoiceInputStrings.Get("tray.status.customNotConfigured");
    public static string OpenAiKeyMissing => VoiceInputStrings.Get("tray.status.openAiKeyMissing");
    public static string GeminiKeyMissing => VoiceInputStrings.Get("tray.status.geminiKeyMissing");
    public static string GeminiKeyRejected => VoiceInputStrings.Get("tray.status.geminiKeyRejected");
    public static string GeminiPaymentRequired => VoiceInputStrings.Get("tray.status.geminiPaymentRequired");
    public static string GeminiNoAccess => VoiceInputStrings.Get("tray.status.geminiNoAccess");
    public static string LocalReady => VoiceInputStrings.Get("tray.status.localReady");
    public static string TelegramReady => VoiceInputStrings.Get("tray.status.telegramReady");
    public static string TelegramMenu => VoiceInputStrings.Get("tray.engine.telegram");
    public static string CustomReady => VoiceInputStrings.Get("tray.status.customReady");
    public static string OpenAiReady => VoiceInputStrings.Get("tray.status.openAiReady");
    public static string GeminiReady => VoiceInputStrings.Get("tray.status.geminiReady");
    public static string OpenAiMenu => VoiceInputStrings.Get("tray.engine.openai");
    public static string GeminiMenu => VoiceInputStrings.Get("tray.engine.gemini");
    public static string LocalMenu => VoiceInputStrings.Get("tray.engine.local");
    public static string CustomMenu => VoiceInputStrings.Get("tray.engine.custom");

    public static string Status(EngineReadiness state, TranscriptionEngine engine) => state switch
    {
        EngineReadiness.LocalModelNotInstalled => LocalModelNotInstalled,
        EngineReadiness.CustomNotConfigured => CustomNotConfigured,
        EngineReadiness.OpenAiKeyMissing => OpenAiKeyMissing,
        EngineReadiness.GeminiKeyMissing => GeminiKeyMissing,
        EngineReadiness.GeminiKeyRejected => GeminiKeyRejected,
        EngineReadiness.GeminiPaymentRequired => GeminiPaymentRequired,
        EngineReadiness.GeminiNoAccess => GeminiNoAccess,
        _ => engine switch
        {
            TranscriptionEngine.Local => LocalReady,
            TranscriptionEngine.Telegram => TelegramReady,
            TranscriptionEngine.CustomOpenAiCompatible => CustomReady,
            TranscriptionEngine.Gemini => GeminiReady,
            _ => OpenAiReady,
        },
    };
}

public static class EngineStatus
{
    /// <summary>
    /// Whether the service will keep answering the same way until the user changes something: the key, the balance, the country.
    /// A lost connection or a rate limit passes by itself and does not make the engine unready.
    /// </summary>
    public static bool IsRefusal(TranscriptionErrorCode code) => code is TranscriptionErrorCode.Unauthorized
        or TranscriptionErrorCode.PaymentRequired or TranscriptionErrorCode.AccessDenied
        or TranscriptionErrorCode.RegionUnavailable or TranscriptionErrorCode.ModelUnavailable;

    public static EngineReadiness Evaluate(
        AppSettings settings,
        bool localModelInstalled,
        bool openAiHasKey,
        bool telegramModelInstalled = false,
        bool geminiHasKey = false,
        TranscriptionErrorCode? geminiRefusal = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.Engine == TranscriptionEngine.Local && !localModelInstalled) return EngineReadiness.LocalModelNotInstalled;
        if (settings.Engine == TranscriptionEngine.Telegram && !telegramModelInstalled) return EngineReadiness.LocalModelNotInstalled;
        if (settings.Engine == TranscriptionEngine.OpenAi && !openAiHasKey) return EngineReadiness.OpenAiKeyMissing;
        if (settings.Engine == TranscriptionEngine.Gemini)
        {
            return !geminiHasKey ? EngineReadiness.GeminiKeyMissing : geminiRefusal switch
            {
                null => EngineReadiness.Ready,
                TranscriptionErrorCode.Unauthorized => EngineReadiness.GeminiKeyRejected,
                TranscriptionErrorCode.PaymentRequired => EngineReadiness.GeminiPaymentRequired,
                _ => EngineReadiness.GeminiNoAccess,
            };
        }

        if (settings.Engine == TranscriptionEngine.CustomOpenAiCompatible)
        {
            if (string.IsNullOrWhiteSpace(settings.CustomModel)) return EngineReadiness.CustomNotConfigured;
            try { CustomEndpointPolicy.NormalizeBaseUrl(settings.CustomBaseUrl ?? ""); }
            catch (ArgumentException) { return EngineReadiness.CustomNotConfigured; }
        }
        return EngineReadiness.Ready;
    }
}
