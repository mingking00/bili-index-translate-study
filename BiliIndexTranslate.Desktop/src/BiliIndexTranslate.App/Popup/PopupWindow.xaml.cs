using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BiliIndexTranslate.App.Native;
using BiliIndexTranslate.App.Vocabulary;
using BiliIndexTranslate.Core.ContextExplain;
using BiliIndexTranslate.Core.Geometry;
using BiliIndexTranslate.Core.Localization;
using BiliIndexTranslate.Core.Selection;
using BiliIndexTranslate.Core.Translation;
using BiliIndexTranslate.Core.Vision;
using BiliIndexTranslate.App.Localization;

namespace BiliIndexTranslate.App.Popup;

/// <summary>
/// The reading card stays non-activating except during explicit inline glossary editing.
/// </summary>
public partial class PopupWindow : Window, IPopupSurface
{
    /// <summary>Logical margin around the card reserved for the shadow (matches Root.Margin in XAML).</summary>
    public const double ShadowMarginLogical = 14;

    /// <summary>Default visibility duration for full-width actionable notices (e.g. missing TTS voice).</summary>
    public const int NoticeDurationMs = 5000;

    private const int ShortFlashMs = 1500;
    private const double ParagraphFontSize = 15;
    private const double CompactFontSize = 20;
    private const double OriginalFontSize = 12.5;

    private readonly TransientCaption _caption = new();
    private readonly DispatcherTimer _captionTimer = new() { Interval = TimeSpan.FromMilliseconds(ShortFlashMs) };
    private int _captionFlashGen;

    private readonly TransientCaption _notice = new();
    private readonly DispatcherTimer _noticeTimer = new() { Interval = TimeSpan.FromMilliseconds(NoticeDurationMs) };
    private int _noticeGen;

    private double _textScale = 1.0;
    private double _maxBodyHeight = 320;
    private ReadingLayout _layout = ReadingLayout.Paragraph;
    private bool _showOriginal;
    private bool _showSnipOriginal;
    private SmartExtractResult? _smartExtract;
    private bool _dragging;
    private Point _dragStart;
    private PxPoint _dragOrigin;

    public PopupWindow()
    {
        InitializeComponent();
        _captionTimer.Tick += OnCaptionTimerTick;
        _noticeTimer.Tick += OnNoticeTimerTick;
        Card.MouseEnter += (_, _) => SetControlsVisible(true);
        Card.MouseLeave += (_, _) => SetControlsVisible(IsPinned);
        Card.MouseLeftButtonDown += OnCardMouseDown;
        Card.MouseMove += OnCardMouseMove;
        Card.MouseLeftButtonUp += OnCardMouseUp;
        IsVisibleChanged += (_, _) => { if (!IsVisible) ResetGlossary(); };
    }

    internal event Action? TranslationReady;
    internal event Action<string, string?>? GlossaryEditRequested;
    public event Action? CopyRequested;
    public event Action? PinRequested;
    public event Action? CloseRequested;
    public event Action? RetryRequested;
    public event Action? RereadRequested;
    public event Action? SettingsRequested;
    public event Action? StudyRequested;
    public event Action? DeepReadRequested;
    public event Action<int, bool>? DeepReadTokenPicked;
    public event Action? DeepReadConfirmRequested;
    public event Action? DeepReadClosed;
    public event Action<int>? DeepReadEvidenceClicked;
    public event Action? DeepReadSaveRequested;
    public event Action<bool>? DeepReadSpeakRequested;
    /// <summary>Raised by the speaker button; the argument is true for Shift+click (slow).</summary>
    public event Action<bool>? SpeakRequested;
    public event Action<bool>? OriginalToggled;
    /// <summary>Raised after a pinned card has been dragged to a new place.</summary>
    public event Action? Moved;

    public IntPtr Hwnd { get; private set; }
    public bool IsPinned { get; private set; }
    public bool HasBeenDragged { get; private set; }
    public string? CurrentTranslation { get; private set; }
    public string? CurrentSource { get; private set; }
    public bool DeepReadAvailable { get; set; }

    /// <summary>What the star talks to; set by the presenter.</summary>
    internal VocabularyCardActions? VocabularyActions { get; set; }

    public void EnsureHandle()
    {
        if (Hwnd != IntPtr.Zero) return;
        var helper = new WindowInteropHelper(this);
        Hwnd = helper.EnsureHandle();
        ApplyActivationStyle(editing: IsGlossaryEditing);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        Hwnd = new WindowInteropHelper(this).Handle;
        ApplyActivationStyle(editing: IsGlossaryEditing);
        if (PresentationSource.FromVisual(this) is HwndSource source) source.AddHook(WndProc);
    }

    private void ApplyActivationStyle(bool editing)
    {
        if (Hwnd == IntPtr.Zero) return;
        var ex = NativeMethods.GetWindowLongPtrW(Hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        ex |= NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_TOPMOST;
        ex = editing ? ex & ~(long)NativeMethods.WS_EX_NOACTIVATE : ex | NativeMethods.WS_EX_NOACTIVATE;
        NativeMethods.SetWindowLongPtrW(Hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(ex));
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_MOUSEACTIVATE && !IsGlossaryEditing)
        {
            handled = true;
            return new IntPtr(NativeMethods.MA_NOACTIVATE);
        }
        return IntPtr.Zero;
    }

    // ---- content states ----------------------------------------------------------------------

