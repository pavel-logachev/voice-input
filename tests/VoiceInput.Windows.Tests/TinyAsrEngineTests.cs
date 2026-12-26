using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using VoiceInput.Windows.Settings;
using VoiceInput.Windows.Transcription;

namespace VoiceInput.Windows.Tests;

/// <summary>Telegram's tinyasr: its compressed model download, the worker command line and the engine status.</summary>
public sealed class TinyAsrEngineTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "unit-" + Guid.NewGuid().ToString("N"));
    private static readonly byte[] Unpacked = "tinyasr model bytes, uncompressed"u8.ToArray();

    public void Dispose() { if (Directory.Exists(directory)) Directory.Delete(directory, true); }

    private static byte[] Gzip(byte[] data)
    {
        using var memory = new MemoryStream();
        using (var gzip = new GZipStream(memory, CompressionLevel.Optimal, leaveOpen: true)) gzip.Write(data);
        return memory.ToArray();
    }

    private static LocalModelDefinition GzipDefinition(byte[] packed, byte[] unpacked) => new(LocalModelVariant.TinyAsrEnRuUk,
        "test.tzf", new Uri("https://example.com/model.tzf.gz"), Convert.ToHexString(SHA256.HashData(packed)), packed.Length,
        Gzip: true, InstalledSha256: Convert.ToHexString(SHA256.HashData(unpacked)), InstalledSizeBytes: unpacked.Length);

    [Fact]
    public async Task CompressedModelIsUnpackedCheckedAndTheDownloadRemoved()
    {
        var packed = Gzip(Unpacked);
        using var http = new HttpClient(new Handler(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(packed) }));
        await using var manager = new LocalModelManager(directory, http, _ => long.MaxValue, GzipDefinition(packed, Unpacked));
        await manager.StartAsync();
        Assert.Equal(LocalModelState.Ready, manager.Progress.State);
        Assert.Equal(Unpacked, await File.ReadAllBytesAsync(manager.ModelPath));
        Assert.False(File.Exists(manager.TemporaryPath));
        Assert.False(File.Exists(manager.ModelPath + ".unpack"));
        Assert.True(await manager.QueryInstalledAsync());
        Assert.Equal(ModelDeleteResult.Deleted, await manager.DeleteAsync());
        Assert.False(manager.IsInstalled);
    }

    [Fact]
    public async Task UnpackedFileWithWrongHashIsNotInstalled()
    {
        var packed = Gzip("something else"u8.ToArray());
        using var http = new HttpClient(new Handler(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(packed) }));
        await using var manager = new LocalModelManager(directory, http, _ => long.MaxValue, GzipDefinition(packed, Unpacked));
        await manager.StartAsync();
        Assert.Equal(ModelFailureReason.HashMismatch, manager.Progress.FailureReason);
        Assert.False(manager.IsInstalled);
        Assert.False(File.Exists(manager.ModelPath + ".unpack"));
    }

    [Fact]
    public async Task DiskCheckCountsTheDownloadAndTheUnpackedModel()
    {
        var packed = Gzip(Unpacked);
        var definition = GzipDefinition(packed, Unpacked);
        using var http = new HttpClient(new Handler(_ => throw new InvalidOperationException("No request expected.")));
        // Room for the download alone, not for the unpacked copy next to it.
        await using var manager = new LocalModelManager(directory, http, _ => packed.Length + 8 * 1024 * 1024, definition);
        await manager.StartAsync();
        Assert.Equal(ModelFailureReason.InsufficientDiskSpace, manager.Progress.FailureReason);
        Assert.Equal(packed.Length + Unpacked.Length, definition.RequiredBytes);
        Assert.Equal(Unpacked.Length, definition.DiskBytes);
    }

    [Fact]
    public void PinnedTelegramModelIsTheCompressedEnRuUkFile()
    {
        var model = LocalModelManager.TinyAsrModel;
        Assert.Equal(LocalModelVariant.TinyAsrEnRuUk, model.Variant);
        Assert.True(model.Gzip);
        Assert.Equal("https", model.DownloadUri.Scheme);
        Assert.Contains("/dkaraush/tinyasr/", model.DownloadUri.AbsolutePath, StringComparison.Ordinal);
        Assert.EndsWith("/models/en-ru-uk.tzf.gz", model.DownloadUri.AbsolutePath, StringComparison.Ordinal);
        Assert.Equal(64, model.Sha256.Length);
        Assert.Equal(64, model.InstalledSha256!.Length);
        Assert.Contains(model, LocalModelManager.Models);
        Assert.NotEqual(LocalModelManager.DefaultModel.FileName, model.FileName);
    }

    [Fact]
    public void WorkerCommandLineNamesEngineFilesLanguageAndThreads()
    {
        var spec = LocalWorkerSpec.TinyAsr(@"C:\rt", @"C:\m.tzf", @"C:\rt\silero_vad.onnx", "ru", 4);
        Assert.Equal("tinyasr.dll", spec.RuntimeLibrary);
        Assert.Equal(
            ["engine", "tinyasr", "runtime", @"C:\rt", "model", @"C:\m.tzf", "vad", @"C:\rt\silero_vad.onnx", "language", "ru", "threads", "4"],
            spec.Arguments().SelectMany(pair => new[] { pair.Name, pair.Value }));

        var gigaAm = LocalWorkerSpec.GigaAm(@"C:\rt", @"C:\m.gguf");
        Assert.Equal("transcribe.dll", gigaAm.RuntimeLibrary);
        Assert.Equal(["engine", "gigaam", "runtime", @"C:\rt", "model", @"C:\m.gguf"],
            gigaAm.Arguments().SelectMany(pair => new[] { pair.Name, pair.Value }));
    }

    [Fact]
    public void TelegramEngineNeedsItsOwnModel()
    {
        var settings = new AppSettings { Engine = TranscriptionEngine.Telegram };
        Assert.Equal(EngineReadiness.LocalModelNotInstalled, EngineStatus.Evaluate(settings, true, true, telegramModelInstalled: false));
        Assert.Equal(EngineReadiness.Ready, EngineStatus.Evaluate(settings, false, false, telegramModelInstalled: true));
        Assert.Equal("Готов · Telegram на этом компьютере", EngineStrings.Status(EngineReadiness.Ready, TranscriptionEngine.Telegram));
        // GigaAM keeps reading its own model only.
        Assert.Equal(EngineReadiness.LocalModelNotInstalled,
            EngineStatus.Evaluate(new AppSettings { Engine = TranscriptionEngine.Local }, false, true, telegramModelInstalled: true));
    }

    [Fact]
    public void TelegramChoiceSurvivesSaveAndLoad()
    {
        var store = new SettingsStore(Path.Combine(directory, "settings.json"));
        store.Save(new AppSettings { Engine = TranscriptionEngine.Telegram });
        Assert.Equal(TranscriptionEngine.Telegram, store.Load().Engine);
        Assert.Contains("\"Telegram\"", File.ReadAllText(store.FilePath), StringComparison.Ordinal);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
