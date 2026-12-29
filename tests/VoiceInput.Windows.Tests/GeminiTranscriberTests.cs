using System.Net;
using System.Text.Json;
using VoiceInput.Core.Audio;
using VoiceInput.Windows.Transcription;

namespace VoiceInput.Windows.Tests.Transcription;

public sealed class GeminiTranscriberTests
{
    [Fact]
    public async Task SendsVerbatimRequestWithWaveKeyHeaderAndLanguage()
    {
        var handler = new GeminiStubHandler(HttpStatusCode.OK, Transcript("  Привет, мир.  "));
        var audio = Speech();

        var text = await Create(handler, language: "ru").TranscribeAsync(audio, CancellationToken.None);

        Assert.Equal("Привет, мир.", text);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/models/gemini-transcribe-1:generateContent", request.Uri.AbsoluteUri);
        Assert.Equal(GeminiAnswers.ApiKey, request.ApiKey);
        Assert.Null(request.Authorization);
        Assert.Equal("application/json", request.ContentType);

        // Google rejects unknown fields, so the whole shape is pinned, not only the parts that matter.
        var expected = """
            {"contents":[{"parts":[{"inlineData":{"mimeType":"audio/wav","data":"WAVE"}}]}],
            "generationConfig":{"audioTranscriptionConfig":{"mode":"VERBATIM","languageCodes":["ru"]}}}
            """.Replace("WAVE", Convert.ToBase64String(PcmWave.Encode(audio)), StringComparison.Ordinal);
        using var expectedDoc = JsonDocument.Parse(expected);
        using var actualDoc = JsonDocument.Parse(request.Body);
        Assert.True(JsonElement.DeepEquals(expectedDoc.RootElement, actualDoc.RootElement));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task AutomaticLanguageLeavesTheHintOutAndStaysVerbatim(string? language)
    {
        var handler = new GeminiStubHandler(HttpStatusCode.OK, Transcript("Да."));

        await Create(handler, language).TranscribeAsync(Speech(), CancellationToken.None);

        using var body = JsonDocument.Parse(Assert.Single(handler.Requests).Body);
        var config = body.RootElement.GetProperty("generationConfig").GetProperty("audioTranscriptionConfig");
        Assert.Equal("VERBATIM", config.GetProperty("mode").GetString());
        Assert.False(config.TryGetProperty("languageCodes", out _));
    }

    [Fact]
    public async Task SilenceIsAnEmptyTextAndNotAnError()
    {
        // The live answer to a silent recording: HTTP 200, "STOP" and no "content" at all.
        const string silence = """{"candidates":[{"finishReason":"STOP","index":0}],"usageMetadata":{"promptTokenCount":25}}""";

        Assert.Equal(string.Empty, await TranscribeAsync(silence));
        Assert.Equal(string.Empty, await TranscribeAsync("""{"candidates":[{"content":{"role":"model"},"finishReason":"STOP"}]}"""));
        Assert.Equal(string.Empty, await TranscribeAsync(Transcript("  \n ")));
    }

    [Fact]
    public async Task PartsAreJoinedWithoutGluedWordsOrLooseCommas()
    {
        const string answer = """
            {"candidates":[{"content":{"parts":[
              {"text":"Первая часть","audioTranscription":{"text":"Первая часть"}},
              {"text":", вторая."},
              {"audioTranscription":{"text":"Третья"}},
              {"text":" и четвертая"},
              {"inlineData":{"mimeType":"audio/wav"}},
              {"text":"«пятая»"}]},"finishReason":"STOP"}]}
            """;

        Assert.Equal("Первая часть, вторая. Третья и четвертая «пятая»", await TranscribeAsync(answer));
        Assert.Equal("Он сказал: «Да» (тихо).", await TranscribeAsync(
            """{"candidates":[{"content":{"parts":[{"text":"Он сказал: «"},{"text":"Да"},{"text":"» ("},{"text":"тихо"},{"text":")."}]},"finishReason":"STOP"}]}"""));
    }

    [Theory]
    [InlineData("""{"candidates":[{"content":{"parts":[{"text":"Начало фразы"}]},"finishReason":"MAX_TOKENS"}]}""", TranscriptionErrorCode.Incomplete)]
    [InlineData("""{"candidates":[{"finishReason":"PROHIBITED_CONTENT"}]}""", TranscriptionErrorCode.Incomplete)]
    [InlineData("""{"promptFeedback":{"blockReason":"SAFETY"}}""", TranscriptionErrorCode.Incomplete)]
    [InlineData("""{"candidates":[]}""", TranscriptionErrorCode.InvalidResponse)]
    [InlineData("""{"candidates":[{"index":0}]}""", TranscriptionErrorCode.InvalidResponse)]
    [InlineData("""{"other":1}""", TranscriptionErrorCode.InvalidResponse)]
    [InlineData("[]", TranscriptionErrorCode.InvalidResponse)]
    // A damaged piece between two good ones: the rest must not pass for the whole dictation.
    [InlineData("""{"candidates":[{"content":{"parts":[{"text":"Начало"},{"text":7},{"text":"конец"}]},"finishReason":"STOP"}]}""", TranscriptionErrorCode.InvalidResponse)]
    [InlineData("""{"candidates":[{"content":{"parts":[{"text":"Начало"},null]},"finishReason":"STOP"}]}""", TranscriptionErrorCode.InvalidResponse)]
    [InlineData("""{"candidates":[{"content":{"parts":[{"text":"Начало"},{"audioTranscription":"конец"}]},"finishReason":"STOP"}]}""", TranscriptionErrorCode.InvalidResponse)]
    [InlineData("""{"candidates":[{"content":{"parts":[{"text":"\ud800"}]},"finishReason":"STOP"}]}""", TranscriptionErrorCode.InvalidResponse)]
    [InlineData("""{"candidates":[{"content":{"parts":{"text":"Начало"}},"finishReason":"STOP"}]}""", TranscriptionErrorCode.InvalidResponse)]
    [InlineData("""{"candidates":[{"content":"Начало","finishReason":"STOP"}]}""", TranscriptionErrorCode.InvalidResponse)]
    [InlineData("""{"candidates":[{"content":{"parts":[{"text":"Начало"}]},"finishReason":2}]}""", TranscriptionErrorCode.InvalidResponse)]
    [InlineData("""{"candidates":[null]}""", TranscriptionErrorCode.InvalidResponse)]
    [InlineData("not json", TranscriptionErrorCode.InvalidResponse)]
    public async Task CutOffOrDamagedAnswersNeverPassForTextOrSilence(string answer, TranscriptionErrorCode expected)
    {
        var error = await Assert.ThrowsAsync<TranscriptionException>(() => TranscribeAsync(answer));

        Assert.Equal(expected, error.Code);
        Assert.Equal(VoiceInputStrings.GeminiError(expected), error.Message);
    }

    [Theory]
    [InlineData(400, GeminiAnswers.InvalidKey, TranscriptionErrorCode.Unauthorized, "отклонил API-ключ")]
    [InlineData(401, "{}", TranscriptionErrorCode.Unauthorized, "отклонил API-ключ")]
    [InlineData(400, """{"error":{"code":400,"message":"Invalid API key","status":"INVALID_ARGUMENT"}}""", TranscriptionErrorCode.Unauthorized, "отклонил API-ключ")]
    [InlineData(400, """{"error":{"code":400,"message":"API key expired. Please renew the API key."}}""", TranscriptionErrorCode.Unauthorized, "отклонил API-ключ")]
    [InlineData(403, GeminiAnswers.LeakedKey, TranscriptionErrorCode.Unauthorized, "отклонил API-ключ")]
    [InlineData(402, GeminiAnswers.CreditsDepleted, TranscriptionErrorCode.PaymentRequired, "Баланс Gemini API закончился")]
    [InlineData(402, "", TranscriptionErrorCode.PaymentRequired, "Google AI Studio")]
    [InlineData(429, GeminiAnswers.CreditsDepleted, TranscriptionErrorCode.PaymentRequired, "Баланс Gemini API закончился")]
    [InlineData(403, "<html>403</html>", TranscriptionErrorCode.AccessDenied, "ограничения ключа")]
    [InlineData(400, GeminiAnswers.BillingDisabled, TranscriptionErrorCode.AccessDenied, "оплату проекта")]
    [InlineData(400, GeminiAnswers.WrongLocation, TranscriptionErrorCode.RegionUnavailable, "в стране")]
    [InlineData(429, GeminiAnswers.QuotaExceeded, TranscriptionErrorCode.RateLimited, "Лимит запросов")]
    [InlineData(400, GeminiAnswers.BadArgument, TranscriptionErrorCode.InvalidRequest, "не принял запрос")]
    [InlineData(307, "", TranscriptionErrorCode.InvalidRequest, "не принял запрос")]
    [InlineData(404, "{}", TranscriptionErrorCode.ModelUnavailable, "недоступна")]
    [InlineData(413, "", TranscriptionErrorCode.RecordingTooLong, "слишком длинная")]
    [InlineData(503, "[1]", TranscriptionErrorCode.ServiceUnavailable, "временно недоступен")]
    public async Task EveryFailureOfGoogleHasItsOwnMessage(int status, string body, TranscriptionErrorCode expected, string fragment)
    {
        var error = await FailAsync(new GeminiStubHandler((HttpStatusCode)status, body));

        Assert.Equal(expected, error.Code);
        Assert.Contains(fragment, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(GeminiAnswers.ApiKey, error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TimeoutNetworkFailureAndBrokenBodyAreToldApart()
    {
        var slow = new GeminiTranscriber(
            new HttpClient(new GeminiStubHandler(HttpStatusCode.OK, "{}") { Delay = TimeSpan.FromSeconds(30) }),
            new FixedGeminiKey(),
            requestTimeout: TimeSpan.FromMilliseconds(80));
        var timeout = await Assert.ThrowsAsync<TranscriptionException>(() => slow.TranscribeAsync(Speech(), CancellationToken.None).AsTask());
        Assert.Equal(TranscriptionErrorCode.Timeout, timeout.Code);

        var offline = await FailAsync(new GeminiStubHandler(HttpStatusCode.OK, "{}")
        {
            Throw = new HttpRequestException("tls", new IOException("reset")),
        });
        Assert.Equal(TranscriptionErrorCode.Network, offline.Code);
        Assert.Contains("подключение к интернету", offline.Message, StringComparison.Ordinal);

        Assert.Equal(TranscriptionErrorCode.Network, (await FailAsync(new GeminiStubHandler(HttpStatusCode.OK, "") { Content = new BrokenContent() })).Code);

        // A failure whose body cannot be read still says what the status code says.
        var unread = await FailAsync(new GeminiStubHandler(HttpStatusCode.TooManyRequests, "") { Content = new BrokenContent() });
        Assert.Equal(TranscriptionErrorCode.RateLimited, unread.Code);
    }

    [Fact]
    public async Task CallerCancellationStaysACancellation()
    {
        var handler = new GeminiStubHandler(HttpStatusCode.OK, "{}") { Delay = TimeSpan.FromSeconds(30) };
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(60));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Create(handler).TranscribeAsync(Speech(), cancellation.Token).AsTask());
    }

    [Fact]
    public async Task TooShortAndTooLongRecordingsAreNotSent()
    {
        var handler = new GeminiStubHandler(HttpStatusCode.OK, Transcript("x"));
        var transcriber = Create(handler);

        Assert.Equal(string.Empty, await transcriber.TranscribeAsync(new RecordedAudio(new float[1_000], 16_000), CancellationToken.None));
        var error = await Assert.ThrowsAsync<TranscriptionException>(() => transcriber
            .TranscribeAsync(new RecordedAudio(new float[(GeminiTranscriber.MaximumAudioBytes / 2) + 1], 16_000), CancellationToken.None)
            .AsTask());

        Assert.Equal(TranscriptionErrorCode.RecordingTooLong, error.Code);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task TheLongestDictationFitsIntoOneRequest()
    {
        // Ten minutes is where the recorder stops by itself; Google takes requests up to 100 MB.
        var samples = (int)(VoiceInput.Windows.Audio.WasapiPushToTalkRecorder.MaximumRecordingDuration.TotalSeconds * 16_000);
        var handler = new GeminiStubHandler(HttpStatusCode.OK, Transcript("Готово."));

        Assert.Equal("Готово.", await Create(handler).TranscribeAsync(new RecordedAudio(new float[samples], 16_000), CancellationToken.None));

        Assert.InRange(Assert.Single(handler.Requests).Body.Length, 25_000_000, 100_000_000);
        Assert.True(((long)GeminiTranscriber.MaximumAudioBytes * 4 / 3) + 1024 < 100_000_000);
    }

    [Fact]
    public async Task MissingKeyIsExplainedBeforeAnythingIsSent()
    {
        var missing = Path.Combine(Path.GetTempPath(), "voiceinput-gemini-" + Guid.NewGuid().ToString("N"), "key");
        var handler = new GeminiStubHandler(HttpStatusCode.OK, "{}");
        var transcriber = new GeminiTranscriber(new HttpClient(handler), new DpapiGeminiApiKeyProvider(missing));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => transcriber.TranscribeAsync(Speech(), CancellationToken.None).AsTask());

        Assert.Contains("Добавьте его в настройках", error.Message, StringComparison.Ordinal);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void PlainHttpAndNonPositiveTimeoutAreRefused()
    {
        Assert.Throws<ArgumentException>(() => new GeminiTranscriber(
            new HttpClient(), new FixedGeminiKey(), new Uri("http://generativelanguage.googleapis.com/v1beta/models/x:generateContent")));
        Assert.Throws<ArgumentOutOfRangeException>(() => new GeminiTranscriber(
            new HttpClient(), new FixedGeminiKey(), requestTimeout: TimeSpan.Zero));
    }

    private static GeminiTranscriber Create(GeminiStubHandler handler, string? language = null) =>
        new(new HttpClient(handler), new FixedGeminiKey(), language: language);

    private static Task<string> TranscribeAsync(string answer) =>
        Create(new GeminiStubHandler(HttpStatusCode.OK, answer)).TranscribeAsync(Speech(), CancellationToken.None).AsTask();

    private static Task<TranscriptionException> FailAsync(GeminiStubHandler handler) =>
        Assert.ThrowsAsync<TranscriptionException>(() => Create(handler).TranscribeAsync(Speech(), CancellationToken.None).AsTask());

    private static string Transcript(string text) => JsonSerializer.Serialize(new
    {
        candidates = new[] { new { content = new { parts = new[] { new { text } }, role = "model" }, finishReason = "STOP" } },
    });

    private static RecordedAudio Speech() => new([.. Enumerable.Range(0, 16_000).Select(static i => MathF.Sin(i / 20f) / 2)], 16_000);
}
