using System.Net;
using System.Text;
using VoiceInput.Windows.Transcription;

namespace VoiceInput.Windows.Tests.Transcription;

/// <summary>Google's answers as they arrive from the live API, shared by the Gemini tests.</summary>
internal static class GeminiAnswers
{
    // Not a real key: letters and digits of the right shape only.
    public const string ApiKey = "AIzaTest-0123456789_abcdefghijklmnopqrs";

    public const string InvalidKey = """
        {"error":{"code":400,"message":"API key not valid. Please pass a valid API key.","status":"INVALID_ARGUMENT",
        "details":[{"@type":"type.googleapis.com/google.rpc.ErrorInfo","reason":"API_KEY_INVALID","domain":"googleapis.com"}]}}
        """;

    public const string BadArgument = """
        {"error":{"code":400,"message":"Request contains an invalid argument.","status":"INVALID_ARGUMENT"}}
        """;

    public const string CreditsDepleted = """
        {"error":{"code":402,"message":"Your prepayment credits are depleted. Please go to AI Studio to manage your billing.","status":"payment_required"}}
        """;

    public const string WrongLocation = """
        {"error":{"code":400,"message":"User location is not supported for the API use.","status":"FAILED_PRECONDITION"}}
        """;

    public const string BillingDisabled = """
        {"error":{"code":400,"message":"Billing is disabled for this project.","status":"FAILED_PRECONDITION"}}
        """;

    public const string LeakedKey = """
        {"error":{"code":403,"message":"Your API key was reported as leaked. Please use another API key.","status":"PERMISSION_DENIED"}}
        """;

    public const string QuotaExceeded = """
        {"error":{"code":429,"message":"You exceeded your current quota.","status":"RESOURCE_EXHAUSTED"}}
        """;
}

internal sealed class FixedGeminiKey(string key = GeminiAnswers.ApiKey) : IGeminiApiKeyProvider
{
    public string GetApiKey() => key;
}

internal sealed record GeminiRequest(HttpMethod Method, Uri Uri, string? ApiKey, string? Authorization, string? ContentType, byte[] Body);

internal sealed class GeminiStubHandler(HttpStatusCode status, string body) : HttpMessageHandler
{
    public List<GeminiRequest> Requests { get; } = [];

    public TimeSpan Delay { get; init; }

    public Exception? Throw { get; init; }

    public HttpContent? Content { get; init; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(new GeminiRequest(
            request.Method,
            request.RequestUri!,
            request.Headers.TryGetValues("x-goog-api-key", out var keys) ? Assert.Single(keys) : null,
            request.Headers.Authorization?.ToString(),
            request.Content?.Headers.ContentType?.ToString(),
            request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken)));
        if (Throw is not null)
        {
            throw Throw;
        }

        if (Delay > TimeSpan.Zero)
        {
            await Task.Delay(Delay, cancellationToken);
        }

        return new HttpResponseMessage(status) { Content = Content ?? new StringContent(body, Encoding.UTF8, "application/json") };
    }
}

/// <summary>A body whose connection breaks while it is being read.</summary>
internal sealed class BrokenContent : HttpContent
{
    protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new BrokenStream());

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => throw new IOException("connection reset");

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }

    private sealed class BrokenStream : MemoryStream
    {
        public override int Read(Span<byte> buffer) => throw new IOException("connection reset");

        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("connection reset");

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new IOException("connection reset");
    }
}
