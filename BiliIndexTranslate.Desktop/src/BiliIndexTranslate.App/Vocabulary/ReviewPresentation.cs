using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using BiliIndexTranslate.App.Localization;
using BiliIndexTranslate.App.Popup;
using BiliIndexTranslate.Core.Speech;
using BiliIndexTranslate.Core.Vocabulary;

namespace BiliIndexTranslate.App.Vocabulary;

/// <summary>Shared shortcuts, speech masking and theme-aware rendering for the two offline review surfaces.</summary>
internal static class ReviewPresentation
{
    internal static void HandleKey(KeyEventArgs e, ContextReviewSession session, Button revealButton, Button anotherRoundButton,
        Action reveal, Action<bool> rate, Action skip, Action speak, Action restart, Action close)
    {
        if (Keyboard.Modifiers != ModifierKeys.None && !(Keyboard.Modifiers == ModifierKeys.Shift && e.Key == Key.P)) return;

        // Leave Space/Enter to the focused button. In particular, never turn a Skip into a reveal.
        Action? command = e.Key switch
        {
            Key.Escape => close,
            Key.R when session.IsFinished => restart,
            Key.Enter when session.IsFinished &&
                (Keyboard.FocusedElement is not ButtonBase || anotherRoundButton.IsKeyboardFocusWithin) => restart,
            _ when session.IsFinished => null,
            Key.P => speak,
            Key.S => skip,
            Key.Space or Key.Enter when !session.IsRevealed &&
                (Keyboard.FocusedElement is not ButtonBase || revealButton.IsKeyboardFocusWithin) => reveal,
            Key.D1 or Key.NumPad1 or Key.R when session.IsRevealed => () => rate(true),
            Key.D2 or Key.NumPad2 or Key.A when session.IsRevealed => () => rate(false),
            _ => null,
        };
        if (command is null) return;
        e.Handled = true;
        if (!e.IsRepeat) command();
    }

    internal static void Speak(ContextReviewSession session, VocabularyStore store, SpeechPlayer speech, TextBlock notice)
    {
        if (session.CurrentQuestion is not { } q) return;
        // A cloze must not give away the missing word before reveal.
        var text = session.IsRevealed && q.IsContextQuestion ? q.Sentence : q.PromptText;
        var source = store.Entries.FirstOrDefault(entry => entry.Id == q.EntryId)?.SourceLanguage;
        var lang = SpeechLanguage.Guess(q.IsContextQuestion ? q.Sentence : text, source);
        var result = speech.TrySpeak(text, lang, (Keyboard.Modifiers & ModifierKeys.Shift) != 0);
        notice.Visibility = result == SpeakResult.Started ? Visibility.Collapsed : Visibility.Visible;
        if (result != SpeakResult.Started) notice.Text = SpeechMessages.For(result, lang);
    }

    internal static void RenderSentence(TextBlock block, VocabularyContextLine line, bool review)
    {
        block.Inlines.Clear();
        foreach (var segment in line.Segments)
        {
            var run = new Run(segment.Text);
            if (segment.Bold)
            {
                run.FontWeight = FontWeights.Bold;
                if (review && !segment.Highlight)
                {
                    run.SetResourceReference(TextElement.BackgroundProperty, "Popup.AccentSoft");
                    run.SetResourceReference(TextElement.ForegroundProperty, "Popup.Accent");
                }
            }
            if (segment.Highlight) run.SetResourceReference(FrameworkContentElement.StyleProperty, "ClueRun");
            block.Inlines.Add(run);
        }
    }

    internal static void RenderHeader(ContextReviewSession session, ContextReviewQuestion q,
        TextBlock mode, TextBlock header, Panel steps)
    {
        Loc.Bind(mode, TextBlock.TextProperty, q.Mode switch
        {
            ContextReviewMode.Meaning => "Review_ModeMeaning",
            ContextReviewMode.Cloze => "Review_ModeCloze",
            _ => "Review_ModeLegacy",
        });
        header.Text = Loc.T(q.IsContextQuestion ? "Review_Progress" : "Review_ProgressLegacy",
            session.CurrentIndex + 1, session.TotalCount);
        steps.Children.Clear();
        for (var i = 0; i < session.TotalCount; i++)
        {
            var active = i == session.CurrentIndex;
            var size = active ? 11 : 7;
            var dot = new Border
            {
                Width = size, Height = size, CornerRadius = new CornerRadius(size / 2.0),
                Margin = new Thickness(0, 0, 5, 0), BorderThickness = new Thickness(active ? 2 : 1),
                VerticalAlignment = VerticalAlignment.Center,
            };
            dot.SetResourceReference(Border.BorderBrushProperty,
                active ? "Popup.Accent" : i < session.CurrentIndex ? "Ui.Success" : "Popup.Border");
            if (i < session.CurrentIndex) dot.SetResourceReference(Border.BackgroundProperty, "Ui.Success");
            steps.Children.Add(dot);
        }
    }

    internal static void RenderQuestion(ContextReviewQuestion q, bool revealed, TextBlock prompt,
        TextBlock keys, TextBlock meaning, TextBlock evidence, bool blindListen = false)
    {
        if (blindListen && !revealed)
        {
            prompt.Inlines.Clear();
            Loc.Bind(keys, TextBlock.TextProperty, "Review_ListenKeys");
            return;
        }
        RenderSentence(prompt, VocabularyContextLine.ForReview(q, revealed, restoreCloze: blindListen), review: true);
        Loc.Bind(keys, TextBlock.TextProperty, revealed ? "Review_RateKeys" : "Review_RevealKeys");
        if (!revealed) return;

        if (q.Mode == ContextReviewMode.Cloze)
        {
            var answer = string.IsNullOrEmpty(q.Surface) ? q.Term : q.Surface;
            var lemma = !string.IsNullOrEmpty(q.Term) && !string.Equals(q.Term, answer, StringComparison.OrdinalIgnoreCase)
                ? $" ({q.Term})" : string.Empty;
            meaning.Text = $"{answer}{lemma} — {q.Meaning}";
        }
        else meaning.Text = q.Meaning;

        evidence.Visibility = q.Evidence.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (q.Evidence.Count > 0)
            evidence.Text = Loc.T("Review_EvidenceLabel", string.Join(" · ", q.Evidence));
    }
}
