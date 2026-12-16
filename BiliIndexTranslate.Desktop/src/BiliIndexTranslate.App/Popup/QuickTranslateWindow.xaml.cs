using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using BiliIndexTranslate.App.Input;
using BiliIndexTranslate.App.Localization;
using BiliIndexTranslate.App.Native;
using BiliIndexTranslate.Core.Localization;
using BiliIndexTranslate.Core.Settings;
using BiliIndexTranslate.Core.Speech;
using BiliIndexTranslate.Core.Translation;

namespace BiliIndexTranslate.App.Popup;

internal delegate Task<TranslationResult> QuickTranslateAsync(
    string text, TargetLanguage target, QuickTranslateTone tone, Action<string>? onPartial, CancellationToken ct);

public partial class QuickTranslateWindow : Window
{
    private readonly SpeechPlayer _speech;
    private readonly QuickTranslateAsync _translate;
    private readonly Action _onClipboardOnly;
    private QuickTranslateHistory? _history;
    private Func<bool>? _saveHistory;
    private PasteTarget _previousForeground;
    private string _defaultTargetCode;
    private string? _manualTargetCode;
    private TargetLanguage _target;
    private CancellationTokenSource? _pending;
    private CancellationTokenSource? _verification;
    private QuickTranslateTone _tone;
    private bool _speaking;
    private bool _closed;

    internal QuickTranslateWindow(string defaultTargetCode, ApiFormat format, SpeechPlayer speech, QuickTranslateAsync translate, Action onClipboardOnly)
    {
        InitializeComponent();
        _speech = speech;
        _translate = translate;
        _onClipboardOnly = onClipboardOnly;
        _defaultTargetCode = defaultTargetCode;
        ConfigureToneBar(format);
        _target = ResolveTarget();
        InputBox.TextChanged += OnInputChanged;
        RefreshHistory();
        PropertyChangedEventManager.AddHandler(Loc.Instance, OnLanguageChanged, nameof(Loc.Language));
        Loaded += (_, _) => InputBox.Focus();
        Closed += (_, _) =>
        {
            _closed = true;
            PropertyChangedEventManager.RemoveHandler(Loc.Instance, OnLanguageChanged, nameof(Loc.Language));
            CancelCurrent();
        };
    }

    internal void AttachHistory(QuickTranslateHistory history, Func<bool> saveHistory)
    {
        _history = history;
        _saveHistory = saveHistory;
        RefreshHistory();
    }

