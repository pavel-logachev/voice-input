using System.Windows;
using System.Windows.Threading;
using VoiceInput.App;
using VoiceInput.Windows.Audio;
using VoiceInput.Windows.Settings;
using VoiceInput.Windows.Transcription;

namespace VoiceInput.Windows.Tests;

public sealed class CustomCheckUiRegressionTests
{
    private static readonly string[] Fields = ["url", "model", "key"];
    [STAThread]
    private static void Main(string[] args)
    {
        Task.Run(() => args switch
        {
            ["key-card"] => RunOnStaAsync(KeyCardCore),
            ["tray"] => RunOnStaAsync(TrayCore, static () => new QuietApp()),
            _ => RunOnStaAsync(EditingCore),
        }).GetAwaiter().GetResult();
    }

    [Fact]
    public Task EditingAnyCustomInputInvalidatesPendingResultAndInvalidKeyIsShownUnderKey() => RunInOwnProcessAsync("custom");

    [Fact]
    public Task KeyCardNeverMixesOpenAiAndGemini() => RunInOwnProcessAsync("key-card");

    [Fact]
    public Task OpenSettingsWindowFollowsTheTray() => RunInOwnProcessAsync("tray");

    private static async Task RunInOwnProcessAsync(string scenario)
    {
        var data = Path.Combine(Path.GetTempPath(), "voiceinput-ui-" + Guid.NewGuid().ToString("N"));
        // A separate STA process gives WPF its actual resource entry assembly, not testhost.dll.
        var start = new System.Diagnostics.ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(typeof(CustomCheckUiRegressionTests).Assembly.Location);
        start.ArgumentList.Add(scenario);
        // The real application object writes settings: never into the profile of whoever runs the tests.
        start.Environment[AppDataPaths.DataDirectoryVariable] = data;
        try
        {
            using var process = System.Diagnostics.Process.Start(start)!;
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(0, process.ExitCode);
        }
        finally
        {
            if (Directory.Exists(data)) Directory.Delete(data, recursive: true);
        }
    }

