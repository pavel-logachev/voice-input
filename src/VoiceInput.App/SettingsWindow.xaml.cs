using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using VoiceInput.Windows.Audio;
using VoiceInput.Windows.Settings;
using VoiceInput.Windows.Transcription;
using Color = System.Windows.Media.Color;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Tone = VoiceInput.App.EngineCopy.Tone;

namespace VoiceInput.App;

/// <summary>What the settings window needs from the application. The window never touches engines or files itself.</summary>
internal interface ISettingsHost
{
    AppSettings Current { get; }

    /// <summary>The OpenAI API key: its state, storage and check.</summary>
    IApiKeyHost OpenAiKey { get; }

    /// <summary>The Gemini API key, stored apart from the OpenAI one.</summary>
    IApiKeyHost GeminiKey { get; }

    /// <summary>Local recognition is selectable even before the model is downloaded.</summary>
    bool LocalEngineAvailable { get; }

    string Version { get; }

    /// <summary>Input devices at the moment of the call.</summary>
    IReadOnlyList<MicrophoneChoice> Microphones { get; }

    /// <summary>The local model: its download, its state and its removal.</summary>
    ILocalModelHost LocalModel { get; }

    /// <summary>Telegram's tinyasr can be chosen: its native runtime ships with this build.</summary>
    bool TelegramEngineAvailable => false;

    /// <summary>Telegram's tinyasr model: its download, its state and its removal.</summary>
    ILocalModelHost TelegramModel => LocalModel;

    /// <summary>The user's own OpenAI-compatible server: its key and the connection check.</summary>
    ICustomServerHost CustomServer { get; }

    /// <summary>User-facing hotkey conflict notice, or null when all shortcuts are active.</summary>
    string? HotkeyWarning => null;

    /// <summary>Applies new settings; returns a user-facing error message, or null on success.</summary>
    Task<string?> ApplyAsync(AppSettings next);
}

public partial class SettingsWindow : Window
{
    private const int DwmUseImmersiveDarkMode = 20;
    private const int DwmBorderColor = 34;
    private const int DwmCaptionColor = 35;
    private const int DwmTextColor = 36;
    private const string RepositoryUrl = "https://github.com/pavel-logachev/voice-input";
    private const string ErrorTag = "Error";

    private static readonly (string? Code, string Label)[] Languages =
    [
        (null, "Определять автоматически"),
        ("ru", "Русский"),
        ("en", "English"),
        ("uk", "Українська"),
        ("de", "Deutsch"),
    ];

    private readonly ISettingsHost host;
    private readonly ILocalModelHost gigaAmModel;
    private readonly ILocalModelHost telegramModel;
    // The model the card shows: GigaAM or Telegram's tinyasr, whichever engine is chosen.
    private ILocalModelHost localModel;
    private readonly IApiKeyHost openAiKey;
    private readonly IApiKeyHost geminiKey;
    // The key the card shows: OpenAI's or Gemini's, whichever engine is chosen.
    private IApiKeyHost cloudKey;
    // Grows with every check, every edit of the key and every change of the card: a late answer never lands under another key.
    private int keyCheckVersion;
    private readonly ICustomServerHost customServer;
    private readonly UiPalette palette = Theme.Current;
    private bool loading;
    private LocalModelProgress localProgress;
    private string? localNotice;
    private bool customUrlEdited;
    private bool customModelEdited;
    private bool customUrlShowsError;
    private bool customModelShowsError;
    private string? customKeyError;
    private bool customCheckRunning;
    private int customCheckVersion;

