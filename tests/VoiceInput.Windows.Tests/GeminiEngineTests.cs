using VoiceInput.App;
using VoiceInput.Windows.Settings;
using VoiceInput.Windows.Transcription;

namespace VoiceInput.Windows.Tests.Transcription;

/// <summary>Gemini as an engine of the application: status, settings file, factory, tray and texts.</summary>
public sealed class GeminiEngineTests : IDisposable
{
    private static readonly AppSettings Gemini = new() { Engine = TranscriptionEngine.Gemini };

    private readonly string directory = Path.Combine(Path.GetTempPath(), "voiceinput-gemini-engine-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void StatusDependsOnTheGeminiKeyOnly()
    {
        var missing = EngineStatus.Evaluate(Gemini, localModelInstalled: true, openAiHasKey: true, telegramModelInstalled: true);
        var ready = EngineStatus.Evaluate(Gemini, localModelInstalled: false, openAiHasKey: false, geminiHasKey: true);

        Assert.Equal(EngineReadiness.GeminiKeyMissing, missing);
        Assert.Equal("Gemini · нужен API-ключ", EngineStrings.Status(missing, TranscriptionEngine.Gemini));
        Assert.Equal(EngineReadiness.Ready, ready);
        Assert.Equal("Готов · Gemini", EngineStrings.Status(ready, TranscriptionEngine.Gemini));
        Assert.Equal(EngineReadiness.OpenAiKeyMissing,
            EngineStatus.Evaluate(new AppSettings { Engine = TranscriptionEngine.OpenAi }, true, openAiHasKey: false, geminiHasKey: true));
    }

    [Theory]
    [InlineData(TranscriptionErrorCode.Unauthorized, "Gemini · Google отклонил ключ")]
    [InlineData(TranscriptionErrorCode.PaymentRequired, "Gemini · закончился баланс")]
    [InlineData(TranscriptionErrorCode.AccessDenied, "Gemini · нет доступа")]
    [InlineData(TranscriptionErrorCode.RegionUnavailable, "Gemini · нет доступа")]
    [InlineData(TranscriptionErrorCode.ModelUnavailable, "Gemini · нет доступа")]
    public void StatusDoesNotPromiseReadinessAfterARefusal(TranscriptionErrorCode code, string expected)
    {
        Assert.True(EngineStatus.IsRefusal(code));
        var refused = EngineStatus.Evaluate(Gemini, false, false, geminiHasKey: true, geminiRefusal: code);
        Assert.Equal(expected, EngineStrings.Status(refused, TranscriptionEngine.Gemini));

        // Google's refusal says nothing about the other engines, and without a key the key comes first.
        Assert.Equal(EngineReadiness.Ready, EngineStatus.Evaluate(new AppSettings { Engine = TranscriptionEngine.OpenAi }, false, true, geminiRefusal: code));
        Assert.Equal(EngineReadiness.GeminiKeyMissing, EngineStatus.Evaluate(Gemini, false, false, geminiRefusal: code));
    }

    [Theory]
    [InlineData(TranscriptionErrorCode.Network)]
    [InlineData(TranscriptionErrorCode.Timeout)]
    [InlineData(TranscriptionErrorCode.RateLimited)]
    [InlineData(TranscriptionErrorCode.ServiceUnavailable)]
    public void PassingTroubleIsNotARefusal(TranscriptionErrorCode code) => Assert.False(EngineStatus.IsRefusal(code));

    [Fact]
    public async Task KeyHostRemembersWhatGoogleSaidAboutTheSavedKeyOnly()
    {
        var answer = new ApiKeyCheckResult(ApiKeyCheckStatus.Rejected, "no", TranscriptionErrorCode.Unauthorized);
        var changes = 0;
        var host = new ApiKeyHost(new DpapiGeminiApiKeyProvider(Path.Combine(directory, "gemini.dpapi")),
            (_, _) => Task.FromResult(answer), _ => { }, CancellationToken.None, () => changes++);
        Assert.Null(host.Save(GeminiAnswers.ApiKey));

        // A typed key is not the one dictation uses.
        await host.CheckAsync("typed");
        Assert.Null(host.Refusal);
        Assert.Equal(0, changes);

        await host.CheckAsync(null);
        Assert.Equal(TranscriptionErrorCode.Unauthorized, host.Refusal);
        answer = new ApiKeyCheckResult(ApiKeyCheckStatus.Inconclusive, "offline");
        await host.CheckAsync(null);
        Assert.Equal(TranscriptionErrorCode.Unauthorized, host.Refusal);
        answer = new ApiKeyCheckResult(ApiKeyCheckStatus.Accepted, "ok");
        await host.CheckAsync(null);
        Assert.Null(host.Refusal);

        // A genuine key without a balance is stored together with what is wrong with it; another key starts clean.
        Assert.Null(host.Save(GeminiAnswers.ApiKey, new ApiKeyCheckResult(ApiKeyCheckStatus.Restricted, "pay", TranscriptionErrorCode.PaymentRequired)));
        Assert.Equal(TranscriptionErrorCode.PaymentRequired, host.Refusal);
        host.Delete();
        Assert.Null(host.Refusal);
        Assert.Equal(4, changes);
    }

    [Fact]
    public void ChoiceIsStoredByNameWithoutTheKey()
    {
        var store = new SettingsStore(Path.Combine(directory, "settings.json"));

        store.Save(Gemini with { Language = "ru" });

        Assert.Equal(TranscriptionEngine.Gemini, store.Load().Engine);
        var file = File.ReadAllText(store.FilePath);
        Assert.Contains("\"Gemini\"", file, StringComparison.Ordinal);
        Assert.DoesNotContain("ApiKey", file, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FactoryNeedsTheGeminiKeyAndNotTheOpenAiOne()
    {
        var key = new DpapiGeminiApiKeyProvider(Path.Combine(directory, "gemini.dpapi"));
        var factory = new TranscriptionEngineFactory(
            new DpapiOpenAiApiKeyProvider(Path.Combine(directory, "openai.dpapi")), Path.Combine(directory, "worker.exe"), key);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => factory.CreateAsync(Gemini, null, CancellationToken.None));
        Assert.Contains("API-ключ Gemini не настроен", error.Message, StringComparison.Ordinal);

        key.Save(GeminiAnswers.ApiKey);
        await using var engine = await factory.CreateAsync(Gemini, null, CancellationToken.None);
        Assert.IsType<GeminiTranscriber>(engine.Transcriber);
    }

    [Fact]
    public void TrayOffersGeminiNextToOpenAi()
    {
        using var menu = new TrayMenu(localEngineAvailable: true, scaleOverride: 1);

        Assert.Equal("Gemini, через интернет", menu.Gemini.Text);
        Assert.Equal(menu.Engine.DropDownItems.IndexOf(menu.OpenAi) + 1, menu.Engine.DropDownItems.IndexOf(menu.Gemini));
    }

    [Theory]
    [InlineData(TranscriptionErrorCode.Unauthorized)]
    [InlineData(TranscriptionErrorCode.PaymentRequired)]
    [InlineData(TranscriptionErrorCode.AccessDenied)]
    [InlineData(TranscriptionErrorCode.RegionUnavailable)]
    [InlineData(TranscriptionErrorCode.ModelUnavailable)]
    [InlineData(TranscriptionErrorCode.RateLimited)]
    [InlineData(TranscriptionErrorCode.InvalidRequest)]
    [InlineData(TranscriptionErrorCode.ServiceUnavailable)]
    [InlineData(TranscriptionErrorCode.Network)]
    [InlineData(TranscriptionErrorCode.Timeout)]
    [InlineData(TranscriptionErrorCode.RecordingTooLong)]
    [InlineData(TranscriptionErrorCode.Incomplete)]
    [InlineData(TranscriptionErrorCode.InvalidResponse)]
    public void EveryFailureNamesTheServiceInTheOverlay(TranscriptionErrorCode code) =>
        Assert.Contains("emini", VoiceInputStrings.GeminiError(code), StringComparison.Ordinal);

    [Fact]
    public async Task KeyHostKeepsTheServicesApartAndTranslatesFailures()
    {
        var store = new DpapiGeminiApiKeyProvider(Path.Combine(directory, "gemini.dpapi"));
        var asked = new List<string>();
        var log = new List<string>();
        var host = new ApiKeyHost(store, (key, _) =>
        {
            asked.Add(key);
            return Task.FromResult(new ApiKeyCheckResult(ApiKeyCheckStatus.Accepted, "ok"));
        }, log.Add, CancellationToken.None);

        Assert.Equal(ApiKeyCheckStatus.Rejected, (await host.CheckAsync(null)).Status);
        Assert.Equal(VoiceInputStrings.Get("gemini.key.error.notAKey"), host.Save("short"));
        Assert.Empty(asked);

        Assert.Null(host.Save(GeminiAnswers.ApiKey));
        await host.CheckAsync(null);
        await host.CheckAsync(" typed ");
        Assert.Equal([GeminiAnswers.ApiKey, "typed"], asked);

        // A key file that cannot be removed right now: the key stays and the reason goes to the log, without the key.
        using (File.Open(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            host.Delete();
            Assert.Equal(VoiceInputStrings.Get("openai.key.error.saveFailed"), host.Save(GeminiAnswers.ApiKey));
        }

        Assert.True(host.HasKey);
        Assert.Equal(2, log.Count);
        Assert.All(log, line => Assert.DoesNotContain(GeminiAnswers.ApiKey, line, StringComparison.Ordinal));
        host.Delete();
        Assert.False(host.HasKey);
    }
}
