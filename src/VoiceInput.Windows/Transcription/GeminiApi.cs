using System.Net;
using System.Text.Json;

namespace VoiceInput.Windows.Transcription;

/// <summary>What the transcriber and the key check share: the model address, the key header and the reading of Google's errors.</summary>
internal static class GeminiApi
{
    public const string KeyHeader = "x-goog-api-key";

    private const int MaximumAnswerBytes = 64 * 1024;

    /// <summary>
    /// A client for Google's endpoint. Redirects stay off: .NET drops only the Authorization header on a redirect,
    /// so the key header would travel on to the new address.
    /// </summary>
    public static HttpClient CreateHttpClient(TimeSpan timeout) =>
        new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = timeout };

    public static Uri RequireHttps(Uri endpoint, string parameterName) =>
        string.Equals(endpoint.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            ? endpoint
            : throw new ArgumentException("The Gemini endpoint must use HTTPS.", parameterName);

    /// <summary>
    /// Google's status codes alone are ambiguous: a wrong key is a 400 for older keys and a 401 for newer ones,
    /// an unsupported country is a 400 as well. The body tells them apart. It is never shown or logged.
    /// </summary>
    public static async Task<TranscriptionErrorCode> ReadFailureAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var (status, message, reasons) = await ReadErrorAsync(response, cancellationToken).ConfigureAwait(false);
        bool Says(string fragment) => message.Contains(fragment, StringComparison.OrdinalIgnoreCase);

        if (response.StatusCode == HttpStatusCode.PaymentRequired || Says("credits are depleted"))
        {
            return TranscriptionErrorCode.PaymentRequired;
        }

        if (response.StatusCode == HttpStatusCode.Unauthorized
            || reasons.Contains("API_KEY_INVALID", StringComparer.Ordinal)
            || (Says("API key") && (Says("not valid") || Says("invalid") || Says("expired") || Says("leaked"))))
        {
            return TranscriptionErrorCode.Unauthorized;
        }

        if (Says("location is not supported") || Says("not available in your country"))
        {
            return TranscriptionErrorCode.RegionUnavailable;
        }

        return response.StatusCode switch
        {
            HttpStatusCode.Forbidden => TranscriptionErrorCode.AccessDenied,
            HttpStatusCode.BadRequest when status == "FAILED_PRECONDITION" => TranscriptionErrorCode.AccessDenied,
            HttpStatusCode.NotFound => TranscriptionErrorCode.ModelUnavailable,
            HttpStatusCode.RequestEntityTooLarge => TranscriptionErrorCode.RecordingTooLong,
            HttpStatusCode.TooManyRequests => TranscriptionErrorCode.RateLimited,
            >= HttpStatusCode.InternalServerError => TranscriptionErrorCode.ServiceUnavailable,
            _ => TranscriptionErrorCode.InvalidRequest,
        };
    }

    /// <summary>
    /// Whether a successful answer really describes a model. A proxy or the sign-in page of a public network
    /// answers 200 as well, and that says nothing about the key.
    /// </summary>
    public static async Task<bool> DescribesModelAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        using var json = await ReadShortAnswerAsync(response, cancellationToken).ConfigureAwait(false);
        return json is not null && ReadString(json.RootElement, "name").StartsWith("models/", StringComparison.Ordinal);
    }

    private static async Task<(string Status, string Message, IReadOnlyList<string> Reasons)> ReadErrorAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        // Without a readable body the status code still says enough.
        using var json = await ReadShortAnswerAsync(response, cancellationToken).ConfigureAwait(false);
        if (json is null
            || json.RootElement.ValueKind != JsonValueKind.Object
            || !json.RootElement.TryGetProperty("error", out var error)
            || error.ValueKind != JsonValueKind.Object)
        {
            return (string.Empty, string.Empty, []);
        }

        var reasons = error.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array
            ? details.EnumerateArray().Select(static detail => ReadString(detail, "reason")).Where(static reason => reason.Length > 0).ToArray()
            : [];
        return (ReadString(error, "status"), ReadString(error, "message"), reasons);
    }

    // Null when the body is not JSON or breaks off.
    private static async Task<JsonDocument?> ReadShortAnswerAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var buffer = new byte[MaximumAnswerBytes];
            var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
            return JsonDocument.Parse(buffer.AsMemory(0, length));
        }
        catch (Exception exception) when (exception is JsonException or IOException or HttpRequestException)
        {
            return null;
        }
    }

    private static string ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
}
