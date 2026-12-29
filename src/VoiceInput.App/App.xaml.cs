using System.Drawing;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using VoiceInput.Core.Activation;
using VoiceInput.Core.Audio;
using VoiceInput.Windows.Audio;
using VoiceInput.Windows.Hotkeys;
using VoiceInput.Windows.Input;
using VoiceInput.Windows.Lifecycle;
using VoiceInput.Windows.Settings;
using VoiceInput.Windows.Targeting;
using VoiceInput.Windows.Transcription;
using Forms = System.Windows.Forms;

namespace VoiceInput.App;

public partial class App : System.Windows.Application, IDisposable, ISettingsHost
{
    public App() => CrashLog.Register(this);

    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim engineGate = new(1, 1);
    private readonly SettingsStore settingsStore = new();
    private readonly DpapiOpenAiApiKeyProvider apiKeyProvider = new();
    private readonly DpapiGeminiApiKeyProvider geminiKeyProvider = new();
    private readonly ToggleDebouncePolicy toggleDebounce = new(static () => System.Diagnostics.Stopwatch.GetElapsedTime(0));
    private readonly string? diagnosticLogPath = Environment.GetEnvironmentVariable("VOICE_INPUT_DIAGNOSTIC_LOG");

    private AppSettings settings = new();
    private TranscriptionEngineFactory? engineFactory;
    private AutostartRegistration? autostart;
    private TranscriptionEngineHandle? engine;
    private SettingsWindow? settingsWindow;
    private MainWindow? overlay;
    private SingleInstanceLease? singleInstance;
    private GlobalHotkeyRegistration? hotkey;
    private Forms.NotifyIcon? trayIcon;
    private TrayMenu? trayMenu;
    private Icon? applicationIcon;
    private DictationWorkflow? workflow;
    private IAudioRecorder? recorder;
    private IRecordingLevelSource? recordingLevelSource;
    private ManualReleaseGate? toggleReleaseGate;
    private CancellationTokenSource? transientOverlayCts;
    private string? initializationError;
    private int sessionRunning;
    private EngineSettingsServices? engineSettings;
    private ApiKeyHost? openAiKey;
    private ApiKeyHost? geminiKey;
    private bool disposed;

    AppSettings ISettingsHost.Current => settings;

    IApiKeyHost ISettingsHost.OpenAiKey => openAiKey ??= new ApiKeyHost(apiKeyProvider, CheckOpenAiKeyAsync, Log, lifetime.Token);

    IApiKeyHost ISettingsHost.GeminiKey => GeminiKey;

    private ApiKeyHost GeminiKey => geminiKey ??= new ApiKeyHost(geminiKeyProvider, CheckGeminiKeyAsync, Log, lifetime.Token, UpdateEngineReadiness);

    bool ISettingsHost.LocalEngineAvailable => engineFactory?.IsLocalEngineAvailable == true;

    string ISettingsHost.Version => ApplicationVersion;

    IReadOnlyList<MicrophoneChoice> ISettingsHost.Microphones => AudioDeviceCatalog.ListMicrophones();

    ILocalModelHost ISettingsHost.LocalModel => EngineSettings;

    bool ISettingsHost.TelegramEngineAvailable => engineFactory?.IsTelegramEngineAvailable == true;

    ILocalModelHost ISettingsHost.TelegramModel => EngineSettings.TelegramModel;

    ICustomServerHost ISettingsHost.CustomServer => EngineSettings;

    string? ISettingsHost.HotkeyWarning => hotkey?.GetConflictMessage();

    // Lives as long as the application, so a model download goes on after the settings window is closed.
    private EngineSettingsServices EngineSettings => engineSettings ??= new EngineSettingsServices();

    // The services are only asked when the user saves or checks a key; a client per question is enough.
    private async Task<ApiKeyCheckResult> CheckOpenAiKeyAsync(string key, CancellationToken cancellationToken)
    {
        using var http = new HttpClient();
        return await OpenAiKeyCheck.CheckAsync(http, key, cancellationToken);
    }

    private async Task<ApiKeyCheckResult> CheckGeminiKeyAsync(string key, CancellationToken cancellationToken)
    {
        using var http = GeminiKeyCheck.CreateHttpClient();
        return await GeminiKeyCheck.CheckAsync(http, key, cancellationToken);
    }

