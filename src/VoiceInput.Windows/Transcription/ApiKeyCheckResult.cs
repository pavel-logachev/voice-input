namespace VoiceInput.Windows.Transcription;

public enum ApiKeyCheckStatus
{
    /// <summary>The service accepted the key.</summary>
    Accepted,

    /// <summary>The service rejected the key (wrong, revoked or from another organization).</summary>
    Rejected,

    /// <summary>The key is valid, but its rights or balance may not be enough for dictation.</summary>
    Restricted,

    /// <summary>The check could not be completed (network, rate limit, service error).</summary>
    Inconclusive,
}

/// <summary>What the check of a cloud engine's key found out, with a user-facing message.</summary>
/// <param name="Refusal">Why dictation with this key will not work until something changes; null when nothing says so.</param>
public sealed record ApiKeyCheckResult(ApiKeyCheckStatus Status, string Message, TranscriptionErrorCode? Refusal = null);
