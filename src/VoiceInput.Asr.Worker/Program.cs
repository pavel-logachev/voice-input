using System.IO.Pipes;
using VoiceInput.Asr.Worker;

const byte TranscribeCommand = 1;
const byte ShutdownCommand = 2;
const int RequiredSampleRate = 16_000;
const int MaximumSamples = RequiredSampleRate * 25;

var options = ParseArguments(args);
var loadClock = System.Diagnostics.Stopwatch.StartNew();
using IRecognizer model = options.Engine switch
{
    "tinyasr" => new TinyAsrSession(
        options.RuntimeDirectory,
        options.ModelPath,
        options.VadPath ?? throw new ArgumentException("Missing required --vad argument."),
        options.Language,
        options.Threads),
    "gigaam" => new GigaAmSession(options.RuntimeDirectory, options.ModelPath),
    _ => throw new ArgumentException($"Unknown --engine {options.Engine}."),
};
VoiceInput.Core.Diagnostics.EngineDiagnostics.WriteTiming("native-model-load", loadClock.Elapsed);
Console.Error.WriteLine($"VOICE_INPUT_ASR_READY backend={model.Backend}");

using var pipe = new NamedPipeServerStream(
    options.PipeName,
    PipeDirection.InOut,
    1,
    PipeTransmissionMode.Byte,
    PipeOptions.None);
pipe.WaitForConnection();

using var reader = new BinaryReader(pipe, System.Text.Encoding.UTF8, leaveOpen: true);
var writer = new BinaryWriter(pipe, System.Text.Encoding.UTF8, leaveOpen: true);

try
{
    while (pipe.IsConnected)
    {
        byte command;
        try
        {
            command = reader.ReadByte();
        }
        catch (Exception exception) when (exception is EndOfStreamException or IOException or ObjectDisposedException)
        {
            break;
        }

        if (command == ShutdownCommand)
        {
            break;
        }

        if (command != TranscribeCommand)
        {
            if (!TryWriteError(writer, $"Unsupported worker command: {command}."))
            {
                break;
            }

            continue;
        }

        try
        {
            var sampleRate = reader.ReadInt32();
            var sampleCount = reader.ReadInt32();
            if (sampleRate != RequiredSampleRate)
            {
                throw new InvalidDataException($"Expected {RequiredSampleRate} Hz audio, received {sampleRate} Hz.");
            }

            if (sampleCount <= 0 || sampleCount > MaximumSamples)
            {
                throw new InvalidDataException($"Sample count {sampleCount} is outside the supported range.");
            }

            var byteCount = checked(sampleCount * sizeof(float));
            var bytes = reader.ReadBytes(byteCount);
            if (bytes.Length != byteCount)
            {
                throw new EndOfStreamException("The PCM payload ended before all samples were received.");
            }

            var samples = new float[sampleCount];
            Buffer.BlockCopy(bytes, 0, samples, 0, byteCount);
            var text = model.Transcribe(samples);

            writer.Write((byte)0);
            writer.Write(text);
            writer.Flush();
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            // Parent closed or cancelled the pipe while transcribing: exit cleanly without an unhandled crash.
            break;
        }
        catch (Exception exception)
        {
            if (!TryWriteError(writer, exception.Message))
            {
                break;
            }
        }
    }
}
finally
{
    // BinaryWriter.Dispose flushes the underlying stream and throws IOException when the client already disconnected.
    try { writer.Dispose(); }
    catch (Exception exception) when (exception is IOException or ObjectDisposedException) { }
}

static bool TryWriteError(BinaryWriter writer, string message)
{
    try
    {
        writer.Write((byte)1);
        writer.Write(message);
        writer.Flush();
        return true;
    }
    catch (Exception exception) when (exception is IOException or ObjectDisposedException)
    {
        return false;
    }
}

static WorkerOptions ParseArguments(string[] arguments)
{
    var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    for (var index = 0; index < arguments.Length; index += 2)
    {
        if (index + 1 >= arguments.Length || !arguments[index].StartsWith("--", StringComparison.Ordinal))
        {
            throw new ArgumentException("Worker arguments must use --name value pairs.");
        }

        values[arguments[index][2..]] = arguments[index + 1];
    }

    return new WorkerOptions(
        Require("pipe"),
        Require("runtime"),
        Require("model"),
        Optional("engine")?.ToLowerInvariant() ?? "gigaam",
        Optional("vad"),
        Optional("language"),
        int.TryParse(Optional("threads"), out var threads) ? Math.Clamp(threads, 1, 64) : 1);

    string Require(string name) => Optional(name) ?? throw new ArgumentException($"Missing required --{name} argument.");

    string? Optional(string name) => values.TryGetValue(name, out var value) && value.Length > 0 ? value : null;
}

internal sealed record WorkerOptions(
    string PipeName,
    string RuntimeDirectory,
    string ModelPath,
    string Engine,
    string? VadPath,
    string? Language,
    int Threads);