    private static string ApplicationVersion
    {
        get
        {
            var informational = typeof(App).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0";
            var plus = informational.IndexOf('+', StringComparison.Ordinal);
            return plus > 0 ? informational[..plus] : informational;
        }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // VOICE_INPUT_INSTANCE_NAME lets a test run start next to an already running copy.
        singleInstance = new SingleInstanceLease(
            Environment.GetEnvironmentVariable("VOICE_INPUT_INSTANCE_NAME") ?? "Local\\VoiceInput.App");
        if (!singleInstance.IsPrimary)
        {
            singleInstance.Dispose();
            singleInstance = null;
            Shutdown();
            return;
        }

        var executable = Environment.ProcessPath ?? string.Empty;
        autostart = new AutostartRegistration(new RegistryAutostartStore(), executable);
        engineFactory = new TranscriptionEngineFactory(apiKeyProvider, TranscriptionEngineFactory.DefaultWorkerExecutablePath, geminiKeyProvider);
        var firstRun = !File.Exists(settingsStore.FilePath);
        settings = settingsStore.Load() with { StartWithWindows = autostart.IsEnabled };
        if (settings.Engine == TranscriptionEngine.Local && !engineFactory.IsLocalEngineAvailable)
        {
            // A settings file from a build that had the local worker: fall back to the engine this install ships.
            settings = settings with { Engine = TranscriptionEngine.OpenAi };
        }

        if (settings.Engine == TranscriptionEngine.Telegram && !engineFactory.IsTelegramEngineAvailable)
        {
            settings = settings with { Engine = TranscriptionEngine.OpenAi };
        }


        overlay = new MainWindow();
        hotkey = new GlobalHotkeyRegistration(() => workflow?.CanCancel == true, settings.InterceptDictationKey);
        hotkey.Activated += OnHotkeyActivated;
        hotkey.ToggleActivated += OnToggleHotkeyActivated;
        hotkey.CancellationRequested += OnCancellationRequested;

        trayIcon = BuildTrayIcon();
        trayMenu?.SetDictationKeyEnabled(settings.InterceptDictationKey);
        trayIcon.Visible = true;
        ShowHotkeyConflictWarning();
        _ = StartAsync(firstRun, lifetime.Token);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Dispose();
        base.OnExit(e);
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        CancelTransientOverlay();
        workflow?.CancelActive();
        lifetime.Cancel();

        if (hotkey is not null)
        {
            hotkey.Activated -= OnHotkeyActivated;
            hotkey.ToggleActivated -= OnToggleHotkeyActivated;
            hotkey.CancellationRequested -= OnCancellationRequested;
            hotkey.Dispose();
            hotkey = null;
        }

        if (recordingLevelSource is not null)
        {
            recordingLevelSource.RecordingLevelChanged -= OnRecordingLevelChanged;
            recordingLevelSource = null;
        }

        (recorder as IDisposable)?.Dispose();
        recorder = null;

        if (engine is not null)
        {
            var closing = engine;
            engine = null;
            // OnExit is synchronous; never wait on a UI-captured continuation or an unresponsive worker.
            try { BoundedShutdown.DisposeAsync(closing, TimeSpan.FromSeconds(4), closing.ForceStop).GetAwaiter().GetResult(); }
            catch (Exception exception) { Log($"shutdown-engine-error: {exception.GetType().Name}"); }
        }

        settingsWindow?.Close();
        settingsWindow = null;
        if (engineSettings is not null)
        {
            var services = engineSettings;
            engineSettings = null;
            try { BoundedShutdown.DisposeAsync(services, TimeSpan.FromSeconds(2)).GetAwaiter().GetResult(); }
            catch (Exception exception) { Log($"shutdown-settings-error: {exception.GetType().Name}"); }
        }

        if (trayIcon is not null)
        {
            trayIcon.Visible = false;
            trayIcon.ContextMenuStrip = null;
            trayIcon.Dispose();
            trayIcon = null;
        }

        trayMenu?.Dispose();
        trayMenu = null;
        applicationIcon?.Dispose();
        applicationIcon = null;
        overlay?.CloseForShutdown();
        overlay = null;
        singleInstance?.Dispose();
        singleInstance = null;
        engineGate.Dispose();
        lifetime.Dispose();
        GC.SuppressFinalize(this);
    }

