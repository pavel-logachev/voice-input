namespace VoiceInput.Windows.Transcription;

/// <summary>Asks Google whether a key works and sees the transcription model, using a read-only request that does not bill anything.</summary>
public static class GeminiKeyCheck
{
    public static readonly Uri DefaultEndpoint =
        new($"https://generativelanguage.googleapis.com/v1beta/models/{GeminiTranscriber.Model}");

    public static TimeSpan RequestTimeout { get; } = TimeSpan.FromSeconds(15);

    public static HttpClient CreateHttpClient() => GeminiApi.CreateHttpClient(RequestTimeout);

    public static async Task<ApiKeyCheckResult> CheckAsync(
        HttpClient httpClient,
        string apiKey,
        CancellationToken cancellationToken,
        Uri? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        var target = GeminiApi.RequireHttps(endpoint ?? DefaultEndpoint, nameof(endpoint));
        var key = apiKey?.Trim();
        if (DpapiGeminiApiKeyProvider.FormatErrorKey(key) is { } formatError)
        {
            return new ApiKeyCheckResult(ApiKeyCheckStatus.Rejected, VoiceInputStrings.Get(formatError));
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(RequestTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, target);
        request.Headers.Add(GeminiApi.KeyHeader, key);
        try
        {
            using var response = await httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return Describe(await GeminiApi.ReadFailureAsync(response, deadline.Token).ConfigureAwait(false));
            }

            return await GeminiApi.DescribesModelAsync(response, deadline.Token).ConfigureAwait(false)
                ? new ApiKeyCheckResult(ApiKeyCheckStatus.Accepted, VoiceInputStrings.Get("gemini.check.accepted"))
                : Describe(TranscriptionErrorCode.InvalidResponse);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Describe(TranscriptionErrorCode.Timeout);
        }
        catch (HttpRequestException)
        {
            return Describe(TranscriptionErrorCode.Network);
        }
    }

    private static ApiKeyCheckResult Describe(TranscriptionErrorCode code)
    {
        var (status, text) = code switch
        {
            TranscriptionErrorCode.Unauthorized => (ApiKeyCheckStatus.Rejected, "gemini.check.rejected"),
            TranscriptionErrorCode.PaymentRequired => (ApiKeyCheckStatus.Restricted, "gemini.check.paymentRequired"),
            TranscriptionErrorCode.AccessDenied => (ApiKeyCheckStatus.Restricted, "overlay.error.gemini.accessDenied"),
            TranscriptionErrorCode.ModelUnavailable => (ApiKeyCheckStatus.Restricted, "overlay.error.gemini.modelUnavailable"),
            TranscriptionErrorCode.RegionUnavailable => (ApiKeyCheckStatus.Inconclusive, "overlay.error.gemini.regionUnavailable"),
            TranscriptionErrorCode.RateLimited => (ApiKeyCheckStatus.Inconclusive, "gemini.check.rateLimited"),
            TranscriptionErrorCode.Network => (ApiKeyCheckStatus.Inconclusive, "overlay.error.gemini.network"),
            TranscriptionErrorCode.Timeout => (ApiKeyCheckStatus.Inconclusive, "gemini.check.timeout"),
            TranscriptionErrorCode.ServiceUnavailable => (ApiKeyCheckStatus.Inconclusive, "gemini.check.serviceUnavailable"),
            TranscriptionErrorCode.InvalidResponse => (ApiKeyCheckStatus.Inconclusive, "gemini.check.notGoogle"),
            _ => (ApiKeyCheckStatus.Inconclusive, "gemini.check.failed"),
        };
        return new ApiKeyCheckResult(status, VoiceInputStrings.Get(text), EngineStatus.IsRefusal(code) ? code : null);
    }
}
