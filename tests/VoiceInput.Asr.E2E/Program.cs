using System.Diagnostics;
using VoiceInput.Core.Activation;
using VoiceInput.Core.Transcription;
using VoiceInput.Windows.Audio;
using VoiceInput.Windows.Settings;
using VoiceInput.Windows.Transcription;

if (Optional(args, "engine") is "gemini")
{
    return await RunGeminiAsync(args);
}

var options = ParseArguments(args);
// --engine tinyasr (with --vad, optional --language and --threads) runs Telegram's tinyasr; GigaAM otherwise.
var spec = string.Equals(options.Engine, LocalWorkerSpec.TinyAsrEngine, StringComparison.OrdinalIgnoreCase)
    ? LocalWorkerSpec.TinyAsr(options.RuntimeDirectory, options.ModelPath,
        options.VadPath ?? throw new ArgumentException("Missing required --vad argument."), options.Language, options.Threads)
    : LocalWorkerSpec.GigaAm(options.RuntimeDirectory, options.ModelPath);
await using var client = new GigaAmWorkerClient(options.WorkerExecutable, spec);
await client.StartAsync(CancellationToken.None);

return await DictateAsync(new SegmentingTranscriber(client), options.PcmPath, options.ExpectedText);

// --engine gemini --pcm <file> [--expected <text>] [--language ru]: the live Gemini API with the key saved in the
// application's settings. The key is never printed. Without --expected any text passes and is shown, but not an empty one.
static async Task<int> RunGeminiAsync(string[] arguments)
{
    Console.OutputEncoding = System.Text.Encoding.UTF8;
    var key = new DpapiGeminiApiKeyProvider();
    try
    {
        using (var http = GeminiKeyCheck.CreateHttpClient())
        {
            var check = await GeminiKeyCheck.CheckAsync(http, key.GetApiKey(), CancellationToken.None);
            Console.WriteLine($"GEMINI_KEY {check.Status}: {check.Message}");
        }

        var factory = new TranscriptionEngineFactory(new DpapiOpenAiApiKeyProvider(), string.Empty, key);
        await using var engine = await factory.CreateAsync(
            new AppSettings { Engine = TranscriptionEngine.Gemini, Language = Optional(arguments, "language") }, null, CancellationToken.None);
        var pcm = Optional(arguments, "pcm") ?? throw new ArgumentException("Missing required --pcm argument.");
        return await DictateAsync(engine.Transcriber, pcm, Optional(arguments, "expected"));
    }
    catch (InvalidOperationException exception)
    {
        Console.Error.WriteLine($"ASR_E2E_FAIL {(exception as TranscriptionException)?.Code}: {exception.Message}");
        return 1;
    }
}

static async Task<int> DictateAsync(ITranscriber transcriber, string pcmPath, string? expectedText)
{
    var inserter = new RecordingTextInserter();
    var workflow = new DictationWorkflow(
        new FixedTargetCapture(),
        new NoOpOverlay(),
        new ImmediateReleaseGate(),
        inserter,
        new NoOpDelay(),
        new PcmFixtureAudioRecorder(pcmPath),
        transcriber);

    var stopwatch = Stopwatch.StartNew();
    var accepted = await workflow.TryActivateAsync(CancellationToken.None);
    stopwatch.Stop();

    if (!accepted || (expectedText is null
        ? string.IsNullOrWhiteSpace(inserter.Text)
        : !string.Equals(inserter.Text, expectedText, StringComparison.Ordinal)))
    {
        Console.Error.WriteLine($"ASR_E2E_FAIL expected={expectedText ?? "any text"} actual={inserter.Text}");
        return 1;
    }

    Console.OutputEncoding = System.Text.Encoding.UTF8;
    Console.WriteLine($"ASR_E2E_PASS elapsed_ms={stopwatch.ElapsedMilliseconds} text={inserter.Text}");
    return 0;
}

static string? Optional(string[] arguments, string name)
{
    var index = Array.IndexOf(arguments, "--" + name);
    return index >= 0 && index + 1 < arguments.Length && arguments[index + 1].Length > 0 ? arguments[index + 1] : null;
}

static Options ParseArguments(string[] arguments)
{
    var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    for (var index = 0; index < arguments.Length; index += 2)
    {
        if (index + 1 >= arguments.Length || !arguments[index].StartsWith("--", StringComparison.Ordinal))
        {
            throw new ArgumentException("Arguments must use --name value pairs.");
        }

        values[arguments[index][2..]] = arguments[index + 1];
    }

    return new Options(
        Require("worker"),
        Require("runtime"),
        Require("model"),
        Require("pcm"),
        Require("expected"),
        Optional("engine") ?? LocalWorkerSpec.GigaAmEngine,
        Optional("vad"),
        Optional("language"),
        int.TryParse(Optional("threads"), out var threads) ? threads : 1);

    string Require(string name) => Optional(name) ?? throw new ArgumentException($"Missing required --{name} argument.");

    string? Optional(string name) => values.TryGetValue(name, out var value) && value.Length > 0 ? value : null;
}

internal sealed record Options(
    string WorkerExecutable,
    string RuntimeDirectory,
    string ModelPath,
    string PcmPath,
    string ExpectedText,
    string Engine,
    string? VadPath,
    string? Language,
    int Threads);

internal sealed class FixedTargetCapture : IInputTargetCapture
{
    public InputTarget Capture() => new((nint)42, 7);
}

internal sealed class NoOpOverlay : IActivationOverlay
{
    public void Show(ActivationVisualState state)
    {
    }

    public void Hide()
    {
    }
}

internal sealed class ImmediateReleaseGate : IModifierReleaseGate
{
    public ValueTask WaitAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
}

internal sealed class RecordingTextInserter : ITextInserter
{
    public string? Text { get; private set; }

    public ValueTask InsertAsync(InputTarget target, string text, CancellationToken cancellationToken)
    {
        Text = text;
        return ValueTask.CompletedTask;
    }
}

internal sealed class NoOpDelay : IAsyncDelay
{
    public ValueTask DelayAsync(TimeSpan delay, CancellationToken cancellationToken) => ValueTask.CompletedTask;
}