    async Task<string?> ISettingsHost.ApplyAsync(AppSettings next)
    {
        if (sessionRunning != 0)
        {
            return "Идет диктовка. Подождите ее завершения.";
        }

        var engineChanged = next.Engine != settings.Engine || engine is null
            || next.CustomBaseUrl != settings.CustomBaseUrl || next.CustomModel != settings.CustomModel
            || next.LocalModel != settings.LocalModel;
        var languageChanged = next.Language != settings.Language;
        if (next.StartWithWindows != settings.StartWithWindows)
        {
            try
            {
                autostart?.Set(next.StartWithWindows);
            }
            catch (Exception exception) when (exception is InvalidOperationException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                return exception.Message;
            }
        }

        var dictationKeyChanged = next.InterceptDictationKey != settings.InterceptDictationKey;
        settings = next;
        if (dictationKeyChanged)
        {
            hotkey?.SetDictationKeyInterception(next.InterceptDictationKey);
            trayMenu?.SetDictationKeyEnabled(next.InterceptDictationKey);
        }

        try
        {
            settingsStore.Save(next);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log($"settings-save-error: {exception.GetType().Name}");
        }

        UpdateEngineChecks();
        if (!engineChanged && !languageChanged && initializationError is null)
        {
            return null;
        }

        await ReinitializeEngineAsync(lifetime.Token);
        return initializationError;
    }

    private async Task StartAsync(bool firstRun, CancellationToken cancellationToken)
    {
        UpdateEngineChecks();
        await ReinitializeEngineAsync(cancellationToken);
        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        // A new install has no key and the default engine needs one: say so instead of failing silently.
        if (firstRun && settings.Engine == TranscriptionEngine.OpenAi && !apiKeyProvider.HasKey)
        {
            ShowSettings();
        }
    }