    public void SetSnipThumbnail(BitmapSource? thumbnail)
    {
        SnipThumbnail.Source = thumbnail;
        SnipThumbnailFrame.Visibility = thumbnail is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SetSmartExtract(SmartExtractResult? result)
    {
        _smartExtract = result;
        SmartExtractButton.Visibility = result is null ? Visibility.Collapsed : Visibility.Visible;
        if (result is null) return;
        var key = result.Kind == SmartExtractKind.Formula ? "Popup_CopyFormula" : "Popup_CopyCode";
        Loc.Bind(SmartExtractButton, ContentControl.ContentProperty, key);
        Loc.Bind(SmartExtractButton, AutomationProperties.NameProperty, key);
    }

    public void ShowLoading(SelectionSnapshot snapshot, string? caption, BitmapSource? thumbnail = null)
    {
        SetSnipThumbnail(thumbnail);
        SetSnipOriginal(snapshot.Origin == SelectionOrigin.ScreenSnip);
        SetSmartExtract(null);
        CurrentSource = snapshot.Text;
        CurrentTranslation = null;
        ResetGlossary();
        ClearEcho();
        _layout = ReadingLayoutClassifier.Classify(snapshot.Text, null);
        SelectionBar.Visibility = Visibility.Collapsed;
        LoadingPanel.Visibility = Visibility.Visible;
        ErrorPanel.Visibility = Visibility.Collapsed;
        BodyScroll.Visibility = Visibility.Collapsed;
        OriginalPanel.Visibility = Visibility.Collapsed;
        Footer.Visibility = IsPinned ? Visibility.Visible : Visibility.Collapsed;
        StudyButton.Visibility = Visibility.Collapsed;
        DeepReadButton.Visibility = Visibility.Collapsed;
        DeepReadPanel.Visibility = Visibility.Collapsed;
        ApplyBodyHeightBudget();
        SpeakButton.Visibility = Visibility.Collapsed;
        SaveWordButton.Visibility = Visibility.Collapsed;
        SetStudyOpen(false);
        ClearNotice();
        SetCaption(caption);
        CopyButton.IsEnabled = false;
        PinButton.IsEnabled = IsPinned;
        AutomationProperties.SetName(TranslationText, string.Empty);
        StartLoadingPulse();
        ApplyTypography();
    }

    /// <param name="partial">The text is still being generated: copy and pin stay off and the study card is hidden until the final call.</param>
    public void ShowTranslation(SelectionSnapshot snapshot, string translation, string? caption, bool partial = false)
    {
        StopLoadingPulse();
        var hasSource = !string.IsNullOrWhiteSpace(snapshot.Text);
        CurrentSource = hasSource ? snapshot.Text : null;
        CurrentTranslation = partial ? null : translation;
        if (snapshot.Origin != SelectionOrigin.ScreenSnip)
        {
            SetSnipThumbnail(null);
            SetSnipOriginal(false);
        }
        SetSmartExtract(partial ? null : VisionSmartExtract.TryExtract(CurrentSource, CurrentTranslation));
        ResetGlossary();
        ClearEcho();
        if (!partial && hasSource) RefreshEcho();
        _layout = ReadingLayoutClassifier.Classify(hasSource ? snapshot.Text : translation, translation);
        // The element's UIA Name is the translation itself (what a screen reader reads); the label "Translation" is its HelpText (XAML).
        AutomationProperties.SetName(TranslationText, translation);
        LoadingPanel.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Collapsed;
        BodyScroll.Visibility = Visibility.Visible;
        if (!partial)
        {
            BodyScroll.ScrollToTop();
            ShowSelectionCount(snapshot);
        }
        Footer.Visibility = Visibility.Visible;
        StudyButton.Visibility = hasSource && !partial ? Visibility.Visible : Visibility.Collapsed;
        DeepReadButton.Visibility = hasSource && !partial && DeepReadAvailable ? Visibility.Visible : Visibility.Collapsed;
        if (!partial)
        {
            DeepReadPanel.Visibility = Visibility.Collapsed;
            ApplyBodyHeightBudget();
        }
        SpeakButton.Visibility = StudyButton.Visibility;
        SaveWordButton.Visibility = hasSource && !partial ? Visibility.Visible : Visibility.Collapsed;
        if (hasSource && !partial) RefreshVocabularyStar();
        ClearNotice();
        SetCaption(caption);
        CopyButton.IsEnabled = !partial;
        PinButton.IsEnabled = IsPinned || !partial;
        OriginalPanel.Visibility = (_showOriginal || _showSnipOriginal) && (hasSource || SnipThumbnail.Source is not null)
            ? Visibility.Visible
            : Visibility.Collapsed;
        RenderReadingText(translation);
        ApplyTypography();
        // Screen readers hear only the finished translation, never each streamed partial.
        if (!partial)
        {
            TranslationReady?.Invoke();
            RaiseLiveRegionChanged(TranslationText);
        }
    }

    /// <summary>
    /// Tells UI Automation clients (screen readers) that a live-region element changed. The card never takes focus, so
    /// without this event the LiveSetting alone makes nothing announce. Only when a client listens, to avoid creating peers for nothing.
    /// </summary>
    private static void RaiseLiveRegionChanged(UIElement element)
    {
        if (!AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged)) return;
        var peer = UIElementAutomationPeer.FromElement(element) ?? UIElementAutomationPeer.CreatePeerForElement(element);
        peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    public void ShowError(SelectionSnapshot snapshot, TranslationError error, string? caption)
    {
        StopLoadingPulse();
        SetSnipOriginal(false);
        SetSnipThumbnail(null);
        SetSmartExtract(null);
        CurrentSource = snapshot.Text;
        CurrentTranslation = null;
        ResetGlossary();
        ClearEcho();
        _layout = ReadingLayout.Paragraph;
        ErrorTitle.Text = error.Kind switch
        {
            TranslationErrorKind.Timeout => Loc.T("Error_Timeout"),
            TranslationErrorKind.Network => Loc.T("Error_Network"),
            TranslationErrorKind.Configuration => Loc.T("Error_Configuration"),
            TranslationErrorKind.EmptyResult => Loc.T("Error_Empty"),
            TranslationErrorKind.InvalidResponse => Loc.T("Error_Invalid"),
            _ => Loc.T("Popup_Failed"),
        };
        var incomplete = error.TextKey == "Err_IncompleteTranslation";
        var hint = incomplete ? null : ErrorText.Hint(error, Loc.Instance.Language);
        ErrorMessage.Text = ErrorText.Message(error, Loc.Instance.Language);
        ErrorHint.Text = hint ?? string.Empty;
        ErrorHint.Visibility = string.IsNullOrEmpty(hint) ? Visibility.Collapsed : Visibility.Visible;
        LoadingPanel.Visibility = Visibility.Collapsed;
        // Leave already rendered partial text readable beneath the error. Copy/save remain disabled.
        if (!incomplete) BodyScroll.Visibility = Visibility.Collapsed;
        OriginalPanel.Visibility = Visibility.Collapsed;
        SelectionBar.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Visible;
        Footer.Visibility = Visibility.Visible;
        StudyButton.Visibility = Visibility.Collapsed;
        DeepReadButton.Visibility = Visibility.Collapsed;
        DeepReadPanel.Visibility = Visibility.Collapsed;
        ApplyBodyHeightBudget();
        SpeakButton.Visibility = Visibility.Collapsed;
        SaveWordButton.Visibility = Visibility.Collapsed;
        SetStudyOpen(false);
        ClearNotice();
        SetCaption(caption);
        CopyButton.IsEnabled = false;
        PinButton.IsEnabled = IsPinned;
        ApplyTypography();
        RaiseLiveRegionChanged(ErrorMessage);
    }

    private void ShowSelectionCount(SelectionSnapshot snapshot)
    {
        SelectionBar.Visibility = snapshot.Origin is SelectionOrigin.UiAutomation or SelectionOrigin.Clipboard
            ? Visibility.Visible : Visibility.Collapsed;
        if (SelectionBar.Visibility != Visibility.Visible) return;
        RereadButton.Visibility = !IsPinned && snapshot.Origin == SelectionOrigin.UiAutomation
            ? Visibility.Visible : Visibility.Collapsed;
        var text = snapshot.Text.Trim();
        SelectionCount.Text = SelectionSummary.EnglishWords(text) switch
        {
            0 => Loc.T("Popup_Chars", text.Length),
            1 => Loc.T(snapshot.ShortRead ? "Popup_ShortRead" : "Popup_OneWord"),
            var n => Loc.T("Popup_Words", n),
        };
    }

    // A snip starts expanded without changing the user's preference for ordinary selections.
    private void SetSnipOriginal(bool expanded)
    {
        if (_showSnipOriginal == expanded) return;
        _showSnipOriginal = expanded;
        UpdateOriginalButton();
    }

    private void UpdateOriginalButton()
    {
        var expanded = _showOriginal || _showSnipOriginal;
        var key = expanded ? "Popup_HideOriginal" : "Popup_ShowOriginal";
        Loc.Bind(OriginalButton, FrameworkElement.ToolTipProperty, key);
        Loc.Bind(OriginalButton, AutomationProperties.NameProperty, key);
        OriginalButton.SetResourceReference(ForegroundProperty, expanded ? "Popup.Accent" : "Popup.TextSecondary");
    }

    public void SetShowOriginal(bool show)
    {
        _showOriginal = show;
        _showSnipOriginal = false;
        UpdateOriginalButton();
        if (BodyScroll.Visibility == Visibility.Visible)
        {
            OriginalPanel.Visibility = show && (CurrentSource is not null || SnipThumbnail.Source is not null) ? Visibility.Visible : Visibility.Collapsed;
            if (CurrentTranslation is not null) RenderReadingText(CurrentTranslation);
        }
    }

    public void SetStudyOpen(bool open)
    {
        StudyButton.Background = open ? (Brush)FindResource("Popup.AccentSoft") : Brushes.Transparent;
        StudyButton.BorderBrush = open ? (Brush)FindResource("Popup.Accent") : (Brush)FindResource("Popup.Border");
        StudyButton.Foreground = open ? (Brush)FindResource("Popup.Accent") : (Brush)FindResource("Popup.TextSecondary");
    }

    public void SetPinned(bool pinned)
    {
        IsPinned = pinned;
        PinButton.Content = pinned ? "\uE77A" : "\uE718";
        Loc.Bind(PinButton, FrameworkElement.ToolTipProperty, pinned ? "Popup_Unpin" : "Popup_Pin");
        PinButton.IsEnabled = true;
        Card.SetResourceReference(Border.BorderBrushProperty, pinned ? "Popup.PinnedBorder" : "Popup.Border");
        Card.Cursor = pinned ? Cursors.SizeAll : null;
        if (pinned)
        {
            RereadButton.Visibility = Visibility.Collapsed;
            SetCaption(Loc.T("Popup_PinnedCaption"));
            SetControlsVisible(true);
        }
    }

    /// <summary>Applies the per-monitor size limits; values are logical units for this window's DPI.</summary>
    public void SetSizeLimits(double maxCardWidth, double maxBodyHeight)
    {
        Card.MaxWidth = Math.Max(120, maxCardWidth);
        _maxBodyHeight = Math.Max(48, maxBodyHeight);
        ApplyBodyHeightBudget();
    }

    private void OnGlossarySizeChanged(object sender, SizeChangedEventArgs e) => ApplyBodyHeightBudget();

    private void OnEchoSizeChanged(object sender, SizeChangedEventArgs e) => ApplyBodyHeightBudget();

    private void ApplyBodyHeightBudget()
    {
        var remaining = Math.Max(48, _maxBodyHeight - GlossarySection.ActualHeight);
        if (EchoScroll.Visibility == Visibility.Visible)
        {
            var reserve = DeepReadPanel.Visibility == Visibility.Visible ? 130 : 48;
            EchoScroll.MaxHeight = Math.Clamp(remaining - reserve, 48, 195);
            remaining = Math.Max(48, remaining - EchoScroll.ActualHeight);
        }
        if (DeepReadPanel.Visibility == Visibility.Visible)
        {
            var (translationMax, deepReadMax, tokensMax) = PopupPlacer.SplitDeepReadBodyHeights(remaining);
            BodyScroll.MaxHeight = translationMax;
            DeepReadScroll.MaxHeight = deepReadMax;
            DeepReadTokensScroll.MaxHeight = tokensMax;
        }
        else
        {
            BodyScroll.MaxHeight = remaining;
        }
    }

    public void ApplyTextScale(double scale)
    {
        _textScale = Math.Clamp(scale, 0.8, 1.6);
        ApplyTypography();
    }

    public double TextScale => _textScale;

    private void ApplyTypography()
    {
        var compact = _layout == ReadingLayout.Compact;
        var body = (compact ? CompactFontSize : ParagraphFontSize) * _textScale;
        TranslationText.FontSize = body;
        TranslationText.LineHeight = Math.Round(body * (compact ? 1.35 : 1.65));
        TranslationText.FontWeight = compact ? FontWeights.Medium : FontWeights.Normal;
        TranslationText.Margin = compact ? new Thickness(2, 0, 2, 0) : new Thickness(0, 2, 2, 2);
        OriginalText.FontSize = OriginalFontSize * _textScale;
        OriginalText.LineHeight = Math.Round(OriginalFontSize * _textScale * 1.55);
        CardGrid.Margin = compact ? new Thickness(14, 9, 14, 6) : new Thickness(16, 12, 16, 8);
        Footer.Margin = compact ? new Thickness(0, 2, 0, 0) : new Thickness(0, 8, 0, 0);
    }

    // ---- interaction -----------------------------------------------------------------------------

    public void ScrollBy(int wheelDelta)
    {
        var lines = -wheelDelta / 120.0 * 3;
        if (EchoScroll.IsMouseOver && EchoScroll.ScrollableHeight > 0)
        {
            EchoScroll.ScrollToVerticalOffset(EchoScroll.VerticalOffset + lines * 20);
            return;
        }
        if (DeepReadPanel.Visibility == Visibility.Visible)
        {
            if (DeepReadTokensScroll.IsMouseOver && DeepReadTokensScroll.ScrollableHeight > 0)
            {
                DeepReadTokensScroll.ScrollToVerticalOffset(DeepReadTokensScroll.VerticalOffset + lines * 20);
                return;
            }
            if (DeepReadScroll.IsMouseOver && DeepReadScroll.ScrollableHeight > 0)
            {
                DeepReadScroll.ScrollToVerticalOffset(DeepReadScroll.VerticalOffset + lines * 20);
                return;
            }
        }
        if (BodyScroll.Visibility != Visibility.Visible) return;
        BodyScroll.ScrollToVerticalOffset(BodyScroll.VerticalOffset + lines * TranslationText.LineHeight);
    }

    public bool CanScroll =>
        (EchoScroll.Visibility == Visibility.Visible && EchoScroll.ScrollableHeight > 0) ||
        (BodyScroll.Visibility == Visibility.Visible && BodyScroll.ScrollableHeight > 0) ||
        (DeepReadPanel.Visibility == Visibility.Visible && (DeepReadScroll.ScrollableHeight > 0 || DeepReadTokensScroll.ScrollableHeight > 0));

    private void SetControlsVisible(bool visible)
    {
        var target = visible ? 1.0 : 0.0;
        if (CardEntrance.Enabled)
            Controls.BeginAnimation(OpacityProperty, new DoubleAnimation(target, TimeSpan.FromMilliseconds(120)) { EasingFunction = new QuadraticEase() });
        else
        {
            Controls.BeginAnimation(OpacityProperty, null);
            Controls.Opacity = target;
        }
    }

    public void FadeIn() => CardEntrance.Play(this, Root);

    public void ResetOpacity()
    {
        BeginAnimation(OpacityProperty, null);
        Opacity = 0;
    }

    private void StartLoadingPulse()
    {
        if (!CardEntrance.Enabled) { LoadingDots.Opacity = 0.7; return; }
        var pulse = new DoubleAnimation(0.35, 0.9, TimeSpan.FromMilliseconds(700)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever };
        LoadingDots.BeginAnimation(OpacityProperty, pulse);
    }

    private void StopLoadingPulse()
    {
        LoadingDots.BeginAnimation(OpacityProperty, null);
        LoadingDots.Opacity = 0.7;
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        CopyRequested?.Invoke();
        CopyText(CurrentTranslation);
    }

    private void OnSmartExtractClick(object sender, RoutedEventArgs e) => CopyText(_smartExtract?.Content);

    private void CopyText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        try
        {
            Clipboard.SetDataObject(text, true);
            FlashCaption(Loc.T("Popup_Copied"));
        }
        catch (Exception)
        {
            FlashCaption(Loc.T("Popup_ClipboardBusy"));
        }
    }