    private void OnLanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_closed) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnLanguageChanged(sender, e));
            return;
        }
        if (!IsLoaded) return;
        RefreshHistory();
    }

    private void RefreshHistory()
    {
        var count = _history?.Items.Count ?? 0;
        HistoryToggle.Content = count == 0 ? Loc.T("Quick_Recent") : Loc.T("Quick_RecentCount", count);
        ClearHistoryButton.Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
        HistoryEmpty.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (HistoryToggle.IsChecked != true) return;

        static string Preview(string text) => text.ReplaceLineEndings(" ").Replace('\t', ' ');
        HistoryRows.ItemsSource = _history?.Items.Select(item =>
        {
            var source = Preview(item.SourceText);
            var result = Preview(item.Translation);
            var tone = item.Tone switch
            {
                QuickTranslateTone.Natural => Loc.T("Quick_ToneNatural"),
                QuickTranslateTone.Academic => Loc.T("Quick_ToneAcademic"),
                QuickTranslateTone.Concise => Loc.T("Quick_ToneConcise"),
                _ => Loc.T("Quick_ToneDefault"),
            };
            var badge = $"{item.TargetLanguageCode.ToUpperInvariant()} · {tone}";
            return new { Item = item, Source = source, Result = result, Badge = badge, Preview = $"{source} → {result} · {badge}" };
        }).ToArray();
        HistoryScroll.ScrollToTop();
    }

    private void OnHistoryOpened(object sender, RoutedEventArgs e) => RefreshHistory();

    private void HistoryChanged()
    {
        RefreshHistory();
        if (_saveHistory?.Invoke() == false) ShowNotice(Loc.T("Quick_HistorySaveFailed"));
    }

    private void OnClearHistory(object sender, RoutedEventArgs e)
    {
        _history?.Clear();
        HistoryChanged();
        HistoryToggle.Focus();
    }

    private void OnRestoreHistory(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: QuickTranslateHistoryItem item }) return;
        CancelCurrent();
        // Restoring a finished result must not queue either a translation or a back-translation.
        InputBox.TextChanged -= OnInputChanged;
        try { InputBox.Text = item.SourceText; }
        finally { InputBox.TextChanged += OnInputChanged; }
        _manualTargetCode = item.TargetLanguageCode;
        _tone = item.Tone;
        foreach (var option in ToneBar.Children.OfType<RadioButton>())
            if (Equals(option.Tag, _tone)) option.IsChecked = true;
        PrepareOutput();
        ShowOutput(item.Translation);
        HistoryToggle.IsChecked = false;
        InputBox.Focus();
        InputBox.CaretIndex = InputBox.Text.Length;
    }

    private void OnInputChanged(object sender, TextChangedEventArgs e) => _ = TranslateAsync(debounce: true);

    internal void Open(PasteTarget previousForeground)
    {
        // Repeating the shortcut inside the palette should retain the original destination.
        if (previousForeground.IsValid && previousForeground.Handle != new WindowInteropHelper(this).Handle)
            _previousForeground = previousForeground;
        if (!IsVisible)
        {
            CardEntrance.Play(this, Root);
            Show();
        }
        Activate();
        InputBox.Focus();
    }

    internal void ApplySettings(string code, ApiFormat format)
    {
        if (_closed || !IsLoaded) return;
        _defaultTargetCode = code;
        ConfigureToneBar(format);
        _ = TranslateAsync();
    }

    private void ConfigureToneBar(ApiFormat format)
    {
        ToneBar.IsEnabled = format == ApiFormat.OpenAi;
        ToolTipService.SetIsEnabled(ToneBar, !ToneBar.IsEnabled);
        if (ToneBar.IsEnabled) return;
        DefaultTone.IsChecked = true;
        _tone = QuickTranslateTone.Default;
    }

    private void OnToneClick(object sender, RoutedEventArgs e)
    {
        InputBox.Focus();
        var tone = (QuickTranslateTone)((RadioButton)sender).Tag;
        if (tone == _tone) return;
        _tone = tone;
        _ = TranslateAsync();
    }

    private TargetLanguage ResolveTarget()
    {
        var direction = QuickTranslateDirection.Resolve(InputBox.Text, _defaultTargetCode, _manualTargetCode);
        TargetText.Text = direction.Target.DisplayName;
        AutomationProperties.SetName(DirectionButton, direction.Target.DisplayName);
        Loc.Bind(DirectionMode, TextBlock.TextProperty, direction.IsManual ? "Quick_Manual" : "Quick_Auto");
        AutoButton.Visibility = direction.IsManual ? Visibility.Visible : Visibility.Collapsed;
        return direction.Target;
    }

    private void CancelCurrent()
    {
        CancelVerification();
        var pending = _pending;
        _pending = null;
        pending?.Cancel();
        if (_speaking) _speech.Stop();
        _speaking = false;
    }

    private string PrepareOutput()
    {
        _target = ResolveTarget();
        var text = InputBox.Text.Trim();
        Placeholder.Visibility = InputBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearButton.Visibility = InputBox.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ShowNotice(null);
        ShowOutput(string.Empty);
        ErrorPanel.Visibility = Visibility.Collapsed;
        OutputCard.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        LoadingDots.Visibility = Visibility.Collapsed;
        OutputScroll.ScrollToTop();
        return text;
    }

    private async Task TranslateAsync(bool debounce = false)
    {
        CancelCurrent();
        var text = PrepareOutput();
        if (text.Length == 0) return;
        var tone = ToneBar.IsEnabled ? _tone : QuickTranslateTone.Default;
        LoadingDots.Visibility = Visibility.Visible;
        using var request = new CancellationTokenSource();
        _pending = request;
        // Partials arrive off-thread. A queued update must never replace a newer request or the final text.
        var relay = new LatestValueRelay<string>(a => Dispatcher.BeginInvoke(DispatcherPriority.Background, a),
            partial => { if (_pending == request) ShowOutput(partial); });
        try
        {
            if (debounce) await Task.Delay(350, request.Token);
            request.Token.ThrowIfCancellationRequested();
            var result = await _translate(text, _target, tone, relay.Offer, request.Token);
            if (_pending != request) return;
            ShowOutput(result.Translation);
            if (result.UnconfirmedEnd) ShowNotice(Loc.T("Popup_Unconfirmed"));
            else if (!string.IsNullOrWhiteSpace(result.Translation))
            {
                _history ??= new QuickTranslateHistory();
                _history.Add(text, result.Translation, _target.Code, tone, DateTimeOffset.UtcNow);
                HistoryChanged();
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { return; }
        catch (TranslationException ex)
        {
            if (_pending != request) return;
            var language = Loc.Instance.Language;
            var message = ErrorText.Message(ex.Error, language);
            if (ErrorText.Hint(ex.Error, language) is { } hint) message += " " + hint;
            ShowError(message);
            return;
        }
        catch (Exception ex)
        {
            if (_pending == request) ShowError(Loc.T("App_UnexpectedError", ex.GetType().Name));
            return;
        }
        finally
        {
            relay.Clear();
            if (_pending == request)
            {
                _pending = null;
                LoadingDots.Visibility = Visibility.Collapsed;
            }
        }
        _ = VerifyAsync();
    }

    private void OnVerificationChanged(object sender, RoutedEventArgs e)
    {
        InputBox.Focus();
        if (BackTranslateButton.IsChecked == true) _ = VerifyAsync();
        else CancelVerification();
    }

    private void CancelVerification()
    {
        var request = _verification;
        _verification = null;
        request?.Cancel();
        VerificationStrip.Visibility = Visibility.Collapsed;
        VerificationText.Text = string.Empty;
    }

    private async Task VerifyAsync()
    {
        if (BackTranslateButton.IsChecked != true || _pending is not null || _verification is not null ||
            ErrorPanel.Visibility == Visibility.Visible || string.IsNullOrWhiteSpace(OutputText.Text)) return;

        var target = QuickTranslateTonePolicy.BuildBackTranslationTarget(InputBox.Text, _target, _defaultTargetCode);
        using var request = new CancellationTokenSource();
        _verification = request;
        VerificationText.Text = Loc.T("Popup_Translating");
        VerificationStrip.Visibility = Visibility.Visible;
        try
        {
            // Verify the finished text in a neutral register, without streaming into the main result.
            var result = await _translate(OutputText.Text, target, QuickTranslateTone.Default, null, request.Token);
            if (_verification == request) VerificationText.Text = result.Translation;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception)
        {
            if (_verification == request) VerificationText.Text = Loc.T("Quick_BackTranslateFailed");
        }
        finally
        {
            if (_verification == request) _verification = null;
        }
    }

    private void ShowOutput(string text)
    {
        OutputText.Text = text;
        var hasText = !string.IsNullOrWhiteSpace(text);
        OutputText.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
        PasteButton.IsEnabled = CopyButton.IsEnabled = SpeakButton.IsEnabled = hasText;
    }

    private void ShowError(string message)
    {
        ErrorTextBlock.Text = message;
        ErrorPanel.Visibility = Visibility.Visible;
        OutputScroll.ScrollToBottom();
    }

    private void ShowNotice(string? message)
    {
        Notice.Text = message;
        Notice.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
        KeyHint.Visibility = message is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnPaletteKeyDown(object sender, KeyEventArgs e)
    {
        var inHistory = HistoryTray.IsKeyboardFocusWithin || HistoryToggle.IsKeyboardFocused;
        switch (e.Key)
        {
            case Key.Escape:
                e.Handled = true;
                if (HistoryToggle.IsChecked == true)
                {
                    HistoryToggle.IsChecked = false;
                    InputBox.Focus();
                }
                else Close();
                break;
            case Key.Tab when Keyboard.Modifiers == ModifierKeys.None && HistoryToggle.IsKeyboardFocused && HistoryRows.HasItems && HistoryTray.IsVisible:
                e.Handled = HistoryRows.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
                break;
            case Key.Tab when Keyboard.Modifiers == ModifierKeys.None && !inHistory:
                e.Handled = true;
                CycleTarget();
                break;
            case Key.B when Keyboard.Modifiers == ModifierKeys.Control:
                e.Handled = true;
                if (!e.IsRepeat) BackTranslateButton.IsChecked = BackTranslateButton.IsChecked != true;
                break;
            case Key.Enter when Keyboard.Modifiers == ModifierKeys.Control:
                e.Handled = true;
                if (!e.IsRepeat) CopyAndPaste();
                break;
            case Key.Enter when Keyboard.Modifiers == ModifierKeys.None && !inHistory:
                e.Handled = true;
                if (!e.IsRepeat) _ = TranslateAsync();
                break;
            // Shift+Enter is handled by the multiline editor. Leave IME composition to WPF.
        }
    }

    private void CycleTarget()
    {
        _manualTargetCode = QuickTranslateDirection.NextTarget(_target.Code).Code;
        InputBox.Focus();
        _ = TranslateAsync();
    }

    private void OnReset(object sender, RoutedEventArgs e)
    {
        _manualTargetCode = null;
        InputBox.Focus();
        _ = TranslateAsync();
    }

    private void OnClear(object sender, RoutedEventArgs e)
    {
        InputBox.Clear();
        InputBox.Focus();
    }

    private void OnSpeak(object sender, RoutedEventArgs e)
    {
        var language = SpeechLanguage.Guess(OutputText.Text, _target.Code);
        var result = _speech.TrySpeak(OutputText.Text, language, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
        _speaking = result == SpeakResult.Started;
        ShowNotice(_speaking ? null : SpeechMessages.For(result, language));
        InputBox.Focus();
    }

    private bool CopyTranslation()
    {
        if (!CopyButton.IsEnabled) return false;
        // Keep explicit copies out of Windows clipboard history and cloud sync as well.
        if (ClipboardFallback.TryRestoreText(OutputText.Text)) return true;
        ShowNotice(Loc.T("Popup_ClipboardBusy"));
        return false;
    }

    private void OnCopy(object sender, RoutedEventArgs e)
    {
        if (CopyTranslation()) ShowNotice(Loc.T("Popup_Copied"));
        InputBox.Focus();
    }

    private async void CopyAndPaste()
    {
        if (!PasteButton.IsEnabled) return;
        try
        {
            var previous = ClipboardFallback.ReadText();
            var translation = OutputText.Text;
            if (!CopyTranslation()) return;
            var sequence = NativeMethods.GetClipboardSequenceNumber();
            Close();
            if (sequence == 0 || !await ClipboardFallback.TryPasteAsync(_previousForeground, sequence))
            {
                _onClipboardOnly();
                return;
            }

            if (previous is null || previous == translation) return;
            await Task.Delay(220);
            // Reading delayed clipboard data can itself change the sequence.
            if (NativeMethods.GetClipboardSequenceNumber() != sequence || ClipboardFallback.ReadText() != translation ||
                NativeMethods.GetClipboardSequenceNumber() != sequence) return;
            ClipboardFallback.TryRestoreText(previous);
        }
        catch (COMException)
        {
            // A busy clipboard must never trigger a delayed restore over a newer copy.
            if (!_closed) ShowNotice(Loc.T("Popup_ClipboardBusy"));
        }
    }

    private void OnHeaderMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void OnCycle(object sender, RoutedEventArgs e) => CycleTarget();
    private void OnCopyPaste(object sender, RoutedEventArgs e) => CopyAndPaste();
    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
    private void OnRetry(object sender, RoutedEventArgs e)
    {
        InputBox.Focus();
        _ = TranslateAsync();
    }
}
