using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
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
    string text, TargetLanguage target, Action<string> onPartial, CancellationToken ct);

public partial class QuickTranslateWindow : Window
{
    private readonly SpeechPlayer _speech;
    private readonly QuickTranslateAsync _translate;
    private readonly Action _onClipboardOnly;
    private PasteTarget _previousForeground;
    private string _defaultTargetCode;
    private string? _manualTargetCode;
    private TargetLanguage _target;
    private CancellationTokenSource? _pending;
    private bool _speaking;

    internal QuickTranslateWindow(string defaultTargetCode, SpeechPlayer speech, QuickTranslateAsync translate, Action onClipboardOnly)
    {
        InitializeComponent();
        _speech = speech;
        _translate = translate;
        _onClipboardOnly = onClipboardOnly;
        _defaultTargetCode = defaultTargetCode;
        _target = ResolveTarget();
        InputBox.TextChanged += (_, _) => _ = TranslateAsync(debounce: true);
        Loaded += (_, _) => InputBox.Focus();
        Closed += (_, _) => CancelCurrent();
    }

    internal void Open(PasteTarget previousForeground)
    {
        // Repeating the shortcut inside the palette should retain the original destination.
        if (!IsActive) _previousForeground = previousForeground;
        if (!IsVisible) Show();
        Activate();
        InputBox.Focus();
    }

    internal void SetDefaultTarget(string code)
    {
        if (_defaultTargetCode == code) return;
        _defaultTargetCode = code;
        if (_manualTargetCode is null) _ = TranslateAsync();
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
        var pending = _pending;
        _pending = null;
        pending?.Cancel();
        if (_speaking) _speech.Stop();
        _speaking = false;
    }

    private async Task TranslateAsync(bool debounce = false)
    {
        CancelCurrent();
        _target = ResolveTarget();
        var text = InputBox.Text.Trim();
        Placeholder.Visibility = InputBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearButton.Visibility = InputBox.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ShowNotice(null);
        ShowOutput(string.Empty);
        ErrorPanel.Visibility = Visibility.Collapsed;
        OutputCard.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (text.Length == 0) return;

        OutputScroll.ScrollToTop();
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
            var result = await _translate(text, _target, relay.Offer, request.Token);
            if (_pending != request) return;
            ShowOutput(result.Translation);
            if (result.UnconfirmedEnd) ShowNotice(Loc.T("Popup_Unconfirmed"));
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (TranslationException ex)
        {
            if (_pending != request) return;
            var language = Loc.Instance.Language;
            var message = ErrorText.Message(ex.Error, language);
            if (ErrorText.Hint(ex.Error, language) is { } hint) message += " " + hint;
            ShowError(message);
        }
        catch (Exception ex)
        {
            if (_pending == request) ShowError(Loc.T("App_UnexpectedError", ex.GetType().Name));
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
        switch (e.Key)
        {
            case Key.Escape:
                e.Handled = true;
                Close();
                break;
            case Key.Tab when Keyboard.Modifiers == ModifierKeys.None:
                e.Handled = true;
                CycleTarget();
                break;
            case Key.Enter when Keyboard.Modifiers == ModifierKeys.Control:
                e.Handled = true;
                if (!e.IsRepeat) CopyAndPaste();
                break;
            case Key.Enter when Keyboard.Modifiers == ModifierKeys.None:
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
        if (!CopyTranslation()) return;
        var sequence = NativeMethods.GetClipboardSequenceNumber();
        Close();
        if (!await ClipboardFallback.TryPasteAsync(_previousForeground, sequence)) _onClipboardOnly();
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