    internal SettingsWindow(ISettingsHost host)
    {
        this.host = host;
        gigaAmModel = host.LocalModel;
        telegramModel = host.TelegramModel;
        localModel = host.Current.Engine == TranscriptionEngine.Telegram ? telegramModel : gigaAmModel;
        openAiKey = host.OpenAiKey;
        geminiKey = host.GeminiKey;
        cloudKey = host.Current.Engine == TranscriptionEngine.Gemini ? geminiKey : openAiKey;
        customServer = host.CustomServer;
        localProgress = localModel.Progress;
        InitializeComponent();
        Theme.Apply(this);
        HeaderIcon.Source = LoadHeaderIcon();
        SourceInitialized += (_, _) =>
        {
            UiEnvironment.ApplyTextFormatting(this);
            MatchTitleBar();
        };
        DpiChanged += (_, _) => UiEnvironment.ApplyTextFormatting(this);
        ApplyEngineTexts();
        OpenAiRadio.Checked += OnEngineChanged;
        GeminiRadio.Checked += OnEngineChanged;
        LocalRadio.Checked += OnEngineChanged;
        TelegramRadio.Checked += OnEngineChanged;
        CustomRadio.Checked += OnEngineChanged;
        DictationKeyBox.Click += OnDictationKeyClicked;
        AutostartBox.Click += OnAutostartClicked;
        SaveKeyButton.Click += OnSaveKeyClicked;
        CheckKeyButton.Click += OnCheckKeyClicked;
        DeleteKeyButton.Click += OnDeleteKeyClicked;
        LanguageBox.SelectionChanged += OnLanguageChanged;
        MicrophoneBox.SelectionChanged += OnMicrophoneChanged;
        KeyBox.PasswordChanged += (_, _) => OnKeyTyped();
        KeyBox.PreviewKeyDown += OnKeyBoxKeyDown;
        LocalActionButton.Click += OnLocalActionClicked;
        ConfirmDeleteButton.Click += OnConfirmDeleteClicked;
        ConfirmCancelButton.Click += (_, _) => HideDeleteConfirmation();
        CustomUrlBox.TextChanged += (_, _) => OnCustomFieldEdited(ref customUrlEdited);
        CustomModelBox.TextChanged += (_, _) => OnCustomFieldEdited(ref customModelEdited);
        CustomUrlBox.LostFocus += (_, _) => _ = CommitCustomFieldsAsync();
        CustomModelBox.LostFocus += (_, _) => _ = CommitCustomFieldsAsync();
        CustomUrlBox.PreviewKeyDown += OnCustomFieldKeyDown;
        CustomModelBox.PreviewKeyDown += OnCustomFieldKeyDown;
        CustomKeyBox.PasswordChanged += (_, _) => OnCustomKeyTyped();
        CustomKeyBox.PreviewKeyDown += OnCustomKeyBoxKeyDown;
        CustomKeySaveButton.Click += OnCustomKeySaveClicked;
        CustomKeyDeleteButton.Click += OnCustomKeyDeleteClicked;
        CustomCheckButton.Click += async (_, _) => await RunCustomCheckAsync();
        PreviewKeyDown += OnWindowPreviewKeyDown;
        gigaAmModel.ProgressChanged += OnGigaAmProgressChanged;
        if (!ReferenceEquals(telegramModel, gigaAmModel)) telegramModel.ProgressChanged += OnTelegramProgressChanged;
        Closing += (_, _) => _ = CommitCustomFieldsAsync();
        Closed += (_, _) =>
        {
            InvalidateCustomCheck();
            gigaAmModel.ProgressChanged -= OnGigaAmProgressChanged;
            telegramModel.ProgressChanged -= OnTelegramProgressChanged;
        };
        SizeChanged += (_, _) => KeepOnScreen();
        SiteButton.Click += (_, _) => Open(RepositoryUrl);
        IssueButton.Click += (_, _) => Open(RepositoryUrl + "/issues/new");
        CloseButton.Click += (_, _) => Close();
        VersionText.Text = host.Version;
        // Never taller than the screen; the content scrolls on small displays.
        MaxHeight = Math.Max(420, SystemParameters.WorkArea.Height - 8);
        if (!host.LocalEngineAvailable)
        {
            // A build without the local worker: no GigaAM choice.
            LocalRadio.Visibility = Visibility.Collapsed;
            TelegramDivider.Visibility = Visibility.Collapsed;
        }

        if (!host.TelegramEngineAvailable)
        {
            // A build without tinyasr: no Telegram choice.
            TelegramRadio.Visibility = Visibility.Collapsed;
            TelegramDivider.Visibility = Visibility.Collapsed;
        }

        if (!host.LocalEngineAvailable && !host.TelegramEngineAvailable)
        {
            CustomDivider.Visibility = Visibility.Collapsed;
        }

        if (palette.HighContrast)
        {
            foreach (var chip in new[] { KeyChip, CustomKeyChip })
            {
                chip.BorderThickness = new Thickness(1);
                chip.BorderBrush = Theme.Brush(palette.Text);
            }
        }

        ConfirmLayer.Background = Theme.Brush(palette.HighContrast ? palette.Window : Theme.WithAlpha(palette.Window, 0xC8));
        CustomUrlBox.Text = host.Current.CustomBaseUrl ?? string.Empty;
        CustomModelBox.Text = host.Current.CustomModel ?? string.Empty;
        customUrlEdited = false;
        customModelEdited = false;
        Reload();
        ShowLocalProgress(localProgress);
    }

    internal void Reload()
    {
        loading = true;
        try
        {
            var settings = host.Current;
            OpenAiRadio.IsChecked = settings.Engine == TranscriptionEngine.OpenAi;
            GeminiRadio.IsChecked = settings.Engine == TranscriptionEngine.Gemini;
            LocalRadio.IsChecked = settings.Engine == TranscriptionEngine.Local;
            TelegramRadio.IsChecked = settings.Engine == TranscriptionEngine.Telegram;
            CustomRadio.IsChecked = settings.Engine == TranscriptionEngine.CustomOpenAiCompatible;
            // Only the chosen engine explains itself; the others keep their explanation for screen readers and tooltips.
            OpenAiDescription.Visibility = Show(settings.Engine == TranscriptionEngine.OpenAi);
            GeminiDescription.Visibility = Show(settings.Engine == TranscriptionEngine.Gemini);
            LocalDescription.Visibility = Show(settings.Engine == TranscriptionEngine.Local);
            TelegramDescription.Visibility = Show(settings.Engine == TranscriptionEngine.Telegram);
            CustomDescription.Visibility = Show(settings.Engine == TranscriptionEngine.CustomOpenAiCompatible);
            KeyCard.Visibility = Show(settings.Engine is TranscriptionEngine.OpenAi or TranscriptionEngine.Gemini);
            SelectKeyCard(settings.Engine);
            LocalPanel.Visibility = Show(settings.Engine is TranscriptionEngine.Local or TranscriptionEngine.Telegram);
            SelectModelCard(settings.Engine);
            CustomPanel.Visibility = Show(settings.Engine == TranscriptionEngine.CustomOpenAiCompatible);
            DictationKeyBox.IsChecked = settings.InterceptDictationKey;
            AutostartBox.IsChecked = settings.StartWithWindows;
            RefreshHotkeyWarning();
            FillLanguages(settings.Language);
            FillMicrophones(settings.MicrophoneId);
            RefreshKeyState();
            RefreshCustomKeyState();
            RefreshCustomNotes();
        }
        finally
        {
            loading = false;
        }
    }