    private async Task ReinitializeEngineAsync(CancellationToken cancellationToken)
    {
        if (engineFactory is null || overlay is null)
        {
            return;
        }

        await engineGate.WaitAsync(cancellationToken).ConfigureAwait(true);
        TranscriptionEngineHandle? pending = null;
        try
        {
            initializationError = null;
            workflow = null;
            UpdateStatus("Запускаю распознавание…");

            var progress = new Progress<string>(status =>
            {
                Log($"startup-progress: {status}");
                UpdateStatus(status);
            });
            pending = await engineFactory.CreateAsync(settings, progress, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            recorder ??= CreateRecorder();
            var textInserter = Environment.GetEnvironmentVariable("VOICE_INPUT_E2E_FORCE_CLIPBOARD") == "1"
                ? (ITextInserter)new WindowsClipboardTextInserter()
                : new WindowsTextInserter();
            workflow = new DictationWorkflow(
                new ForegroundTargetCapture(),
                new UiActivationOverlay(Dispatcher, overlay),
                new ModifierReleaseGate(),
                new UiTextInserter(Dispatcher, textInserter),
                new SystemAsyncDelay(),
                recorder,
                pending.Transcriber);

            var replaced = engine;
            engine = pending;
            pending = null;
            if (replaced is not null)
            {
                await replaced.DisposeAsync();
            }

            Log("dictation-ready");
            UpdateEngineReadiness();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Log($"initialization-error: {exception.GetType().Name}: {exception.Message}");
            initializationError = exception.Message;
            var geminiKeyMissing = settings.Engine == TranscriptionEngine.Gemini && !geminiKeyProvider.HasKey;
            if (settings.Engine == TranscriptionEngine.CustomOpenAiCompatible || geminiKeyMissing) UpdateEngineReadiness();
            else UpdateStatus("Нужна настройка", TrayStatus.Attention);
            // Gemini just chosen in the open settings window: its card already asks for the key.
            if (!(geminiKeyMissing && settingsWindow is { IsVisible: true }))
            {
                trayIcon?.ShowBalloonTip(
                    8_000,
                    "Voice Input — не удалось запустить распознавание",
                    exception.Message.Length <= 240 ? exception.Message : exception.Message[..240],
                    Forms.ToolTipIcon.Warning);
            }
        }
        finally
        {
            if (pending is not null)
            {
                await pending.DisposeAsync();
            }

            if (!disposed)
            {
                engineGate.Release();
            }
        }
    }

    private IAudioRecorder CreateRecorder()
    {
        var fixturePath = Environment.GetEnvironmentVariable("VOICE_INPUT_PCM_FIXTURE");
        // The factory reads the setting at every recording, so a new microphone applies from the next dictation.
        IAudioRecorder created = string.IsNullOrWhiteSpace(fixturePath)
            ? new WasapiPushToTalkRecorder(() => settings.MicrophoneId)
            : new PcmFixtureAudioRecorder(fixturePath);
        if (created is IRecordingLevelSource levelSource)
        {
            recordingLevelSource = levelSource;
            recordingLevelSource.RecordingLevelChanged += OnRecordingLevelChanged;
        }

        return created;
    }

    private Forms.NotifyIcon BuildTrayIcon()
    {
        var menu = new TrayMenu(engineFactory?.IsLocalEngineAvailable == true,
            telegramEngineAvailable: engineFactory?.IsTelegramEngineAvailable == true);
        trayMenu = menu;
        menu.Strip.Opening += (_, _) => UpdateEngineReadiness();
        menu.OpenAi.Click += async (_, _) => await SwitchEngineAsync(TranscriptionEngine.OpenAi);
        menu.Gemini.Click += async (_, _) => await SwitchEngineAsync(TranscriptionEngine.Gemini);
        menu.Local.Click += async (_, _) => await SwitchEngineAsync(TranscriptionEngine.Local);
        menu.Telegram.Click += async (_, _) => await SwitchEngineAsync(TranscriptionEngine.Telegram);
        menu.Custom.Click += async (_, _) => await SwitchEngineAsync(TranscriptionEngine.CustomOpenAiCompatible);
        // Built when the submenu opens, so a microphone plugged in a minute ago is already there.
        menu.Microphone.DropDownOpening += (_, _) => menu.FillMicrophones(
            AudioDeviceCatalog.ListMicrophones(),
            settings.MicrophoneId,
            async id => await ApplyFromTrayAsync(settings with { MicrophoneId = id }));
        menu.Settings.Click += (_, _) => ShowSettings();
        menu.Exit.Click += (_, _) => Shutdown();

        applicationIcon = LoadApplicationIcon();
        var icon = new Forms.NotifyIcon
        {
            Text = "Voice Input — запуск",
            Icon = applicationIcon,
            ContextMenuStrip = menu.Strip,
        };
        icon.DoubleClick += (_, _) => ShowSettings();
        return icon;
    }

    // The tray changes the same settings as the settings window. An open window shows the change at once:
    // otherwise it would go on promising a local engine while the sound already goes to a cloud one.
    internal async Task ApplyFromTrayAsync(AppSettings next)
    {
        var applying = ((ISettingsHost)this).ApplyAsync(next);
        settingsWindow?.Reload();
        var error = await applying;
        settingsWindow?.ShowApplyError(next, error);
        if (error is not null)
        {
            await ShowTransientErrorAsync(error);
        }
    }

    private void UpdateEngineChecks()
    {
        if (trayMenu is not null)
        {
            trayMenu.OpenAi.Checked = settings.Engine == TranscriptionEngine.OpenAi;
            trayMenu.Gemini.Checked = settings.Engine == TranscriptionEngine.Gemini;
            trayMenu.Local.Checked = settings.Engine == TranscriptionEngine.Local;
            trayMenu.Telegram.Checked = settings.Engine == TranscriptionEngine.Telegram;
            trayMenu.Custom.Checked = settings.Engine == TranscriptionEngine.CustomOpenAiCompatible;
        }
    }

    private async Task SwitchEngineAsync(TranscriptionEngine target)
    {
        if (target == settings.Engine && engine is not null)
        {
            return;
        }

        await ApplyFromTrayAsync(settings with { Engine = target });
    }

    private void ShowSettings()
    {
        if (disposed)
        {
            return;
        }

        if (settingsWindow is { IsVisible: true })
        {
            settingsWindow.Activate();
            return;
        }

        settingsWindow = new SettingsWindow(this);
        settingsWindow.Closed += (_, _) => settingsWindow = null;
        settingsWindow.Show();
        settingsWindow.Activate();
    }

    private static Icon LoadApplicationIcon()
    {
        var processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath))
        {
            var associatedIcon = Icon.ExtractAssociatedIcon(processPath);
            if (associatedIcon is not null)
            {
                return associatedIcon;
            }
        }