    internal void SetCaption(string? text)
    {
        _captionTimer.Stop();
        Caption.Text = _caption.SetBase(text);
    }

    internal void FlashCaption(string text)
    {
        _captionFlashGen = _caption.Flash(text);
        Caption.Text = _caption.Current;
        _captionTimer.Stop();
        _captionTimer.Interval = TimeSpan.FromMilliseconds(ShortFlashMs);
        _captionTimer.Start();
    }

    private void OnCaptionTimerTick(object? sender, EventArgs e)
    {
        _captionTimer.Stop();
        if (_caption.Expire(_captionFlashGen))
            Caption.Text = _caption.Current;
    }

    /// <summary>
    /// Shows a full-width, wrapped notice strip below the footer (for actionable messages such as a missing TTS voice).
    /// Constrains the notice width to the card's current content width so short cards do not jump horizontally.
    /// </summary>
    public void ShowNotice(string text, int durationMs = NoticeDurationMs)
    {
        const double iconColumnDip = 18;
        var cardMax = double.IsFinite(Card.MaxWidth) ? Card.MaxWidth : 440;
        var maxNotice = Math.Max(80, cardMax - CardGrid.Margin.Left - CardGrid.Margin.Right - 2 - iconColumnDip);
        var current = CardGrid.ActualWidth > 0 ? CardGrid.ActualWidth - iconColumnDip : maxNotice;
        var minNotice = Math.Min(180, maxNotice);
        NoticeText.MaxWidth = Math.Clamp(current, minNotice, maxNotice);

        _noticeGen = _notice.Flash(text);
        NoticeText.Text = _notice.Current;
        AutomationProperties.SetName(NoticeText, _notice.Current);
        NoticeBanner.Visibility = Visibility.Visible;

        _noticeTimer.Stop();
        _noticeTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(500, durationMs));
        _noticeTimer.Start();
        RaiseLiveRegionChanged(NoticeText);
    }

    /// <summary>Hides any active notice strip and cancels its timer.</summary>
    public void ClearNotice()
    {
        _noticeTimer.Stop();
        _notice.ClearFlash();
        NoticeBanner.Visibility = Visibility.Collapsed;
        NoticeText.Text = string.Empty;
        AutomationProperties.SetName(NoticeText, string.Empty);
    }

    /// <summary>Stops active flash/notice timers and restores the steady card footer (called on hide/close).</summary>
    public void ClearTransientMessages()
    {
        ClearNotice();
        _captionTimer.Stop();
        if (_caption.ClearFlash())
            Caption.Text = _caption.Current;
    }

    private void OnNoticeTimerTick(object? sender, EventArgs e)
    {
        _noticeTimer.Stop();
        if (_notice.Expire(_noticeGen))
        {
            NoticeBanner.Visibility = Visibility.Collapsed;
            NoticeText.Text = string.Empty;
            AutomationProperties.SetName(NoticeText, string.Empty);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _captionTimer.Stop();
        _noticeTimer.Stop();
        SetSnipThumbnail(null);
        SetSmartExtract(null);
        base.OnClosed(e);
    }

    private void OnPinClick(object sender, RoutedEventArgs e)
    {
        if (IsPinned) CloseRequested?.Invoke();
        else PinRequested?.Invoke();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
    private void OnRereadClick(object sender, RoutedEventArgs e) => RereadRequested?.Invoke();
    private void OnRetryClick(object sender, RoutedEventArgs e) => RetryRequested?.Invoke();
    private void OnSettingsClick(object sender, RoutedEventArgs e) => SettingsRequested?.Invoke();
    private void OnSpeakClick(object sender, RoutedEventArgs e)
        => SpeakRequested?.Invoke((Keyboard.Modifiers & ModifierKeys.Shift) != 0);

    private void OnStudyClick(object sender, RoutedEventArgs e) => StudyRequested?.Invoke();

    private void OnDeepReadClick(object sender, RoutedEventArgs e) => DeepReadRequested?.Invoke();

    private void OnDeepReadCloseClick(object sender, RoutedEventArgs e) => DeepReadClosed?.Invoke();

    private void OnDeepReadConfirmClick(object sender, RoutedEventArgs e) => DeepReadConfirmRequested?.Invoke();

    private void OnDeepReadSaveClick(object sender, RoutedEventArgs e) => DeepReadSaveRequested?.Invoke();

    private void OnDeepReadSpeakClick(object sender, RoutedEventArgs e)
        => DeepReadSpeakRequested?.Invoke((Keyboard.Modifiers & ModifierKeys.Shift) != 0);

    private Style ChipStyle(bool selected) => (Style)FindResource(selected ? "DeepReadActiveChip" : "DeepReadChip");

    private GlossaryEntry? _exactRule;
    private IntPtr _previousForeground;
    internal bool IsGlossaryEditing => GlossaryEditorPanel.Visibility == Visibility.Visible;

    public void SetGlossaryState(IReadOnlyList<GlossaryEntry>? hits, bool canQuickLock, GlossaryEntry? exactRule)
    {
        _exactRule = exactRule;
        GlossaryLockBar.Visibility = canQuickLock || exactRule is not null ? Visibility.Visible : Visibility.Collapsed;
        if (GlossaryLockBar.Visibility == Visibility.Visible)
        {
            GlossaryLockBar.Style = ChipStyle(exactRule is not null);
            Loc.Bind(GlossaryLockBar, ContentControl.ContentProperty, exactRule is null ? "Glossary_Lock" : "Glossary_Locked");
        }

        GlossaryChips.Children.Clear();
        GlossaryChips.ColumnDefinitions.Clear();
        GlossaryBar.Visibility = hits is { Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        GlossaryOverflow.Visibility = Visibility.Collapsed;
        GlossaryOverflow.ToolTip = null;
        if (hits is not { Count: > 0 }) return;

        static string Label(GlossaryEntry rule) => rule.Source == rule.Target ? rule.Source : $"{rule.Source} → {rule.Target}";
        const int limit = 3;
        foreach (var rule in hits.Take(limit))
        {
            var label = Label(rule);
            var chip = new Button
            {
                Style = ChipStyle(false), Focusable = false, IsTabStop = false, ToolTip = label,
                Content = new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis },
                FontSize = 11.5, Margin = new Thickness(0, 0, 4, 0), MaxWidth = 180,
            };
            AutomationProperties.SetName(chip, label);
            chip.Click += (_, _) => ToggleGlossaryEditor(rule);
            // Let long labels share the available width without stretching short pills.
            chip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Grid.SetColumn(chip, GlossaryChips.ColumnDefinitions.Count);
            GlossaryChips.ColumnDefinitions.Add(new ColumnDefinition { MaxWidth = chip.DesiredSize.Width });
            GlossaryChips.Children.Add(chip);
        }
        if (hits.Count > limit)
        {
            GlossaryCount.Text = $"+{hits.Count - limit}";
            GlossaryOverflow.ToolTip = string.Join(Environment.NewLine, hits.Select(Label));
            GlossaryOverflow.Visibility = Visibility.Visible;
        }
    }

    internal void RefreshGlossaryUnlock(string? glossary) =>
        GlossaryUnlock.Visibility = GlossaryQuickEditor.FindExactRule(glossary, GlossarySource.Text) is null
            ? Visibility.Collapsed : Visibility.Visible;

    private void ResetGlossary()
    {
        CloseGlossaryEditor();
        if (GlossaryBar.Visibility == Visibility.Visible || GlossaryLockBar.Visibility == Visibility.Visible)
            SetGlossaryState(null, false, null);
    }

    private void OnGlossaryLockClick(object sender, RoutedEventArgs e) => ToggleGlossaryEditor(_exactRule);

    private void ToggleGlossaryEditor(GlossaryEntry? rule)
    {
        if (IsGlossaryEditing && GlossarySource.Text == (rule?.Source ?? CurrentSource?.Trim()))
            CloseGlossaryEditor();
        else
            OpenGlossaryEditor(rule?.Source, rule?.Target, rule is not null);
    }

    public void OpenGlossaryEditor(string? sourceOverride = null, string? targetOverride = null, bool isExistingRule = false)
    {
        var rule = sourceOverride is null ? _exactRule : null;
        var source = sourceOverride ?? rule?.Source ?? CurrentSource?.Trim();
        if (string.IsNullOrWhiteSpace(source)) return;
        GlossarySource.Text = source;
        GlossaryTarget.IsUndoEnabled = false;
        GlossaryTarget.Text = targetOverride ?? rule?.Target ?? CurrentTranslation ?? string.Empty;
        GlossaryTarget.IsUndoEnabled = true;
        GlossaryUnlock.Visibility = isExistingRule || rule is not null ? Visibility.Visible : Visibility.Collapsed;
        if (!IsGlossaryEditing)
        {
            _previousForeground = NativeMethods.GetForegroundWindow();
            GlossaryEditorPanel.Visibility = Visibility.Visible;
            ApplyActivationStyle(editing: true);
        }
        if (IsVisible) Activate();
        GlossaryTarget.Focus();
        GlossaryTarget.SelectAll();
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    internal void CloseGlossaryEditor()
    {
        if (!IsGlossaryEditing) return;
        GlossaryEditorPanel.Visibility = Visibility.Collapsed;
        GlossarySource.Text = string.Empty;
        GlossaryTarget.Clear();
        GlossaryTarget.IsUndoEnabled = false;
        GlossaryTarget.IsUndoEnabled = true;
        GlossaryUnlock.Visibility = Visibility.Collapsed;
        ApplyActivationStyle(editing: false);
        if (_previousForeground != IntPtr.Zero && NativeMethods.GetForegroundWindow() == Hwnd)
            SetForegroundWindow(_previousForeground);
        _previousForeground = IntPtr.Zero;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (!IsGlossaryEditing) return;
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            // Give the global Escape signal first refusal, with a fallback when hooks are unavailable.
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(CloseGlossaryEditor));
        }
        else if (e.Key == Key.Enter && GlossaryTarget.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            SaveGlossaryRule();
        }
    }

    private void SaveGlossaryRule() => GlossaryEditRequested?.Invoke(GlossarySource.Text, GlossaryTarget.Text);
    private void OnGlossarySaveClick(object sender, RoutedEventArgs e) => SaveGlossaryRule();
    private void OnGlossaryUnlockClick(object sender, RoutedEventArgs e) => GlossaryEditRequested?.Invoke(GlossarySource.Text, null);

    internal void RefreshDeepReadSave(ContextExplainResult result)
    {
        DeepReadSaveButton.Visibility = VocabularyActions is null ? Visibility.Collapsed : Visibility.Visible;
        var saved = VocabularyActions?.SavedSensesForContextExplain(result).Count > 0;
        var key = saved ? "DeepRead_SavedSenses" : "DeepRead_SaveSense";
        DeepReadSaveButton.Style = ChipStyle(saved);
        Loc.Bind(DeepReadSaveButton, ContentControl.ContentProperty, key);
        Loc.Bind(DeepReadSaveButton, AutomationProperties.HelpTextProperty, key);
    }

    public void RenderDeepRead(DeepReadController controller)
    {
        if (!controller.IsOpen)
        {
            DeepReadPanel.Visibility = Visibility.Collapsed;
            ApplyBodyHeightBudget();
            return;
        }

        var wasCollapsed = DeepReadPanel.Visibility != Visibility.Visible;
        DeepReadPanel.Visibility = Visibility.Visible;
        ApplyBodyHeightBudget();
        if (wasCollapsed)
        {
            DeepReadScroll.ScrollToTop();
            DeepReadTokensScroll.ScrollToTop();
            // Keep buttons and scroll position while the target or evidence changes.
            DeepReadTokensPanel.Children.Clear();
            foreach (var token in controller.Tokens)
            {
                var button = new Button
                {
                    Content = token.Text, Tag = token.Index, Focusable = false, IsTabStop = false,
                };
                button.Click += (_, _) => DeepReadTokenPicked?.Invoke(token.Index, (Keyboard.Modifiers & ModifierKeys.Shift) != 0);
                DeepReadTokensPanel.Children.Add(button);
            }
        }
        var active = ChipStyle(true);
        var inactive = ChipStyle(false);
        foreach (Button button in DeepReadTokensPanel.Children)
            button.Style = controller.IsTokenSelected((int)button.Tag) ? active : inactive;

        DeepReadPickHint.Visibility = controller.Stage == DeepReadStage.PickingTarget ? Visibility.Visible : Visibility.Collapsed;
        DeepReadPreviewBox.Visibility = controller.PendingSpan is not null ? Visibility.Visible : Visibility.Collapsed;
        DeepReadStatusText.Visibility = Visibility.Collapsed;
        DeepReadResultPanel.Visibility = Visibility.Collapsed;
        DeepReadErrorPanel.Visibility = Visibility.Collapsed;

        if (controller.PendingSpan is { } span)
        {
            RenderDeepReadPreviewSentence(span, controller.Result, controller.ActiveEvidenceIndex);
            DeepReadScopeHint.Text = Loc.T("DeepRead_ConfirmHint", span.Target);
            DeepReadScopeHint.Visibility = controller.Stage is DeepReadStage.PreviewReady or DeepReadStage.Failed
                ? Visibility.Visible : Visibility.Collapsed;
            DeepReadConfirmButton.Visibility = controller.Stage == DeepReadStage.PreviewReady
                ? Visibility.Visible : Visibility.Collapsed;
        }

        if (controller.Stage == DeepReadStage.InvalidTarget)
        {
            DeepReadStatusText.Text = Loc.T("DeepRead_InvalidSpan");
            DeepReadStatusText.Visibility = Visibility.Visible;
        }
        else if (controller.Stage == DeepReadStage.Explaining)
        {
            DeepReadStatusText.Text = Loc.T("DeepRead_Explaining");
            DeepReadStatusText.Visibility = Visibility.Visible;
        }
        else if (controller.Stage == DeepReadStage.Explained && controller.Result is { } res)
        {
            DeepReadResultPanel.Visibility = Visibility.Visible;
            DeepReadTermText.Text = res.Answer.Term;
            DeepReadMeaningText.Text = res.Answer.Meaning;
            DeepReadEvidencePanel.Children.Clear();
            var hasEv = res.Answer.Evidence.Count > 0;
            DeepReadNoEvidenceText.Visibility = hasEv ? Visibility.Collapsed : Visibility.Visible;
            for (var i = 0; i < res.Answer.Evidence.Count; i++)
            {
                var idx = i;
                var ev = res.Answer.Evidence[i];
                var chip = new Button
                {
                    Content = ev.Phrase,
                    Focusable = false,
                    IsTabStop = false,
                    Style = controller.ActiveEvidenceIndex == idx ? active : inactive,
                };
                chip.Click += (_, _) => DeepReadEvidenceClicked?.Invoke(idx);
                DeepReadEvidencePanel.Children.Add(chip);
            }
            RefreshDeepReadSave(res);
            RaiseLiveRegionChanged(DeepReadMeaningText);
        }
        else if (controller.Stage == DeepReadStage.Failed && controller.LastError is { } err)
        {
            DeepReadErrorPanel.Visibility = Visibility.Visible;
            DeepReadErrorText.Text = ErrorText.Message(err, Loc.Instance.Language);
            RaiseLiveRegionChanged(DeepReadErrorText);
        }

        var stage = controller.Stage;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            if (DeepReadPanel.Visibility != Visibility.Visible) return;
            DeepReadScroll.UpdateLayout();
            if (stage == DeepReadStage.PreviewReady)
                DeepReadConfirmButton.BringIntoView();
            else if (stage == DeepReadStage.Explained)
            {
                if (DeepReadPreviewBox.Visibility == Visibility.Visible)
                {
                    var y = DeepReadPreviewBox.TranslatePoint(new Point(0, 0), DeepReadContentStack).Y;
                    DeepReadScroll.ScrollToVerticalOffset(Math.Max(0, y - 2));
                }
                else
                {
                    DeepReadScroll.ScrollToEnd();
                }
            }
            else if (stage == DeepReadStage.Failed)
                DeepReadRetryButton.BringIntoView();
        }));
    }

    private void RenderDeepReadPreviewSentence(ContextTargetSpan span, ContextExplainResult? result, int? activeEvidenceIdx)
    {
        DeepReadPreviewText.Inlines.Clear();
        var s = span.Sentence;
        ContextEvidenceSpan? highlight = null;
        if (result is not null && activeEvidenceIdx is { } idx && idx >= 0 && idx < result.Answer.Evidence.Count)
            highlight = result.Answer.Evidence[idx];

        var cuts = new SortedSet<int> { 0, s.Length, span.Start, span.End };
        if (highlight is not null)
        {
            cuts.Add(highlight.Start);
            cuts.Add(highlight.End);
        }

        var pts = cuts.ToArray();
        for (var i = 0; i + 1 < pts.Length; i++)
        {
            var a = pts[i];
            var b = pts[i + 1];
            var run = new Run(s[a..b]);
            if (a >= span.Start && b <= span.End)
                run.FontWeight = FontWeights.Bold;
            if (highlight is not null && a >= highlight.Start && b <= highlight.End)
                run.SetResourceReference(FrameworkContentElement.StyleProperty, "ClueRun");
            DeepReadPreviewText.Inlines.Add(run);
        }
    }

    /// <summary>The star: adds the sentence (the original and final translation this window holds) to the vocabulary book, or removes it.</summary>
    private void OnSaveWordClick(object sender, RoutedEventArgs e)
    {
        if (VocabularyActions is null || string.IsNullOrWhiteSpace(CurrentSource) || CurrentTranslation is null) return;
        FlashCaption(VocabularyActions.Message(VocabularyActions.ToggleSentence(CurrentSource, CurrentTranslation)));
        RefreshVocabularyStar();
    }

    /// <summary>Filled star when the sentence on the card is in the vocabulary book. Called when a translation is shown and when the book changes.</summary>
    public void RefreshVocabularyStar()
    {
        var saved = CurrentTranslation is not null && VocabularyActions?.IsSentenceSaved(CurrentSource) == true;
        SaveWordButton.Content = saved ? "" : "";
        var textKey = saved ? "Vocab_Remove" : "Vocab_Add";
        Loc.Bind(SaveWordButton, FrameworkElement.ToolTipProperty, textKey);
        Loc.Bind(SaveWordButton, AutomationProperties.NameProperty, textKey);
        if (saved) SaveWordButton.Foreground = (Brush)FindResource("Popup.Accent");
        else SaveWordButton.ClearValue(ForegroundProperty);
    }

    private void OnOriginalClick(object sender, RoutedEventArgs e)
    {
        SetShowOriginal(!(_showOriginal || _showSnipOriginal));
        OriginalToggled?.Invoke(_showOriginal);
    }

    // Pinned windows can be dragged by their card; the window is never activated while dragging.
    private void OnCardMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!IsPinned || GlossaryEditorPanel.IsMouseOver ||
            e.OriginalSource is DependencyObject d && FindAncestor<ButtonBase>(d) is not null) return;
        _dragging = true;
        _dragStart = PointToScreenPhysical(e.GetPosition(this));
        NativeMethods.GetWindowRect(Hwnd, out var r);
        _dragOrigin = new PxPoint(r.Left, r.Top);
        Card.CaptureMouse();
        e.Handled = true;
    }

    private void OnCardMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        var now = PointToScreenPhysical(e.GetPosition(this));
        if (now != _dragStart) HasBeenDragged = true;
        var x = _dragOrigin.X + (int)(now.X - _dragStart.X);
        var y = _dragOrigin.Y + (int)(now.Y - _dragStart.Y);
        NativeMethods.SetWindowPos(Hwnd, NativeMethods.HWND_TOPMOST, x, y, 0, 0, NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
    }

    private void OnCardMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        Card.ReleaseMouseCapture();
        Moved?.Invoke();
    }

    private Point PointToScreenPhysical(Point logical)
    {
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget is null) return logical;
        var screen = PointToScreen(logical); // already device pixels for the window's monitor
        return screen;
    }

    private static T? FindAncestor<T>(DependencyObject start) where T : DependencyObject
    {
        var current = start;
        while (current is not null)
        {
            if (current is T t) return t;
            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }
        return null;
    }

    /// <summary>Window rectangle in physical pixels (including shadow margin), or null if not shown.</summary>
    public PxRect? PhysicalRect()
    {
        if (Hwnd == IntPtr.Zero || !IsVisible || !NativeMethods.GetWindowRect(Hwnd, out var r)) return null;
        return new PxRect(r.Left, r.Top, r.Right, r.Bottom);
    }

    /// <summary>Card rectangle in physical pixels (window rect minus the shadow margin at this window's DPI).</summary>
    public PxRect? CardPhysicalRect()
    {
        var w = PhysicalRect();
        if (w is not { } rect) return null;
        var inset = (int)Math.Round(ShadowMarginLogical * DpiScale());
        return new PxRect(rect.Left + inset, rect.Top + inset, rect.Right - inset, rect.Bottom - inset);
    }

    public double DpiScale()
    {
        if (Hwnd != IntPtr.Zero)
        {
            var dpi = NativeMethods.GetDpiForWindow(Hwnd);
            if (dpi > 0) return dpi / 96.0;
        }
        return VisualTreeHelper.GetDpi(this).DpiScaleX;
    }
}