    /// <summary>Shows the delete question as the "Удалить модель" button does. Also used by the preview tool.</summary>
    internal void ShowDeleteConfirmation()
    {
        ConfirmLayer.Visibility = Visibility.Visible;
        Scroller.IsEnabled = false;
        // The safe answer has the focus: Enter or Space do not delete anything.
        Dispatcher.BeginInvoke(() => ConfirmCancelButton.Focus(), DispatcherPriority.Input);
    }

    /// <summary>Checks the own server the way the "Проверить" button does. Also used by the preview tool.</summary>
    internal async Task RunCustomCheckAsync()
    {
        if (!DpapiCustomApiKeyProvider.IsValidKey(CustomKeyBox.Password))
        {
            customKeyError = EngineCopy.Text("custom.key.error.invalidChars");
            RefreshCustomNotes();
            Announce(CustomKeyNote);
            return;
        }
        customUrlShowsError = true;
        customModelShowsError = true;
        RefreshCustomNotes();
        var url = CustomUrlBox.Text.Trim();
        var model = CustomModelBox.Text.Trim();
        if (EngineCopy.UrlErrorKey(url) is not null)
        {
            CustomUrlBox.Focus();
            return;
        }

        if (EngineCopy.ModelErrorKey(model) is not null)
        {
            CustomModelBox.Focus();
            return;
        }

        var version = ++customCheckVersion;
        customCheckRunning = true;
        RefreshCustomButtons();
        ShowCustomResult(EngineCopy.Text("custom.check.running"), Tone.Neutral);
        try
        {
            await CommitCustomFieldsAsync();
            if (version != customCheckVersion) return;
            var typed = CustomKeyBox.Password;
            var result = await customServer.CheckAsync(url, model, string.IsNullOrWhiteSpace(typed) ? null : typed);
            if (version == customCheckVersion)
            {
                if (result.ErrorCode == TranscriptionErrorCode.InvalidKeyCharacters)
                {
                    customKeyError = EngineCopy.Text("custom.key.error.invalidChars");
                    RefreshCustomNotes();
                    ShowCustomResult(string.Empty, Tone.Neutral);
                }
                else ShowCustomResult(EngineCopy.CheckResult(result), EngineCopy.CheckTone(result.Status));
            }
        }
        catch (OperationCanceledException)
        {
            // The input changed or the application is closing.
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (version == customCheckVersion)
                ShowCustomResult(EngineCopy.Text("custom.check.failed.invalidResponse"), Tone.Bad);
        }
        finally
        {
            if (version == customCheckVersion)
            {
                customCheckRunning = false;
                RefreshCustomButtons();
            }
        }
    }

    private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    // The largest image of the icon: the default pick is a small one, and it blurs at 150–200 %.
    private static BitmapFrame? LoadHeaderIcon()
    {
        var resource = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/VoiceInput.ico", UriKind.Absolute));
        if (resource is null)
        {
            return null;
        }

        using var stream = resource.Stream;
        var decoder = new IconBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        return decoder.Frames.MaxBy(frame => frame.PixelWidth);
    }

    // Every text of the engine section comes from the approved string table.
    private void ApplyEngineTexts()
    {
        static string T(string key) => EngineCopy.Text(key);
        EngineCaption.Text = T("engine.section.title");
        OpenAiTitle.Text = T("engine.option.openai.title");
        OpenAiDescription.Text = T("engine.option.openai.desc");
        GeminiTitle.Text = T("engine.option.gemini.title");
        GeminiDescription.Text = T("engine.option.gemini.desc");
        LocalTitle.Text = T("engine.option.local.title");
        LocalDescription.Text = T("engine.option.local.desc");
        TelegramTitle.Text = T("engine.option.telegram.title");
        TelegramDescription.Text = T("engine.option.telegram.desc");
        CustomTitle.Text = T("engine.option.custom.title");
        CustomDescription.Text = T("engine.option.custom.desc");
        foreach (var (radio, title, description) in new[]
        {
            (OpenAiRadio, OpenAiTitle, OpenAiDescription),
            (GeminiRadio, GeminiTitle, GeminiDescription),
            (LocalRadio, LocalTitle, LocalDescription),
            (TelegramRadio, TelegramTitle, TelegramDescription),
            (CustomRadio, CustomTitle, CustomDescription),
        })
        {
            AutomationProperties.SetName(radio, title.Text);
            AutomationProperties.SetHelpText(radio, description.Text);
            radio.ToolTip = description.Text;
        }

        LocalModelName.Text = T("local.model.name");
        LocalPrivacy.Text = T("local.privacy.note");
        ConfirmTitle.Text = T("local.delete.confirm.title");
        ConfirmText.Text = T("local.delete.confirm.text");
        ConfirmDeleteButton.Content = T("local.delete.confirm.ok");
        ConfirmCancelButton.Content = T("local.delete.confirm.cancel");
        AutomationProperties.SetName(ConfirmCard, ConfirmTitle.Text);
        CustomUrlLabel.Text = T("custom.url.label");
        CustomModelLabel.Text = T("custom.model.label");
        CustomKeyLabel.Text = T("custom.key.label");
        CustomKeySaveButton.Content = T("custom.key.action.save");
        CustomKeyDeleteButton.Content = T("custom.key.action.delete");
        CustomCheckButton.Content = T("custom.check.action");
        CustomPrivacy.Text = T("custom.privacy.note");
    }

