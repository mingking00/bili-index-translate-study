using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using BiliIndexTranslate.App.Localization;
using BiliIndexTranslate.App.Popup;
using BiliIndexTranslate.Core.Vocabulary;

namespace BiliIndexTranslate.App.Vocabulary;

public partial class MiniReviewWindow : Window
{
    private readonly VocabularyStore _store;
    private readonly SpeechPlayer _speech;
    private readonly Action _openVocabulary;
    private ContextReviewSession _session;

    internal MiniReviewWindow(VocabularyStore store, SpeechPlayer speech, Action openVocabulary)
    {
        InitializeComponent();
        _store = store;
        _speech = speech;
        _openVocabulary = openVocabulary;
        _session = PlanSession();
        ShowStep();
        Loaded += (_, _) => FocusAction();
        Activated += (_, _) =>
        {
            if (_session.TotalCount == 0 && _store.Count > 0) Restart();
        };
        Closed += (_, _) =>
        {
            _speech.Stop();
            _session.Close();
        };
    }

    private ContextReviewSession PlanSession()
    {
        var entries = _store.Entries;
        var round = ContextReviewPlanner.PlanFsrsRound(entries, DateTimeOffset.UtcNow);
        if (round.Questions.Count == 0) round = ContextReviewPlanner.PlanLegacyFlipRound(entries);
        return new ContextReviewSession(round, _store.IsReadOnly, (id, remembered) => _store.RecordReview(id, remembered));
    }

    private void Restart()
    {
        _session = PlanSession();
        ShowStep();
    }

    private void ShowStep()
    {
        _speech.Stop();
        ReviewErrorText.Visibility = ReviewSpeechNotice.Visibility = Visibility.Collapsed;
        ReviewReadOnlyBanner.Visibility = _session.IsReadOnly ? Visibility.Visible : Visibility.Collapsed;
        ReviewQuestionPanel.Visibility = _session.IsFinished ? Visibility.Collapsed : Visibility.Visible;
        ReviewSummaryPanel.Visibility = _session.IsFinished ? Visibility.Visible : Visibility.Collapsed;
        if (_session.CurrentQuestion is { } question)
        {
            ReviewPresentation.RenderHeader(_session, question, ReviewModeText, ReviewHeaderText, ReviewSteps);
            RenderQuestion(question);
            ReviewScroll.ScrollToTop();
            if (BlindListenButton.IsChecked == true && !_session.IsRevealed) Speak();
        }
        else
        {
            var empty = _session.TotalCount == 0;
            Loc.Bind(ReviewSummaryTitle, TextBlock.TextProperty, empty ? "Review_Empty" : "Review_Complete");
            ReviewTotals.Visibility = ReviewAnotherRoundButton.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            ReviewRememberedCount.Text = _session.RememberedCount.ToString(CultureInfo.CurrentCulture);
            ReviewPracticeCount.Text = _session.PracticeAgainCount.ToString(CultureInfo.CurrentCulture);
            ReviewSkippedCount.Text = _session.SkippedCount.ToString(CultureInfo.CurrentCulture);
            AutomationProperties.SetName(ReviewSummaryPanel, empty ? Loc.T("Review_Empty") :
                Loc.T("Review_Done", _session.RememberedCount, _session.PracticeAgainCount, _session.SkippedCount));
        }
        if (IsLoaded) FocusAction();
    }

    private void FocusAction()
    {
        if (!_session.IsFinished) ReviewRevealButton.Focus();
        else if (_session.TotalCount == 0) OpenVocabularyButton.Focus();
        else ReviewAnotherRoundButton.Focus();
    }

    private void RenderQuestion(ContextReviewQuestion question)
    {
        var revealed = _session.IsRevealed;
        var blind = BlindListenButton.IsChecked == true;
        ReviewPromptText.Visibility = blind && !revealed ? Visibility.Collapsed : Visibility.Visible;
        ListeningCard.Visibility = blind && !revealed ? Visibility.Visible : Visibility.Collapsed;
        ReviewPresentation.RenderQuestion(question, revealed, ReviewPromptText, ReviewKeysText, ReviewMeaningText, ReviewEvidenceText, blind);
        ReviewAnswerPanel.Visibility = ReviewRememberButton.Visibility = ReviewAgainButton.Visibility =
            revealed ? Visibility.Visible : Visibility.Collapsed;
        ReviewRevealButton.Visibility = revealed ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Reveal()
    {
        if (_session.CurrentQuestion is not { } question || !_session.Reveal()) return;
        RenderQuestion(question);
        ReviewScroll.Focus();
        ReviewAnswerPanel.BringIntoView();
    }

    private void Rate(bool remembered)
    {
        var status = _session.Rate(remembered);
        if (status != ContextReviewRateStatus.SaveFailed) ShowStep();
        if (status is ContextReviewRateStatus.SaveFailed or ContextReviewRateStatus.Missing)
        {
            Loc.Bind(ReviewErrorText, TextBlock.TextProperty,
                status == ContextReviewRateStatus.SaveFailed ? "Review_SaveFailed" : "Review_Missing");
            ReviewErrorText.Visibility = Visibility.Visible;
        }
    }

    private void Skip()
    {
        if (_session.Skip()) ShowStep();
    }

    private void Speak() => ReviewPresentation.Speak(_session, _store, _speech, ReviewSpeechNotice);

    private void OnReviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.L && Keyboard.Modifiers == ModifierKeys.None && !_session.IsFinished)
        {
            e.Handled = true;
            if (!e.IsRepeat)
            {
                BlindListenButton.IsChecked = BlindListenButton.IsChecked != true;
                ApplyListeningMode();
            }
            return;
        }
        ReviewPresentation.HandleKey(e, _session, ReviewRevealButton, ReviewAnotherRoundButton,
            Reveal, Rate, Skip, Speak, Restart, Close);
    }

    private void OnBlindListen(object sender, RoutedEventArgs e) => ApplyListeningMode();

    private void ApplyListeningMode()
    {
        if (_session.CurrentQuestion is not { } question) return;
        if (!_session.IsRevealed) ShowStep();
        else
        {
            RenderQuestion(question);
            ReviewScroll.Focus();
        }
    }

    private void OnReviewStart(object sender, RoutedEventArgs e) => Restart();
    private void OnReviewReveal(object sender, RoutedEventArgs e) => Reveal();
    private void OnReviewRemember(object sender, RoutedEventArgs e) => Rate(remembered: true);
    private void OnReviewAgain(object sender, RoutedEventArgs e) => Rate(remembered: false);
    private void OnReviewSkip(object sender, RoutedEventArgs e) => Skip();
    private void OnReviewSpeak(object sender, RoutedEventArgs e) => Speak();
    private void OnReviewClose(object sender, RoutedEventArgs e) => Close();

    private void OnOpenVocabulary(object sender, RoutedEventArgs e)
    {
        Close();
        _openVocabulary();
    }
}
