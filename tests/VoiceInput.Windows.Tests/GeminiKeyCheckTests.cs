using System.Net;
using VoiceInput.Windows.Transcription;

namespace VoiceInput.Windows.Tests.Transcription;

public sealed class GeminiKeyCheckTests
{
    [Fact]
    public async Task AcceptedKeyIsAskedAboutTheTranscriptionModelWithoutBilling()
    {
        var handler = new GeminiStubHandler(HttpStatusCode.OK, """{"name":"models/gemini-transcribe-1"}""");

        var result = await GeminiKeyCheck.CheckAsync(new HttpClient(handler), $"  {GeminiAnswers.ApiKey}\r\n", CancellationToken.None);

        Assert.Equal(ApiKeyCheckStatus.Accepted, result.Status);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/models/gemini-transcribe-1", request.Uri.AbsoluteUri);
        Assert.Equal(GeminiAnswers.ApiKey, request.ApiKey);
        Assert.Empty(request.Body);
    }

    [Theory]
    [InlineData(400, GeminiAnswers.InvalidKey, ApiKeyCheckStatus.Rejected, "отклонил ключ")]
    [InlineData(401, "{}", ApiKeyCheckStatus.Rejected, "отклонил ключ")]
    [InlineData(402, GeminiAnswers.CreditsDepleted, ApiKeyCheckStatus.Restricted, "баланс Gemini API закончился")]
    [InlineData(403, "{}", ApiKeyCheckStatus.Restricted, "ограничения ключа")]
    [InlineData(404, "{}", ApiKeyCheckStatus.Restricted, "gemini-transcribe-1")]
    [InlineData(400, GeminiAnswers.WrongLocation, ApiKeyCheckStatus.Inconclusive, "в стране")]
    [InlineData(400, GeminiAnswers.BadArgument, ApiKeyCheckStatus.Inconclusive, "не завершилась")]
    [InlineData(429, GeminiAnswers.QuotaExceeded, ApiKeyCheckStatus.Inconclusive, "Лимит запросов")]
    [InlineData(502, "<html></html>", ApiKeyCheckStatus.Inconclusive, "временно недоступен")]
    // The sign-in page of a public network or a proxy answers 200 too, and says nothing about the key.
    [InlineData(200, "<html>Войдите в сеть</html>", ApiKeyCheckStatus.Inconclusive, "ответил не Google")]
    [InlineData(200, "{}", ApiKeyCheckStatus.Inconclusive, "ответил не Google")]
    [InlineData(200, "[]", ApiKeyCheckStatus.Inconclusive, "ответил не Google")]
    [InlineData(200, "", ApiKeyCheckStatus.Inconclusive, "ответил не Google")]
    public async Task EveryAnswerHasItsOwnExplanation(int status, string body, ApiKeyCheckStatus expected, string fragment)
    {
        var result = await GeminiKeyCheck.CheckAsync(
            new HttpClient(new GeminiStubHandler((HttpStatusCode)status, body)), GeminiAnswers.ApiKey, CancellationToken.None);

        Assert.Equal(expected, result.Status);
        Assert.Contains(fragment, result.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("hello", "не похоже")]
    [InlineData("sk-proj-0123456789abcdefghijklmnopqrstuvwxyz0123", "ключ OpenAI")]
    public async Task ObviousNonKeyIsRejectedWithoutANetworkCall(string key, string fragment)
    {
        var handler = new GeminiStubHandler(HttpStatusCode.OK, "{}");

        var result = await GeminiKeyCheck.CheckAsync(new HttpClient(handler), key, CancellationToken.None);

        Assert.Equal(ApiKeyCheckStatus.Rejected, result.Status);
        Assert.Contains(fragment, result.Message, StringComparison.Ordinal);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task NetworkFailureIsInconclusiveAndCancellationIsNotSwallowed()
    {
        var offline = new GeminiStubHandler(HttpStatusCode.OK, "{}") { Throw = new HttpRequestException("down") };
        var result = await GeminiKeyCheck.CheckAsync(new HttpClient(offline), GeminiAnswers.ApiKey, CancellationToken.None);
        Assert.Equal(ApiKeyCheckStatus.Inconclusive, result.Status);
        Assert.Contains("подключение к интернету", result.Message, StringComparison.Ordinal);

        var slow = new GeminiStubHandler(HttpStatusCode.OK, "{}") { Delay = TimeSpan.FromSeconds(30) };
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(60));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => GeminiKeyCheck.CheckAsync(new HttpClient(slow), GeminiAnswers.ApiKey, cancellation.Token));
    }

    [Fact]
    public async Task PlainHttpEndpointIsRefused() =>
        await Assert.ThrowsAsync<ArgumentException>(() => GeminiKeyCheck.CheckAsync(
            new HttpClient(new GeminiStubHandler(HttpStatusCode.OK, "{}")),
            GeminiAnswers.ApiKey,
            CancellationToken.None,
            new Uri("http://generativelanguage.googleapis.com/v1beta/models/x")));
}