    private void FillLanguages(string? selected)
    {
        LanguageBox.Items.Clear();
        foreach (var (code, label) in Languages)
        {
            var item = new ComboBoxItem { Content = label, Tag = code };
            LanguageBox.Items.Add(item);
            if (string.Equals(code, selected, StringComparison.Ordinal))
            {
                LanguageBox.SelectedItem = item;
            }
        }

        LanguageBox.SelectedItem ??= LanguageBox.Items[0];
    }

    private void FillMicrophones(string? selectedId)
    {
        MicrophoneBox.Items.Clear();
        var defaultItem = new ComboBoxItem { Content = "По умолчанию в Windows", Tag = null };
        MicrophoneBox.Items.Add(defaultItem);
        ComboBoxItem? selected = string.IsNullOrWhiteSpace(selectedId) ? defaultItem : null;
        foreach (var microphone in host.Microphones)
        {
            var item = new ComboBoxItem { Content = microphone.Name, Tag = microphone.Id, ToolTip = microphone.Name };
            MicrophoneBox.Items.Add(item);
            if (string.Equals(microphone.Id, selectedId, StringComparison.Ordinal))
            {
                selected = item;
            }
        }

        // A saved microphone that is unplugged right now: keep the choice visible, Windows default is used meanwhile.
        if (selected is null)
        {
            selected = new ComboBoxItem { Content = "Не подключен — работает микрофон Windows", Tag = selectedId };
            MicrophoneBox.Items.Add(selected);
        }

        MicrophoneBox.SelectedItem = selected;
    }

    // One key card serves both cloud engines. A typed key and a check result belong to one service only,
    // so neither may stay on screen when the card turns to the other one.
    private void SelectKeyCard(TranscriptionEngine engine)
    {
        var next = engine switch
        {
            TranscriptionEngine.OpenAi => openAiKey,
            TranscriptionEngine.Gemini => geminiKey,
            _ => cloudKey,
        };
        if (ReferenceEquals(next, cloudKey))
        {
            return;
        }

        cloudKey = next;
        ++keyCheckVersion;
        KeyBox.Clear();
        ShowKeyResult(string.Empty, Tone.Neutral);
    }

    private void RefreshKeyState()
    {
        var has = cloudKey.HasKey;
        var gemini = ReferenceEquals(cloudKey, geminiKey);
        KeyCaption.Text = gemini ? EngineCopy.Text("gemini.key.label") : "API-ключ OpenAI";
        PaintChip(KeyChip, KeyChipDot, KeyChipText, has ? "Ключ сохранен" : "Ключ не задан", has ? Tone.Good : Tone.Warn);
        if (has)
        {
            KeyState.Text = EngineCopy.Text("key.hint.saved");
        }
        else if (gemini)
        {
            ShowKeyHint(EngineCopy.Text("gemini.key.hint.none"), "aistudio.google.com/apikey", "https://aistudio.google.com/apikey");
        }
        else
        {
            ShowKeyHint(
                "Ключ начинается с «sk-», создать его можно на platform.openai.com. Звук уходит в OpenAI только в момент диктовки.",
                "platform.openai.com",
                "https://platform.openai.com/api-keys");
        }

        KeyPlaceholder.Text = has ? "Новый ключ — чтобы заменить" : gemini ? EngineCopy.Text("gemini.key.placeholder") : "sk-…";
        RefreshKeyButtons();
    }

    // The place where a key is made is the first thing a new user needs: the address in the hint opens the browser.
    private void ShowKeyHint(string text, string address, string url)
    {
        var start = text.IndexOf(address, StringComparison.Ordinal);
        var link = new Hyperlink(new Run(address)) { Style = (Style)FindResource("HintLink") };
        link.Click += (_, _) => Open(url);
        KeyState.Inlines.Clear();
        KeyState.Inlines.Add(new Run(text[..start]));
        KeyState.Inlines.Add(link);
        KeyState.Inlines.Add(new Run(text[(start + address.Length)..]));
    }

    private void PaintChip(Border chip, System.Windows.Shapes.Ellipse dot, TextBlock label, string text, Tone tone)
    {
        var colour = ToneColour(tone);
        label.Text = text;
        label.Foreground = Theme.Brush(palette.HighContrast ? palette.Text : colour);
        dot.Fill = Theme.Brush(colour);
        chip.Background = Theme.Brush(palette.HighContrast ? palette.Window : Theme.WithAlpha(colour, 0x24));
    }

    // An answer belongs to the key it was asked about and says nothing about the edited one.
    private void OnKeyTyped()
    {
        ++keyCheckVersion;
        ShowKeyResult(string.Empty, Tone.Neutral);
        RefreshKeyButtons();
    }

    private void RefreshKeyButtons()
    {
        var typed = !string.IsNullOrWhiteSpace(KeyBox.Password);
        KeyPlaceholder.Visibility = KeyBox.SecurePassword.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        SaveKeyButton.IsEnabled = typed;
        CheckKeyButton.IsEnabled = typed || cloudKey.HasKey;
        DeleteKeyButton.IsEnabled = cloudKey.HasKey;
    }