    private static async Task RunOnStaAsync(Action scenario, Func<Application>? application = null)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                if (application is not null) application().ShutdownMode = ShutdownMode.OnExplicitShutdown;
                else if (Application.Current is null) _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown, Resources = new ResourceDictionary() };
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                scenario();
                completion.SetResult();
            }
            catch (Exception exception) { completion.SetException(exception); }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static void EditingCore()
    {
        foreach (var field in Fields)
        {
            var host = new Host();
            var window = new SettingsWindow(host);
            var check = window.RunCustomCheckAsync();
            if (field == "url") window.CustomUrlBox.Text = "http://localhost:8002/v1";
            if (field == "model") window.CustomModelBox.Text = "other-model";
            if (field == "key") window.CustomKeyBox.Password = "new-key";
            host.Server.Pending.SetResult(new(CustomProviderValidationStatus.ModelVerified));
            Pump(check);
            Assert.Equal(string.Empty, window.CustomCheckResult.Text);
            Assert.True(host.Server.CancelCalls > 0);
            window.Close();
        }
        var keyHost = new Host();
        var keyWindow = new SettingsWindow(keyHost);
        keyWindow.CustomKeyBox.Password = "bad\nkey";
        Pump(keyWindow.RunCustomCheckAsync());
        Assert.Equal("В ключе недопустимые символы, например перевод строки. Вставьте ключ одной строкой.", keyWindow.CustomKeyNote.Text);
        Assert.Equal(0, keyHost.Server.Calls);
        keyWindow.Close();
        foreach (var (typed, saveThrows, expected) in new[]
        {
            ("", false, "Не удалось прочитать защищенный API-ключ OpenAI."),
            ("sk-check-breaks", false, "Проверка не завершилась. Повторите попытку. Остался прежний ключ."),
            ("sk-good", true, "Не удалось сохранить ключ. Проверьте доступ к папке профиля."),
        })
        {
            var openAi = new SettingsWindow(new Host { InitialEngine = TranscriptionEngine.OpenAi, SaveThrows = saveThrows });
            openAi.KeyBox.Password = typed;
            Click(typed.Length > 0 ? openAi.SaveKeyButton : openAi.CheckKeyButton);
            Pump(Task.Delay(80));
            Assert.Equal(expected, openAi.KeyResult.Text);
            Assert.Equal(Visibility.Visible, openAi.KeyResult.Visibility);
            Assert.Equal(string.Empty, openAi.CustomCheckResult.Text);
            Assert.True(openAi.CheckKeyButton.IsEnabled);
            openAi.Close();
        }
        var shared = new SettingsWindow(new Host { InitialEngine = TranscriptionEngine.OpenAi, ApplyThrows = true });
        shared.AutostartBox.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        Pump(Task.Delay(80));
        Assert.Equal(Visibility.Visible, shared.Message.Visibility);
        Assert.Equal(string.Empty, shared.CustomCheckResult.Text);
        Assert.True(shared.IsEnabled);
        shared.Close();
        var local = new SettingsWindow(new Host { InitialEngine = TranscriptionEngine.Local, DeleteThrows = true });
        local.ConfirmDeleteButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        Pump(Task.Delay(80));
        Assert.Equal("Нет доступа к файлу модели на диске.", local.LocalState.Text);
        Assert.Equal(string.Empty, local.CustomCheckResult.Text);
        Assert.True(local.LocalActionButton.IsEnabled);
        local.Close();
    }

    private static void KeyCardCore()
    {
        var host = new Host { InitialEngine = TranscriptionEngine.OpenAi, Gemini = new Key() };
        var window = new SettingsWindow(host);
        Assert.Equal("API-ключ OpenAI", window.KeyCaption.Text);

        // A half-typed OpenAI key and its check result do not follow the card to Gemini.
        Assert.Contains("platform.openai.com", HintLink(new SettingsWindow(new Host { InitialEngine = TranscriptionEngine.OpenAi, OpenAiHasKey = false })), StringComparison.Ordinal);
        window.KeyBox.Password = "sk-typed-for-openai";
        Click(window.CheckKeyButton);
        window.GeminiRadio.IsChecked = true;
        Pump(Task.Delay(80));
        Assert.Equal(TranscriptionEngine.Gemini, host.Current.Engine);
        Assert.Equal(Visibility.Visible, window.KeyCard.Visibility);
        Assert.Equal("API-ключ Gemini", window.KeyCaption.Text);
        Assert.Equal(string.Empty, window.KeyBox.Password);
        Assert.Equal(string.Empty, window.KeyResult.Text);
        Assert.Equal("Ключ не задан", window.KeyChipText.Text);
        Assert.False(window.CheckKeyButton.IsEnabled);
        Assert.Equal("aistudio.google.com/apikey", HintLink(window));
        // The card already asks for the key: no startup error under it.
        Assert.Equal(Visibility.Collapsed, window.Message.Visibility);

        // A key Google refuses is not stored even when there is nothing to lose; it stays in the field to be corrected.
        host.Gemini.Answer = new(ApiKeyCheckStatus.Rejected, "refused");
        window.KeyBox.Password = "mistyped";
        Click(window.SaveKeyButton);
        Pump(Task.Delay(40));
        Assert.Empty(host.Gemini.Saved);
        Assert.Equal("refused", window.KeyResult.Text);
        Assert.Equal("mistyped", window.KeyBox.Password);
        Assert.True(window.SaveKeyButton.IsEnabled);
        host.Gemini.Answer = Key.Works;

        // Saving checks the key, stores it with Gemini and starts the engine again.
        var applied = host.Applied;
        window.KeyBox.Password = "typed-for-gemini";
        Click(window.SaveKeyButton);
        Pump(Task.Delay(80));
        Assert.Equal(["typed-for-gemini"], host.Gemini.Saved);
        Assert.Equal(applied + 1, host.Applied);
        Assert.Equal("Ключ сохранен", window.KeyChipText.Text);
        Assert.Equal(string.Empty, window.KeyBox.Password);
        Assert.Equal("gemini answer", window.KeyResult.Text);
        Assert.Equal(Visibility.Visible, window.KeyResult.Visibility);

        // One changed letter: the green answer about the old key goes away, and a refused or unchecked key does not replace it.
        window.KeyBox.Password = "typed-for-geminj";
        Assert.Equal(string.Empty, window.KeyResult.Text);
        Assert.Equal(Visibility.Collapsed, window.KeyResult.Visibility);
        foreach (var status in new[] { ApiKeyCheckStatus.Rejected, ApiKeyCheckStatus.Inconclusive })
        {
            host.Gemini.Answer = new(status, "not confirmed.");
            Click(window.SaveKeyButton);
            Pump(Task.Delay(40));
            Assert.Equal(["typed-for-gemini"], host.Gemini.Saved);
            Assert.Equal("not confirmed. Остался прежний ключ.", window.KeyResult.Text);
            Assert.Equal("typed-for-geminj", window.KeyBox.Password);
        }

        // Edited while the answer is on its way: the answer is about another key, so nothing is stored.
        host.Gemini.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Click(window.SaveKeyButton);
        Assert.False(window.SaveKeyButton.IsEnabled);
        window.KeyBox.Password = "typed-for-gemink";
        host.Gemini.Pending.SetResult(Key.Works);
        Pump(Task.Delay(40));
        Assert.Equal(["typed-for-gemini"], host.Gemini.Saved);
        Assert.Equal(string.Empty, window.KeyResult.Text);
        Assert.True(window.SaveKeyButton.IsEnabled);

        // A genuine key without a balance is what the user asked for: it is stored, and the card says what is missing.
        host.Gemini.Pending = null;
        host.Gemini.Answer = new(ApiKeyCheckStatus.Restricted, "no balance");
        Click(window.SaveKeyButton);
        Pump(Task.Delay(40));
        Assert.Equal(["typed-for-gemini", "typed-for-gemink"], host.Gemini.Saved);
        Assert.Equal("no balance", window.KeyResult.Text);
        host.Gemini.Answer = Key.Works;

        // An answer that arrives after the engine was changed is dropped, and the buttons still work.
        host.Gemini.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Click(window.CheckKeyButton);
        window.OpenAiRadio.IsChecked = true;
        host.Gemini.Pending.SetResult(new(ApiKeyCheckStatus.Rejected, "late gemini answer"));
        Pump(Task.Delay(80));
        Assert.Equal("API-ключ OpenAI", window.KeyCaption.Text);
        Assert.Equal(string.Empty, window.KeyResult.Text);
        Assert.True(window.CheckKeyButton.IsEnabled);

        // A trip to a local engine keeps the card's service; deleting removes Gemini's key only and says when it failed.
        window.LocalRadio.IsChecked = true;
        window.GeminiRadio.IsChecked = true;
        Pump(Task.Delay(40));
        host.Gemini.DeleteFails = true;
        Click(window.DeleteKeyButton);
        Assert.Equal(VoiceInputStrings.Get("key.delete.failed"), window.KeyResult.Text);
        host.Gemini.DeleteFails = false;
        Click(window.DeleteKeyButton);
        Assert.Equal("Ключ удален.", window.KeyResult.Text);
        Assert.False(host.Gemini.HasKey);
        Assert.True(host.OpenAiKey.HasKey);
        Assert.False(window.DeleteKeyButton.IsEnabled);
        window.Close();

        // A missing key silences only the startup error, never a real failure to apply a setting.
        var failing = new SettingsWindow(new Host { InitialEngine = TranscriptionEngine.Gemini, ApplyThrows = true });
        failing.AutostartBox.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Pump(Task.Delay(80));
        Assert.Equal(Visibility.Visible, failing.Message.Visibility);
        // The key itself was saved: the card must not claim the opposite when only the restart failed.
        failing.KeyBox.Password = "typed-for-gemini";
        Click(failing.SaveKeyButton);
        Pump(Task.Delay(80));
        Assert.Equal("Ключ сохранен", failing.KeyChipText.Text);
        Assert.Equal("gemini answer", failing.KeyResult.Text);
        Assert.Equal(EngineCopy.Text("settings.error.applyFailed"), failing.Message.Text);
        Assert.Equal(Visibility.Visible, failing.Message.Visibility);
        failing.Close();

        // A profile that already uses Gemini opens with its card.
        var saved = new SettingsWindow(new Host { InitialEngine = TranscriptionEngine.Gemini, Gemini = new Key { HasKey = true } });
        Assert.True(saved.GeminiRadio.IsChecked);
        Assert.Equal("API-ключ Gemini", saved.KeyCaption.Text);
        saved.Close();
    }

    // The real application object behind the real window; only its startup (hotkeys, tray icon, single instance) is left out.
    private static void TrayCore()
    {
        var app = (QuietApp)Application.Current;
        ISettingsHost host = app;
        Pump(app.ApplyFromTrayAsync(host.Current with { Engine = TranscriptionEngine.Local }));
        var window = new SettingsWindow(host);
        SetField(app, "settingsWindow", window);
        Assert.True(window.LocalRadio.IsChecked);

        Pump(app.ApplyFromTrayAsync(host.Current with { Engine = TranscriptionEngine.Gemini }));

        Assert.True(window.GeminiRadio.IsChecked);
        Assert.False(window.LocalRadio.IsChecked);
        Assert.Equal(Visibility.Visible, window.GeminiDescription.Visibility);
        Assert.Equal(Visibility.Visible, window.KeyCard.Visibility);
        Assert.Equal("API-ключ Gemini", window.KeyCaption.Text);
        Assert.Equal(Visibility.Collapsed, window.LocalPanel.Visibility);

        Pump(app.ApplyFromTrayAsync(host.Current with { MicrophoneId = "tray-microphone" }));
        Assert.Equal("tray-microphone", ((System.Windows.Controls.ComboBoxItem)window.MicrophoneBox.SelectedItem).Tag);

        // The first line of the menu does not promise "Готов" after Google refused a dictation; a lost connection changes nothing.
        using var menu = new TrayMenu(localEngineAvailable: true, scaleOverride: 1);
        SetField(app, "trayMenu", menu);
        Assert.Null(host.GeminiKey.Save(new string('k', 40)));
        app.NoteDictationResult(TranscriptionErrorCode.PaymentRequired);
        Assert.Equal("Gemini · закончился баланс", menu.Strip.Items[0].Text);
        app.NoteDictationResult(TranscriptionErrorCode.Network);
        Assert.Equal("Gemini · закончился баланс", menu.Strip.Items[0].Text);
        app.NoteDictationResult(null);
        Assert.Equal("Готов · Gemini", menu.Strip.Items[0].Text);
        SetField(app, "trayMenu", null);
        window.Close();
    }

    private static void SetField(VoiceInput.App.App app, string name, object? value) =>
        typeof(VoiceInput.App.App).GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(app, value);

    private sealed class QuietApp : VoiceInput.App.App
    {
        protected override void OnStartup(StartupEventArgs e) { }
    }

    private static string HintLink(SettingsWindow window) =>
        ((System.Windows.Documents.Run)window.KeyState.Inlines.OfType<System.Windows.Documents.Hyperlink>().Single().Inlines.FirstInline).Text;

    private static void Click(System.Windows.Controls.Button button) =>
        button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));

    private static void Pump(Task task)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(5) };
        timer.Tick += (_, _) => { if (task.IsCompleted) frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
        timer.Stop();
        task.GetAwaiter().GetResult();
    }
    private sealed class Host : ISettingsHost
    {
        private AppSettings current = new() { Engine = TranscriptionEngine.CustomOpenAiCompatible, CustomBaseUrl = "http://localhost:8001/v1", CustomModel = "model-a" };
        public TranscriptionEngine InitialEngine { init => current = current with { Engine = value }; }
        public AppSettings Current => current;
        public bool DeleteThrows { init => model.DeleteThrows = value; }
        public Key Gemini { get; init; } = new();
        public IApiKeyHost GeminiKey => Gemini;
        private readonly OpenAi openAi = new();
        public IApiKeyHost OpenAiKey => openAi;
        public int Applied { get; private set; }
        public bool LocalEngineAvailable => true;
        public string Version => "test";
        public IReadOnlyList<MicrophoneChoice> Microphones => [];
        private readonly Model model = new();
        public ILocalModelHost LocalModel => model;
        public Server Server { get; } = new();
        public ICustomServerHost CustomServer => Server;
        public bool ApplyThrows { get; init; }
        public Task<string?> ApplyAsync(AppSettings next) { if (ApplyThrows) throw new IOException("settings unavailable"); current = next; Applied++; return Task.FromResult<string?>(null); }
        public bool SaveThrows { init => openAi.SaveThrows = value; }
        public bool OpenAiHasKey { init => openAi.HasKey = value; }
    }
    private sealed class OpenAi : IApiKeyHost
    {
        public bool HasKey { get; set; } = true;
        public bool SaveThrows { get; set; }
        public string? Save(string apiKey, ApiKeyCheckResult? check) => SaveThrows ? throw new IOException("disk unavailable") : null;
        public void Delete() { }
        public async Task<ApiKeyCheckResult> CheckAsync(string? candidate)
        {
            await Task.Delay(10);
            return candidate == "sk-good" ? new(ApiKeyCheckStatus.Accepted, "ok") : throw new FormatException("invalid header");
        }
    }
    private sealed class Key : IApiKeyHost
    {
        public static readonly ApiKeyCheckResult Works = new(ApiKeyCheckStatus.Accepted, "gemini answer");
        public bool HasKey { get; set; }
        public ApiKeyCheckResult Answer { get; set; } = Works;
        public List<string> Saved { get; } = [];
        public bool DeleteFails { get; set; }
        public TaskCompletionSource<ApiKeyCheckResult>? Pending { get; set; }
        public string? Save(string apiKey, ApiKeyCheckResult? check) { Saved.Add(apiKey); HasKey = true; return null; }
        public void Delete() => HasKey = DeleteFails;
        public Task<ApiKeyCheckResult> CheckAsync(string? candidate) => Pending?.Task ?? Task.FromResult(Answer);
    }
    private sealed class Model : ILocalModelHost
    {
        public LocalModelProgress Progress => new(LocalModelState.NotInstalled);
        public long ModelSizeBytes => 1;
        public event EventHandler<LocalModelProgress>? ProgressChanged { add { } remove { } }
        public void Start() { }
        public void Pause() { }
        public bool DeleteThrows { get; set; }
        public async Task<ModelDeleteResult> DeleteAsync() { await Task.Delay(10); if (DeleteThrows) throw new IOException("file locked"); return ModelDeleteResult.Deleted; }
    }
    private sealed class Server : ICustomServerHost
    {
        public TaskCompletionSource<CustomProviderValidationResult> Pending { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls { get; private set; }
        public int CancelCalls { get; private set; }
        public void CancelCheck() => CancelCalls++;
        public CustomKeyState KeyState => CustomKeyState.None;
        public string? SaveKey(string apiKey) => null;
        public void DeleteKey() { }
        public Task<CustomProviderValidationResult> CheckAsync(string baseUrl, string model, string? typedKey) { Calls++; return Pending.Task; }
    }
}
