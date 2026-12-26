namespace VoiceInput.Windows.Transcription;

/// <summary>What the isolated worker loads: which native engine, its runtime folder and its model files.</summary>
public sealed record LocalWorkerSpec(
    string Engine,
    string RuntimeDirectory,
    string ModelPath,
    string? VadPath = null,
    string? Language = null,
    int Threads = 1)
{
    public const string GigaAmEngine = "gigaam";
    public const string TinyAsrEngine = "tinyasr";

    public static LocalWorkerSpec GigaAm(string runtimeDirectory, string modelPath) =>
        new(GigaAmEngine, runtimeDirectory, modelPath);

    public static LocalWorkerSpec TinyAsr(string runtimeDirectory, string modelPath, string vadPath, string? language, int threads) =>
        new(TinyAsrEngine, runtimeDirectory, modelPath, vadPath, language, threads);

    /// <summary>The native library the runtime folder must contain.</summary>
    public string RuntimeLibrary => Engine == TinyAsrEngine ? "tinyasr.dll" : "transcribe.dll";

    /// <summary>Command line of the worker, as --name value pairs.</summary>
    public IEnumerable<(string Name, string Value)> Arguments()
    {
        yield return ("engine", Engine);
        yield return ("runtime", RuntimeDirectory);
        yield return ("model", ModelPath);
        if (VadPath is not null) yield return ("vad", VadPath);
        if (!string.IsNullOrWhiteSpace(Language)) yield return ("language", Language);
        if (Threads > 1) yield return ("threads", Threads.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }
}