        var resource = GetResourceStream(new Uri("pack://application:,,,/VoiceInput.ico", UriKind.Absolute))
            ?? throw new InvalidOperationException("Embedded Voice Input icon is unavailable.");
        using var stream = resource.Stream;
        using var resourceIcon = new Icon(stream);
        return (Icon)resourceIcon.Clone();
    }

    private async void OnHotkeyActivated(object? sender, EventArgs e)
    {
        await RunDictationAsync();
    }

    private async void OnToggleHotkeyActivated(object? sender, EventArgs e)
    {
        var activeGate = Volatile.Read(ref toggleReleaseGate);
        if (activeGate is not null)
        {
            if (!toggleDebounce.CanStop())
            {
                Log("toggle-hotkey-debounced");
                return;
            }

            if (activeGate.Release())
            {
                Log("toggle-hotkey-stop");
            }

            return;
        }

        var sessionGate = new ManualReleaseGate();
        activeGate = Interlocked.CompareExchange(ref toggleReleaseGate, sessionGate, null);
        if (activeGate is not null)
        {
            if (toggleDebounce.CanStop())
            {
                activeGate.Release();
            }

            return;
        }

        toggleDebounce.MarkStarted();
        Log("toggle-hotkey-start");
        try
        {
            await RunDictationAsync(sessionGate);
        }
        finally
        {
            toggleDebounce.Reset();
            Interlocked.CompareExchange(ref toggleReleaseGate, null, sessionGate);
        }
    }

    private async Task RunDictationAsync(IModifierReleaseGate? sessionReleaseGate = null)
    {
        var current = workflow;
        Log($"hotkey workflow-ready={current is not null}");
        if (overlay is null)
        {
            return;
        }

        if (current is null)
        {
            if (initializationError is not null)
            {
                ShowTransientError(initializationError);
            }
            else
            {
                ShowTransientStatus("Voice Input запускается", "Повторите через несколько секунд");
            }

            return;
        }

        if (Interlocked.CompareExchange(ref sessionRunning, 1, 0) != 0)
        {
            return;
        }

        // Cancel any pending hide timer from a previous status/error toast so it can never hide this session.
        CancelTransientOverlay();

        Action? postSessionToast = null;
        var openSettingsAfterSession = false;
        try
        {
            hotkey?.EnableCancellation();
            var finished = sessionReleaseGate is null
                ? await current.TryActivateAsync(lifetime.Token)
                : await current.TryActivateAsync(sessionReleaseGate, lifetime.Token);
            if (finished)
            {
                NoteDictationResult(null);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (OperationCanceledException)
        {
            Log("dictation-cancelled");
            postSessionToast = () => ShowTransientStatus("Отменено", "Текст не вставлен");
        }
        catch (TargetFocusChangedException)
        {
            postSessionToast = () => ShowTransientStatus("Окно сменилось", "Текст не вставлен");
        }
        catch (TranscriptionException exception) when (exception.OpenSettings)
        {
            Log($"dictation-error-code: {exception.Code}");
            var message = exception.Message;
            postSessionToast = () => ShowTransientError(message);
            openSettingsAfterSession = true;
        }
        catch (Exception exception)
        {
            Log($"dictation-error: {exception.GetType().Name}");
            if (exception is TranscriptionException failure)
            {
                NoteDictationResult(failure.Code);
            }

            var message = exception.Message;
            postSessionToast = () => ShowTransientError(message);
        }
        finally
        {
            hotkey?.DisableCancellation();
            Interlocked.Exchange(ref sessionRunning, 0);
        }

        // Show status/error after releasing the session lock so the user can immediately start a new dictation.
        postSessionToast?.Invoke();
        if (openSettingsAfterSession)
        {
            ShowSettings();
        }
    }

    // After Google refused a dictation the tray says why instead of "Готов", until something works again.
    internal void NoteDictationResult(TranscriptionErrorCode? error)
    {
        if (!disposed && settings.Engine == TranscriptionEngine.Gemini && (error is not { } code || EngineStatus.IsRefusal(code)))
        {
            GeminiKey.Refusal = error;
        }
    }

    private void OnCancellationRequested(object? sender, EventArgs e)
    {
        if (workflow?.CancelActive() == true)
        {
            Log("escape-cancel-requested");
        }
    }

    private void OnRecordingLevelChanged(float level)
    {
        overlay?.SetRecordingLevel(level);
    }

    private void ShowTransientError(string message) =>
        _ = ShowTransientErrorAsync(message);

    private void ShowTransientStatus(string title, string detail) =>
        _ = ShowTransientStatusAsync(title, detail);

    private async Task ShowTransientErrorAsync(string message)
    {
        if (overlay is null || lifetime.IsCancellationRequested)
        {
            return;
        }

        var token = BeginTransientOverlay();
        try
        {
            overlay.ShowError(message);
        }
        catch (Exception exception)
        {
            Log($"overlay-error-display: {exception.GetType().Name}");
            return;
        }

        await HideOverlayAfterDelayAsync(TimeSpan.FromSeconds(3), token);
    }

    private async Task ShowTransientStatusAsync(string title, string detail)
    {
        if (overlay is null || lifetime.IsCancellationRequested)
        {
            return;
        }

        var token = BeginTransientOverlay();
        try
        {
            overlay.ShowStatus(title, detail);
        }
        catch (Exception exception)
        {
            Log($"overlay-status-display: {exception.GetType().Name}");
            return;
        }

        await HideOverlayAfterDelayAsync(TimeSpan.FromSeconds(2), token);
    }

    private CancellationToken BeginTransientOverlay()
    {
        CancelTransientOverlay();
        transientOverlayCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        return transientOverlayCts.Token;
    }

    private void CancelTransientOverlay()
    {
        var previous = transientOverlayCts;
        transientOverlayCts = null;
        if (previous is null)
        {
            return;
        }

        try { previous.Cancel(); }
        catch (ObjectDisposedException) { }
        previous.Dispose();
    }

    private async Task HideOverlayAfterDelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delay, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (cancellationToken.IsCancellationRequested || Volatile.Read(ref sessionRunning) != 0)
        {
            return;
        }

        try
        {
            overlay?.Hide();
        }
        catch (Exception exception)
        {
            Log($"overlay-hide: {exception.GetType().Name}");
        }
    }

    private void ShowHotkeyConflictWarning()
    {
        var message = hotkey?.GetConflictMessage();
        if (string.IsNullOrWhiteSpace(message) || trayIcon is null)
        {
            return;
        }

        Log($"hotkey-registration-warning: hold={hotkey!.HoldHotkeyError} toggle={hotkey.ToggleHotkeyError}");
        trayIcon.ShowBalloonTip(8_000, "Voice Input — горячая клавиша занята", message, Forms.ToolTipIcon.Warning);
    }

    private void UpdateEngineReadiness()
    {
        var modelPath = Path.Combine(AppDataPaths.Root, "models", LocalModelManager.DefaultModel.FileName);
        var telegramPath = Path.Combine(AppDataPaths.Root, "models", LocalModelManager.TinyAsrModel.FileName);
        var readiness = EngineStatus.Evaluate(settings, File.Exists(modelPath), apiKeyProvider.HasKey, File.Exists(telegramPath), geminiKeyProvider.HasKey, geminiKey?.Refusal);
        UpdateStatus(EngineStrings.Status(readiness, settings.Engine),
            readiness == EngineReadiness.Ready ? TrayStatus.Ready : TrayStatus.Attention);
    }

    private void UpdateStatus(string status, TrayStatus kind = TrayStatus.Busy)
    {
        if (disposed)
        {
            return;
        }

        if (trayMenu is not null)
        {
            trayMenu.SetStatus(status, kind);
        }

        if (trayIcon is not null)
        {
            const int maximumTooltipLength = 63;
            var tooltip = $"Voice Input — {status}";
            trayIcon.Text = tooltip.Length <= maximumTooltipLength ? tooltip : tooltip[..maximumTooltipLength];
        }
    }

    private void Log(string message) => DiagnosticLog.TryAppend(diagnosticLogPath, message);
}