    // Enter in the key field saves the key; without this the default button would close the window instead.
    private void OnKeyBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Return && SaveKeyButton.IsEnabled)
        {
            e.Handled = true;
            OnSaveKeyClicked(sender, e);
        }
    }

    private async void OnEngineChanged(object sender, RoutedEventArgs e)
    {
        try
        {
            if (loading)
            {
                return;
            }

            var engine = sender == LocalRadio ? TranscriptionEngine.Local
                : sender == TelegramRadio ? TranscriptionEngine.Telegram
                : sender == GeminiRadio ? TranscriptionEngine.Gemini
                : sender == CustomRadio ? TranscriptionEngine.CustomOpenAiCompatible
                : TranscriptionEngine.OpenAi;
            await ApplyAsync(host.Current with { Engine = engine });
            // The chosen engine's settings open below the choices; bring them into view on a short screen.
            FrameworkElement panel = engine switch
            {
                TranscriptionEngine.Local or TranscriptionEngine.Telegram => LocalPanel,
                TranscriptionEngine.CustomOpenAiCompatible => CustomPanel,
                _ => KeyCard,
            };
            _ = Dispatcher.BeginInvoke(() => panel.BringIntoView(), DispatcherPriority.Loaded);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ShowMessage(EngineCopy.Text("settings.error.applyFailed"));
        }
    }

    private void RefreshHotkeyWarning()
    {
        var warning = host.HotkeyWarning;
        HotkeyWarningRow.Visibility = Show(!string.IsNullOrWhiteSpace(warning));
        if (string.IsNullOrWhiteSpace(warning))
        {
            return;
        }

        HotkeyWarningText.Text = warning;
        HotkeyWarningDot.Fill = Theme.Brush(palette.Warning);
        HotkeyWarningText.Foreground = Theme.Brush(palette.HighContrast ? palette.Text : palette.Warning);
    }

    private async void OnDictationKeyClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            if (loading)
            {
                return;
            }

            await ApplyAsync(host.Current with { InterceptDictationKey = DictationKeyBox.IsChecked == true });
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ShowMessage(EngineCopy.Text("settings.error.applyFailed"));
        }
    }

    private async void OnAutostartClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            if (loading)
            {
                return;
            }

            await ApplyAsync(host.Current with { StartWithWindows = AutostartBox.IsChecked == true });
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ShowMessage(EngineCopy.Text("settings.error.applyFailed"));
        }
    }

    private async void OnLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        try
        {
            if (loading || LanguageBox.SelectedItem is not ComboBoxItem { Tag: var code })
            {
                return;
            }

            await ApplyAsync(host.Current with { Language = code as string });
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ShowMessage(EngineCopy.Text("settings.error.applyFailed"));
        }
    }

    private async void OnMicrophoneChanged(object sender, SelectionChangedEventArgs e)
    {
        try
        {
            if (loading || MicrophoneBox.SelectedItem is not ComboBoxItem { Tag: var id })
            {
                return;
            }

            await ApplyAsync(host.Current with { MicrophoneId = id as string });
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ShowMessage(EngineCopy.Text("settings.error.applyFailed"));
        }
    }

    private async void OnSaveKeyClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var typed = KeyBox.Password;
            var key = cloudKey;
            if (await CheckKeyAsync(typed) is not { } result)
            {
                return;
            }

            // A refused key is never stored, and one that could not be checked never replaces a saved key that may work.
            if (result.Status == ApiKeyCheckStatus.Rejected || (result.Status == ApiKeyCheckStatus.Inconclusive && key.HasKey))
            {
                ShowKeyResult(key.HasKey ? $"{result.Message} {EngineCopy.Text("key.save.kept")}" : result.Message, ToneOf(result.Status));
                return;
            }

            if (key.Save(typed, result) is { } error)
            {
                ShowKeyResult(error, Tone.Bad);
                return;
            }

            KeyBox.Clear();
            RefreshKeyState();
            ShowKeyResult(result.Message, ToneOf(result.Status));
            if (host.Current.Engine is TranscriptionEngine.OpenAi or TranscriptionEngine.Gemini)
            {
                // Re-apply so the running engine picks the new key up right away.
                // The key is already saved, so a failure here must not read as a failed save.
                try
                {
                    await ApplyAsync(host.Current);
                }
                catch (Exception exception) when (exception is not (OutOfMemoryException or OperationCanceledException))
                {
                    ShowMessage(EngineCopy.Text("settings.error.applyFailed"));
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ShowKeyResult(EngineCopy.Text("openai.key.error.saveFailed"), Tone.Bad);
        }
    }

    private async void OnCheckKeyClicked(object sender, RoutedEventArgs e)
    {
        var typed = KeyBox.Password;
        if (await CheckKeyAsync(string.IsNullOrWhiteSpace(typed) ? null : typed) is { } result)
        {
            ShowKeyResult(result.Message, ToneOf(result.Status));
        }
    }

    // Asks the service about the typed key or, without one, about the saved key.
    // Null when the question is out of date: the key was edited, the card turned to the other service or the application is closing.
    private async Task<ApiKeyCheckResult?> CheckKeyAsync(string? candidate)
    {
        ShowKeyResult(EngineCopy.Text("key.check.running"), Tone.Neutral);
        var version = ++keyCheckVersion;
        SaveKeyButton.IsEnabled = false;
        CheckKeyButton.IsEnabled = false;
        ApiKeyCheckResult result;
        try
        {
            result = await cloudKey.CheckAsync(candidate);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            result = candidate is null
                ? new ApiKeyCheckResult(ApiKeyCheckStatus.Rejected, KeyReadError())
                : new ApiKeyCheckResult(ApiKeyCheckStatus.Inconclusive, EngineCopy.Text("key.check.failed"));
        }

        if (version != keyCheckVersion)
        {
            return null;
        }

        RefreshKeyButtons();
        return result;
    }

    private string KeyReadError() =>
        EngineCopy.Text(ReferenceEquals(cloudKey, geminiKey) ? "gemini.key.error.readFailed" : "openai.key.error.readFailed");

    private static Tone ToneOf(ApiKeyCheckStatus status) => status switch
    {
        ApiKeyCheckStatus.Accepted => Tone.Good,
        ApiKeyCheckStatus.Rejected => Tone.Bad,
        _ => Tone.Warn,
    };

    private void OnDeleteKeyClicked(object sender, RoutedEventArgs e)
    {
        // A check of the deleted key may still be on its way.
        ++keyCheckVersion;
        cloudKey.Delete();
        RefreshKeyState();
        ShowKeyResult(
            EngineCopy.Text(cloudKey.HasKey ? "key.delete.failed" : "key.delete.done"),
            cloudKey.HasKey ? Tone.Bad : Tone.Neutral);
        KeyBox.Focus();
    }

    // ---- Local model ----

    private void OnGigaAmProgressChanged(object? sender, LocalModelProgress progress) =>
        Dispatcher.BeginInvoke(() =>
        {
            if (ReferenceEquals(localModel, gigaAmModel)) ShowLocalProgress(progress);
        });

    private void OnTelegramProgressChanged(object? sender, LocalModelProgress progress) =>
        Dispatcher.BeginInvoke(() =>
        {
            if (ReferenceEquals(localModel, telegramModel)) ShowLocalProgress(progress);
        });

    // One model card serves both local engines: its name, delete question and state follow the chosen one.
    private void SelectModelCard(TranscriptionEngine engine)
    {
        var telegram = engine == TranscriptionEngine.Telegram;
        LocalModelName.Text = EngineCopy.Text(telegram ? "telegram.model.name" : "local.model.name");
        ConfirmText.Text = EngineCopy.Text(telegram ? "telegram.delete.confirm.text" : "local.delete.confirm.text");
        var next = telegram ? telegramModel : gigaAmModel;
        if (ReferenceEquals(next, localModel))
        {
            return;
        }

        localModel = next;
        localNotice = null;
        ShowLocalProgress(next.Progress);
    }

    private void ShowLocalProgress(LocalModelProgress progress)
    {
        var stateChanged = progress.State != localProgress.State || progress.FailureReason != localProgress.FailureReason;
        localProgress = progress;
        if (stateChanged)
        {
            localNotice = null;
        }

        var state = progress.State;
        LocalState.Text = localNotice ?? EngineCopy.LocalState(progress, localModel.ModelSizeBytes);
        var tone = localNotice is null ? EngineCopy.LocalTone(state) : Tone.Bad;
        LocalState.Foreground = Theme.Brush(palette.HighContrast || tone == Tone.Neutral ? palette.TextMuted : ToneColour(tone));
        LocalStateDot.Fill = Theme.Brush(tone == Tone.Neutral ? palette.Accent : ToneColour(tone));

        var action = EngineCopy.LocalActionKey(state);
        if (action is null)
        {
            // While the file is checked there is nothing to press; the row keeps its height.
            LocalActionButton.Visibility = Visibility.Hidden;
        }
        else
        {
            LocalActionButton.Content = EngineCopy.Text(action);
            LocalActionButton.Style = (Style)FindResource(EngineCopy.LocalActionIsPrimary(state) ? "PrimaryButton" : "SecondaryButton");
            LocalActionButton.Visibility = Visibility.Visible;
        }

        var showsProgress = state is LocalModelState.Downloading or LocalModelState.Paused or LocalModelState.Verifying;
        LocalProgress.Visibility = Show(showsProgress);
        var total = progress.TotalBytes is > 0 ? progress.TotalBytes.Value : localModel.ModelSizeBytes;
        LocalProgress.Value = state == LocalModelState.Verifying ? 1 : Math.Clamp(progress.Bytes / (double)Math.Max(1, total), 0, 1);
        if (stateChanged)
        {
            Announce(LocalState);
        }
    }

    private void OnLocalActionClicked(object sender, RoutedEventArgs e)
    {
        switch (localProgress.State)
        {
            case LocalModelState.Downloading:
                localModel.Pause();
                break;
            case LocalModelState.Ready:
                ShowDeleteConfirmation();
                break;
            case LocalModelState.Verifying:
                break;
            default:
                localNotice = null;
                localModel.Start();
                break;
        }
    }

    private async void OnConfirmDeleteClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            HideDeleteConfirmation();
            LocalActionButton.IsEnabled = false;
            try
            {
                // Deleted: the manager reports NotInstalled through its progress event.
                var result = await localModel.DeleteAsync();
                if (result != ModelDeleteResult.Deleted)
                {
                    localNotice = EngineCopy.Text(result == ModelDeleteResult.InUse ? "local.delete.inUse" : "local.state.failed.fileAccess");
                    ShowLocalProgress(localProgress);
                    Announce(LocalState);
                }
            }
            finally
            {
                LocalActionButton.IsEnabled = true;
                LocalActionButton.Focus();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            localNotice = EngineCopy.Text("local.state.failed.fileAccess");
            ShowLocalProgress(localProgress);
            Announce(LocalState);
        }
    }

    private void HideDeleteConfirmation()
    {
        if (ConfirmLayer.Visibility != Visibility.Visible)
        {
            return;
        }

        ConfirmLayer.Visibility = Visibility.Collapsed;
        Scroller.IsEnabled = true;
        LocalActionButton.Focus();
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Esc answers the question instead of closing the window.
        if (e.Key == Key.Escape && ConfirmLayer.Visibility == Visibility.Visible)
        {
            e.Handled = true;
            HideDeleteConfirmation();
        }
    }

    // ---- Own server ----

    private void InvalidateCustomCheck()
    {
        ++customCheckVersion;
        customServer.CancelCheck();
        customCheckRunning = false;
        ShowCustomResult(string.Empty, Tone.Neutral);
        RefreshCustomButtons();
    }

    private void OnCustomFieldEdited(ref bool edited)
    {
        edited = true;
        InvalidateCustomCheck();

        RefreshCustomNotes();
    }

    private void OnCustomFieldKeyDown(object sender, KeyEventArgs e)
    {
        // Enter confirms the field instead of closing the window through the default button.
        if (e.Key is Key.Enter or Key.Return)
        {
            e.Handled = true;
            _ = CommitCustomFieldsAsync();
        }
    }

    // Each valid field is saved as soon as the user leaves it; a wrong value is explained under the field and kept out of the settings.
    private async Task CommitCustomFieldsAsync()
    {
        customUrlShowsError |= customUrlEdited;
        customModelShowsError |= customModelEdited;
        RefreshCustomNotes();
        var current = host.Current;
        var url = CustomUrlBox.Text.Trim();
        var model = CustomModelBox.Text.Trim();
        var next = current with
        {
            CustomBaseUrl = EngineCopy.UrlErrorKey(url) is null ? url : current.CustomBaseUrl,
            CustomModel = EngineCopy.ModelErrorKey(model) is null ? model : current.CustomModel,
        };
        if (next == current)
        {
            return;
        }

        // Not through ApplyAsync: disabling the window here would swallow the click that moved the focus away.
        try
        {
            var error = await host.ApplyAsync(next);
            ShowApplyError(next, error);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ShowCustomResult(EngineCopy.Text("custom.check.failed.invalidResponse"), Tone.Bad);
        }
    }

    private void RefreshCustomNotes()
    {
        SetFieldNote(CustomUrlBox, CustomUrlNote, customUrlShowsError ? EngineCopy.UrlErrorKey(CustomUrlBox.Text) : null, "custom.url.hint");
        SetFieldNote(CustomModelBox, CustomModelNote, customModelShowsError ? EngineCopy.ModelErrorKey(CustomModelBox.Text) : null, "custom.model.hint");
        CustomKeyNote.Text = customKeyError ?? EngineCopy.Text("custom.key.hint");
        CustomKeyNote.Foreground = Theme.Brush(customKeyError is null ? palette.TextMuted : ErrorText());
    }

    private void SetFieldNote(System.Windows.Controls.TextBox box, TextBlock note, string? errorKey, string hintKey)
    {
        var wasError = box.Tag is ErrorTag;
        note.Text = EngineCopy.Text(errorKey ?? hintKey);
        note.Foreground = Theme.Brush(errorKey is null ? palette.TextMuted : ErrorText());
        box.Tag = errorKey is null ? null : ErrorTag;
        AutomationProperties.SetHelpText(box, note.Text);
        if (errorKey is not null && !wasError)
        {
            Announce(note);
        }
    }

    private void RefreshCustomKeyState()
    {
        var state = customServer.KeyState;
        var (key, tone) = state switch
        {
            CustomKeyState.Saved => ("custom.key.state.saved", Tone.Good),
            CustomKeyState.Unreadable => ("custom.key.state.unreadable", Tone.Bad),
            // The key is optional: its absence is not a warning.
            _ => ("custom.key.state.none", Tone.Neutral),
        };
        PaintChip(CustomKeyChip, CustomKeyChipDot, CustomKeyChipText, EngineCopy.Text(key), tone);
        RefreshCustomButtons();
    }

    private void RefreshCustomButtons()
    {
        CustomKeySaveButton.IsEnabled = !string.IsNullOrWhiteSpace(CustomKeyBox.Password);
        CustomKeyDeleteButton.IsEnabled = customServer.KeyState != CustomKeyState.None;
        CustomCheckButton.IsEnabled = !customCheckRunning;
    }

    private void OnCustomKeyTyped()
    {
        InvalidateCustomCheck();
        customKeyError = null;
        RefreshCustomNotes();
        RefreshCustomButtons();
    }

    private void OnCustomKeyBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Return && CustomKeySaveButton.IsEnabled)
        {
            e.Handled = true;
            OnCustomKeySaveClicked(sender, e);
        }
    }

    private async void OnCustomKeySaveClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var error = customServer.SaveKey(CustomKeyBox.Password);
            if (error is not null)
            {
                customKeyError = error;
                RefreshCustomNotes();
                Announce(CustomKeyNote);
                return;
            }

            CustomKeyBox.Clear();
            RefreshCustomKeyState();
            if (host.Current.Engine == TranscriptionEngine.CustomOpenAiCompatible)
            {
                // Re-apply so an engine that failed to start for want of the key starts now.
                var next = host.Current;
                ShowApplyError(next, await host.ApplyAsync(next));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            customKeyError = EngineCopy.Text("custom.key.error.saveFailed");
            RefreshCustomNotes();
            Announce(CustomKeyNote);
        }
    }

    private void OnCustomKeyDeleteClicked(object sender, RoutedEventArgs e)
    {
        InvalidateCustomCheck();
        customServer.DeleteKey();
        customKeyError = null;
        RefreshCustomKeyState();
        RefreshCustomNotes();
        CustomKeyBox.Focus();
    }

    private void ShowCustomResult(string text, Tone tone)
    {
        CustomCheckResult.Text = text;
        CustomCheckResult.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        CustomCheckResult.Foreground = Theme.Brush(palette.HighContrast || tone == Tone.Neutral ? palette.TextMuted : ToneColour(tone));
        if (!string.IsNullOrEmpty(text))
        {
            Announce(CustomCheckResult);
        }
    }

    // ---- Shared ----

    private async Task ApplyAsync(AppSettings next)
    {
        // Disabling the window drops the keyboard focus; remember where it was.
        var focused = FocusedControl();
        Message.Visibility = Visibility.Collapsed;
        Cursor = System.Windows.Input.Cursors.Wait;
        IsEnabled = false;
        try
        {
            ShowApplyError(next, await host.ApplyAsync(next));
        }
        finally
        {
            IsEnabled = true;
            Cursor = null;
            Reload();
            focused?.Focus();
        }
    }

    // An own server without an address or a model, or Gemini without a key, cannot start yet:
    // the card says what is missing, not a startup error.
    internal void ShowApplyError(AppSettings next, string? error)
    {
        var saved = host.Current == next;
        if (saved && ((next.Engine == TranscriptionEngine.CustomOpenAiCompatible && !EngineCopy.IsCustomComplete(next))
            || (next.Engine == TranscriptionEngine.Gemini && !geminiKey.HasKey)))
        {
            error = null;
        }

        ShowMessage(error);
    }

    private void ShowMessage(string? error)
    {
        Message.Text = error ?? string.Empty;
        Message.Foreground = Theme.Brush(ErrorText());
        Message.Visibility = error is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private static System.Windows.Controls.Control? FocusedControl() =>
        Keyboard.FocusedElement switch
        {
            ComboBoxItem item => ItemsControl.ItemsControlFromItemContainer(item),
            System.Windows.Controls.Control control => control,
            _ => null,
        };

    private void ShowKeyResult(string text, Tone tone)
    {
        KeyResult.Text = text;
        KeyResult.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        KeyResult.Foreground = Theme.Brush(palette.HighContrast ? palette.Text : tone == Tone.Neutral ? palette.TextMuted : ToneColour(tone));
        if (!string.IsNullOrEmpty(text))
        {
            Announce(KeyResult);
        }
    }

    private Color ToneColour(Tone tone) => tone switch
    {
        Tone.Good => palette.Success,
        Tone.Warn => palette.Warning,
        Tone.Bad => palette.Error,
        _ => palette.TextMuted,
    };

    private Color ErrorText() => palette.HighContrast ? palette.Text : palette.Error;

    // Screen readers hear a new state or result without moving there.
    private static void Announce(UIElement element)
    {
        if (AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
        {
            UIElementAutomationPeer.CreatePeerForElement(element)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
    }

    // The window grows when an engine with more settings is chosen; it must not grow past the bottom of the screen.
    private void KeepOnScreen()
    {
        if (!IsLoaded || WindowState != WindowState.Normal)
        {
            return;
        }

        var area = SystemParameters.WorkArea;
        if (Top < area.Bottom && Top + ActualHeight > area.Bottom)
        {
            Top = Math.Max(area.Top, area.Bottom - ActualHeight);
        }
    }

    private static void Open(string url)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // No default browser configured: nothing useful to do.
        }
    }

    // The title bar takes the colour of the window, so the window reads as one surface (Windows 11; older systems ignore it).
    private void MatchTitleBar()
    {
        if (palette.HighContrast)
        {
            return;
        }

        var handle = new WindowInteropHelper(this).Handle;
        var enabled = 1;
        _ = NativeMethods.DwmSetWindowAttribute(handle, DwmUseImmersiveDarkMode, ref enabled, sizeof(int));
        var caption = ColorRef(palette.Window);
        _ = NativeMethods.DwmSetWindowAttribute(handle, DwmCaptionColor, ref caption, sizeof(int));
        var text = ColorRef(palette.Text);
        _ = NativeMethods.DwmSetWindowAttribute(handle, DwmTextColor, ref text, sizeof(int));
        var border = ColorRef(palette.CardBorder);
        _ = NativeMethods.DwmSetWindowAttribute(handle, DwmBorderColor, ref border, sizeof(int));
    }

    private static int ColorRef(Color color) => color.R | (color.G << 8) | (color.B << 16);

    private static class NativeMethods
    {
        [DllImport("dwmapi.dll")]
        public static extern int DwmSetWindowAttribute(nint windowHandle, int attribute, ref int value, int size);
    }
}
