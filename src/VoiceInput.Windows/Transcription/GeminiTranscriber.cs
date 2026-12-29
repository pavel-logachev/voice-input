using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using VoiceInput.Core.Audio;
using VoiceInput.Core.Transcription;

namespace VoiceInput.Windows.Transcription;

/// <summary>
/// Cloud transcription through Google's Gemini API. Always asks for the verbatim mode: the text is what was said,
/// with punctuation, not a cleaned-up retelling. Audio leaves the machine only for this request.
/// </summary>
public sealed class GeminiTranscriber : ITranscriber
{
    public const string Model = "gemini-transcribe-1";
    public const int MinimumAudioMilliseconds = 100;

    /// <summary>Google takes requests up to 100 MB, and base64 makes the audio a third larger.</summary>
    public const int MaximumAudioBytes = 70 * 1024 * 1024;

    public static readonly Uri DefaultEndpoint =
        new($"https://generativelanguage.googleapis.com/v1beta/models/{Model}:generateContent");

    private const string ClosingPunctuation = ".,!?:;…)]»";
    private const string OpeningPunctuation = "([«„";

    private readonly HttpClient httpClient;
    private readonly IGeminiApiKeyProvider apiKeyProvider;
    private readonly Uri endpoint;
    private readonly TimeSpan requestTimeout;
    private readonly string? language;

    public GeminiTranscriber(
        HttpClient httpClient,
        IGeminiApiKeyProvider apiKeyProvider,
        Uri? endpoint = null,
        TimeSpan? requestTimeout = null,
        string? language = null)
    {
        this.httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        this.apiKeyProvider = apiKeyProvider ?? throw new ArgumentNullException(nameof(apiKeyProvider));
        this.endpoint = GeminiApi.RequireHttps(endpoint ?? DefaultEndpoint, nameof(endpoint));
        this.requestTimeout = requestTimeout ?? RecommendedRequestTimeout;
        if (this.requestTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(requestTimeout), "The request timeout must be positive.");
        }

        this.language = string.IsNullOrWhiteSpace(language) ? null : language.Trim();
    }

    public static TimeSpan RecommendedRequestTimeout { get; } = TimeSpan.FromMinutes(3);

    public async ValueTask<string> TranscribeAsync(RecordedAudio audio, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(audio);
        if (audio.SampleRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(audio), "Audio sample rate must be positive.");
        }

        var minimumSamples = Math.Max(1, audio.SampleRate * MinimumAudioMilliseconds / 1000);
        if (audio.Samples.Length < minimumSamples)
        {
            return string.Empty;
        }

        if (PcmWave.SizeOf(audio) > MaximumAudioBytes)
        {
            throw Failure(TranscriptionErrorCode.RecordingTooLong);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var body = await Task.Run(() => BuildRequestBody(PcmWave.Encode(audio), language), cancellationToken).ConfigureAwait(false);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(requestTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Add(GeminiApi.KeyHeader, apiKeyProvider.GetApiKey());
        request.Content = new ReadOnlyMemoryContent(body);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        try
        {
            using var response = await httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw Failure(await GeminiApi.ReadFailureAsync(response, deadline.Token).ConfigureAwait(false));
            }

            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: deadline.Token).ConfigureAwait(false);
            return ReadTranscript(json);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw Failure(TranscriptionErrorCode.Timeout);
        }
        catch (JsonException)
        {
            throw Failure(TranscriptionErrorCode.InvalidResponse);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            throw Failure(TranscriptionErrorCode.Network);
        }
    }

    internal static ReadOnlyMemory<byte> BuildRequestBody(byte[] wave, string? language)
    {
        // Room for the base64 text and the few fields around it, so ten minutes of audio are not copied again and again.
        var buffer = new MemoryStream((wave.Length / 3 * 4) + 1024);
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteStartArray("contents");
            json.WriteStartObject();
            json.WriteStartArray("parts");
            json.WriteStartObject();
            json.WriteStartObject("inlineData");
            json.WriteString("mimeType", "audio/wav");
            json.WriteBase64String("data", wave);
            json.WriteEndObject();
            json.WriteEndObject();
            json.WriteEndArray();
            json.WriteEndObject();
            json.WriteEndArray();
            json.WriteStartObject("generationConfig");
            json.WriteStartObject("audioTranscriptionConfig");
            json.WriteString("mode", "VERBATIM");
            if (language is not null)
            {
                json.WriteStartArray("languageCodes");
                json.WriteStringValue(language);
                json.WriteEndArray();
            }

            json.WriteEndObject();
            json.WriteEndObject();
            json.WriteEndObject();
        }

        return buffer.GetBuffer().AsMemory(0, (int)buffer.Length);
    }

    private static string ReadTranscript(JsonDocument answer)
    {
        try
        {
            return ReadTranscript(answer.RootElement);
        }
        catch (InvalidOperationException exception) when (exception is not TranscriptionException)
        {
            // What JsonElement throws when a value is not of the expected kind or its text is broken.
            throw Failure(TranscriptionErrorCode.InvalidResponse);
        }
    }

    private static string ReadTranscript(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("candidates", out var candidates)
            || candidates.ValueKind != JsonValueKind.Array
            || candidates.GetArrayLength() == 0)
        {
            var blocked = root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("promptFeedback", out var feedback)
                && TextOf(feedback, "blockReason").Length > 0;
            throw Failure(blocked ? TranscriptionErrorCode.Incomplete : TranscriptionErrorCode.InvalidResponse);
        }

        var candidate = candidates[0];
        var finishReason = TextOf(candidate, "finishReason");
        if (finishReason is not ("" or "STOP" or "FINISH_REASON_UNSPECIFIED"))
        {
            // Cut off by a filter or a limit. A part of the speech under "Готово" would be worse than an error.
            throw Failure(TranscriptionErrorCode.Incomplete);
        }

        var text = JoinParts(candidate);
        if (text.Length == 0 && finishReason != "STOP")
        {
            throw Failure(TranscriptionErrorCode.InvalidResponse);
        }

        // Silence is a normal answer: "STOP" and no content at all.
        return text;
    }

    private static string JoinParts(JsonElement candidate)
    {
        if (!candidate.TryGetProperty("content", out var content) || !content.TryGetProperty("parts", out var parts))
        {
            return string.Empty;
        }

        var text = new StringBuilder();
        foreach (var part in parts.EnumerateArray())
        {
            var piece = TextOf(part, "text");
            if (piece.Length == 0 && part.TryGetProperty("audioTranscription", out var transcription))
            {
                piece = TextOf(transcription, "text");
            }

            if (piece.Length == 0)
            {
                continue;
            }

            // Every part is a stretch of speech of its own; the words at the seam must not run together.
            if (text.Length > 0
                && !char.IsWhiteSpace(text[^1]) && !OpeningPunctuation.Contains(text[^1], StringComparison.Ordinal)
                && !char.IsWhiteSpace(piece[0]) && !ClosingPunctuation.Contains(piece[0], StringComparison.Ordinal))
            {
                text.Append(' ');
            }

            text.Append(piece);
        }

        return text.ToString().Trim();
    }

    // A field may be absent, but one of another kind means a damaged answer: an error is better than speech lost in silence.
    private static string TextOf(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return string.Empty;
        }

        return value.ValueKind == JsonValueKind.String ? value.GetString()! : throw new JsonException();
    }

    private static TranscriptionException Failure(TranscriptionErrorCode code) =>
        new(code, VoiceInputStrings.GeminiError(code));
}
