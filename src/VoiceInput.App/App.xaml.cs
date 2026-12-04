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
    private string? initializationError;
    private int sessionRunning;
    private EngineSettingsServices? engineSettings;
    private bool disposed;

    AppSettings ISettingsHost.Current => settings;

    bool ISettingsHost.HasApiKey => apiKeyProvider.HasKey;

    bool ISettingsHost.LocalEngineAvailable => engineFactory?.IsLocalEngineAvailable == true;

    string ISettingsHost.Version => ApplicationVersion;

    IReadOnlyList<MicrophoneChoice> ISettingsHost.Microphones => AudioDeviceCatalog.ListMicrophones();

    ILocalModelHost ISettingsHost.LocalModel => EngineSettings;

    bool ISettingsHost.TelegramEngineAvailable => engineFactory?.IsTelegramEngineAvailable == true;

    ILocalModelHost ISettingsHost.TelegramModel => EngineSettings.TelegramModel;

    ICustomServerHost ISettingsHost.CustomServer => EngineSettings;

    // Lives as long as the application, so a model download goes on after the settings window is closed.
    private EngineSettingsServices EngineSettings => engineSettings ??= new EngineSettingsServices();

    async Task<OpenAiKeyCheckResult> ISettingsHost.CheckApiKeyAsync(string? candidate)
    {
        string key;
        try
        {
            key = string.IsNullOrWhiteSpace(candidate) ? apiKeyProvider.GetApiKey() : candidate.Trim();
        }
        catch (InvalidOperationException exception)
        {
            return new OpenAiKeyCheckResult(OpenAiKeyCheckStatus.Rejected, exception.Message);
        }

        using var http = new HttpClient();
        return await OpenAiKeyCheck.CheckAsync(http, key, lifetime.Token);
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
        engineFactory = new TranscriptionEngineFactory(apiKeyProvider, TranscriptionEngineFactory.DefaultWorkerExecutablePath);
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
        hotkey = new GlobalHotkeyRegistration(() => workflow?.CanCancel == true);
        hotkey.Activated += OnHotkeyActivated;
        hotkey.ToggleActivated += OnToggleHotkeyActivated;
        hotkey.CancellationRequested += OnCancellationRequested;

        trayIcon = BuildTrayIcon();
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

    string? ISettingsHost.SaveApiKey(string apiKey)
    {
        try
        {
            apiKeyProvider.Save(apiKey);
            return null;
        }
        catch (ArgumentException exception)
        {
            return exception.Message;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            Log($"api-key-save-error: {exception.GetType().Name}");
            return "Не удалось сохранить ключ. Проверьте доступ к папке профиля.";
        }
    }

    void ISettingsHost.DeleteApiKey()
    {
        try
        {
            apiKeyProvider.Delete();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log($"api-key-delete-error: {exception.GetType().Name}");
        }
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

        settings = next;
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
            if (settings.Engine == TranscriptionEngine.CustomOpenAiCompatible) UpdateEngineReadiness();
            else UpdateStatus("Нужна настройка", TrayStatus.Attention);
            trayIcon?.ShowBalloonTip(
                8_000,
                "Voice Input — не удалось запустить распознавание",
                exception.Message.Length <= 240 ? exception.Message : exception.Message[..240],
                Forms.ToolTipIcon.Warning);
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
        menu.Local.Click += async (_, _) => await SwitchEngineAsync(TranscriptionEngine.Local);
        menu.Telegram.Click += async (_, _) => await SwitchEngineAsync(TranscriptionEngine.Telegram);
        menu.Custom.Click += async (_, _) => await SwitchEngineAsync(TranscriptionEngine.CustomOpenAiCompatible);
        // Built when the submenu opens, so a microphone plugged in a minute ago is already there.
        menu.Microphone.DropDownOpening += (_, _) => menu.FillMicrophones(
            AudioDeviceCatalog.ListMicrophones(),
            settings.MicrophoneId,
            async id => await SwitchMicrophoneAsync(id));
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

    private async Task SwitchMicrophoneAsync(string? microphoneId)
    {
        var error = await ((ISettingsHost)this).ApplyAsync(settings with { MicrophoneId = microphoneId });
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

        var error = await ((ISettingsHost)this).ApplyAsync(settings with { Engine = target });
        if (error is not null)
        {
            await ShowTransientErrorAsync(error);
        }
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
            activeGate.Release();
            return;
        }

        Log("toggle-hotkey-start");
        try
        {
            await RunDictationAsync(sessionGate);
        }
        finally
        {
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
                await ShowTransientErrorAsync(initializationError);
            }
            else
            {
                await ShowTransientStatusAsync("Voice Input запускается", "Повторите через несколько секунд");
            }

            return;
        }

        if (Interlocked.CompareExchange(ref sessionRunning, 1, 0) != 0)
        {
            return;
        }

        try
        {
            hotkey?.EnableCancellation();
            if (sessionReleaseGate is null)
            {
                await current.TryActivateAsync(lifetime.Token);
            }
            else
            {
                await current.TryActivateAsync(sessionReleaseGate, lifetime.Token);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (OperationCanceledException)
        {
            Log("dictation-cancelled");
            await ShowTransientStatusAsync("Отменено", "Текст не вставлен");
        }
        catch (TargetFocusChangedException)
        {
            await ShowTransientStatusAsync("Окно сменилось", "Текст не вставлен");
        }
        catch (TranscriptionException exception) when (exception.OpenSettings)
        {
            Log($"dictation-error-code: {exception.Code}");
            await ShowTransientErrorAsync(exception.Message);
            ShowSettings();
        }
        catch (Exception exception)
        {
            Log($"dictation-error: {exception.GetType().Name}");
            await ShowTransientErrorAsync(exception.Message);
        }
        finally
        {
            hotkey?.DisableCancellation();
            Interlocked.Exchange(ref sessionRunning, 0);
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

    private async Task ShowTransientErrorAsync(string message)
    {
        if (overlay is null || lifetime.IsCancellationRequested)
        {
            return;
        }

        try
        {
            overlay.ShowError(message);
        }
        catch (Exception exception)
        {
            Log($"overlay-error-display: {exception.GetType().Name}");
            return;
        }

        await HideOverlayAfterDelayAsync(TimeSpan.FromSeconds(3));
    }

    private async Task ShowTransientStatusAsync(string title, string detail)
    {
        if (overlay is null || lifetime.IsCancellationRequested)
        {
            return;
        }

        try
        {
            overlay.ShowStatus(title, detail);
        }
        catch (Exception exception)
        {
            Log($"overlay-status-display: {exception.GetType().Name}");
            return;
        }

        await HideOverlayAfterDelayAsync(TimeSpan.FromSeconds(2));
    }

    private async Task HideOverlayAfterDelayAsync(TimeSpan delay)
    {
        try
        {
            await Task.Delay(delay, lifetime.Token);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        finally
        {
            try
            {
                overlay?.Hide();
            }
            catch (Exception exception)
            {
                Log($"overlay-hide: {exception.GetType().Name}");
            }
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
        var readiness = EngineStatus.Evaluate(settings, File.Exists(modelPath), apiKeyProvider.HasKey, File.Exists(telegramPath));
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
