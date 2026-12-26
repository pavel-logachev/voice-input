using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace VoiceInput.Asr.Worker;

/// <summary>
/// tinyasr (Telegram): a Zipformer2 transducer with punctuation and capitals, int4 on the CPU.
/// Each request is one recorded segment, decoded by the full-context pass with beam search.
/// </summary>
internal sealed class TinyAsrSession : IRecognizer
{
    private const uint DefaultBeam = 0; // The library's default: width 4.
    private const string DefaultLanguage = "ru";
    private nint models;
    private readonly string? languages;

    public TinyAsrSession(string runtimeDirectory, string modelPath, string vadPath, string? language, int threads)
    {
        TinyAsrNative.Configure(runtimeDirectory);
        var asr = File.ReadAllBytes(Path.GetFullPath(modelPath));
        var vad = File.ReadAllBytes(Path.GetFullPath(vadPath));
        var error = new byte[512];
        models = TinyAsrNative.Load(asr, (nuint)asr.Length, vad, (nuint)vad.Length, error, (nuint)error.Length);
        if (models == nint.Zero)
        {
            var end = Array.IndexOf(error, (byte)0);
            var reason = Encoding.UTF8.GetString(error, 0, end < 0 ? error.Length : end);
            throw new InvalidOperationException($"Could not load the tinyasr model: {reason}.");
        }

        if (threads > 1)
        {
            TinyAsrNative.SetThreads(models, (uint)threads);
        }

        var known = Languages();
        // Always one language: with all of them the model often hears Russian as Ukrainian (measured: 41 % WER
        // against 22 % with "ru" on the same Russian set). The user's choice when the model knows it, else Russian.
        languages = language is not null && known.Contains(language, StringComparer.OrdinalIgnoreCase) ? language
            : known.Contains(DefaultLanguage, StringComparer.OrdinalIgnoreCase) ? DefaultLanguage
            : null;
        Backend = $"tinyasr v{TinyAsrNative.Version()} cpu threads={Math.Max(1, threads)} langs={languages ?? string.Join(',', known)}";
    }

    public string Backend { get; }

    public string Transcribe(float[] samples)
    {
        ObjectDisposedException.ThrowIf(models == nint.Zero, this);
        ArgumentNullException.ThrowIfNull(samples);
        ArgumentOutOfRangeException.ThrowIfZero(samples.Length);

        var file = TinyAsrNative.FileNew(models, samples, (nuint)samples.Length, languages, DefaultBeam);
        if (file == nint.Zero)
        {
            throw new InvalidOperationException("tinyasr could not start the transcription.");
        }

        try
        {
            var text = new StringBuilder();
            for (var piece = TinyAsrNative.FileNext(file); piece != nint.Zero; piece = TinyAsrNative.FileNext(file))
            {
                AppendWords(text, Marshal.PtrToStringUTF8(piece) ?? "[]");
            }

            return TinyAsrText.Finish(text.ToString());
        }
        finally
        {
            TinyAsrNative.FileFree(file);
        }
    }

    private List<string> Languages()
    {
        var result = new List<string>();
        var count = TinyAsrNative.LanguageCount(models);
        for (uint index = 0; index < count; index++)
        {
            var code = Marshal.PtrToStringUTF8(TinyAsrNative.Language(models, index));
            if (!string.IsNullOrEmpty(code))
            {
                result.Add(code);
            }
        }

        return result;
    }

    // Words come as [{"text":"Привет,","start":0.5,"end":0.9}, {"text":"...","join":true}]; join: no space before.
    private static void AppendWords(StringBuilder text, string json)
    {
        using var document = JsonDocument.Parse(json);
        foreach (var word in document.RootElement.EnumerateArray())
        {
            var value = word.TryGetProperty("text", out var t) ? t.GetString() : null;
            if (string.IsNullOrEmpty(value))
            {
                continue;
            }

            var join = word.TryGetProperty("join", out var j) && j.ValueKind == JsonValueKind.True;
            if (text.Length > 0 && !join)
            {
                text.Append(' ');
            }

            text.Append(value);
        }
    }

    public void Dispose()
    {
        if (models == nint.Zero)
        {
            return;
        }

        TinyAsrNative.Free(models);
        models = nint.Zero;
        GC.SuppressFinalize(this);
    }
}

internal static class TinyAsrText
{
    /// <summary>
    /// The end-of-turn head marks a sentence it thinks goes on with "..."; a dictation segment ends where the user
    /// stopped or where the app cut a long recording, so the dots are dropped there.
    /// </summary>
    public static string Finish(string text)
    {
        var result = text.Trim();
        while (result.EndsWith("...", StringComparison.Ordinal))
        {
            result = result[..^3].TrimEnd();
        }

        if (result.EndsWith('…'))
        {
            result = result[..^1].TrimEnd();
        }

        return result;
    }
}
