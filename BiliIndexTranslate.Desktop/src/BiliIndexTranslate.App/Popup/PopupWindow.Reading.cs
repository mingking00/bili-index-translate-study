using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using BiliIndexTranslate.Core.ContextExplain;
using BiliIndexTranslate.Core.Translation;

namespace BiliIndexTranslate.App.Popup;

public partial class PopupWindow
{
    private bool _hasSentenceRuns;

    private void RenderReadingText(string translation)
    {
        var source = CurrentSource ?? string.Empty;
        var visible = OriginalPanel.Visibility == Visibility.Visible && CurrentTranslation is not null;
        OriginalText.Cursor = visible && DeepReadAvailable ? Cursors.Hand : null;
        if (!visible || SentenceAlignment.TryAlign(source, translation) is not { } pairs)
        {
            // Remove existing runs even if the next plain text has the same value.
            if (_hasSentenceRuns)
            {
                TranslationText.Inlines.Clear();
                OriginalText.Inlines.Clear();
                _hasSentenceRuns = false;
            }
            TranslationText.Text = translation;
            OriginalText.Text = source.Trim();
            // Make WPF lay out the text container before the first pointer hit test.
            if (visible && DeepReadAvailable) _ = OriginalText.ContentStart;
            return;
        }

        _hasSentenceRuns = true;
        TranslationText.Inlines.Clear();
        OriginalText.Inlines.Clear();
        var sourceOffset = pairs[0].Source.Start; // OriginalText normally trims outer whitespace.
        var translationOffset = 0;
        foreach (var (original, translated) in pairs)
        {
            var sourceRun = AddSentence(OriginalText, source, original, ref sourceOffset);
            var translatedRun = AddSentence(TranslationText, translation, translated, ref translationOffset);
            sourceRun.MouseEnter += Highlight;
            translatedRun.MouseEnter += Highlight;
            sourceRun.MouseLeave += Clear;
            translatedRun.MouseLeave += Clear;

            void Highlight(object sender, MouseEventArgs e)
            {
                SetSentenceHighlight(sourceRun, true);
                SetSentenceHighlight(translatedRun, true);
            }

            void Clear(object sender, MouseEventArgs e)
            {
                SetSentenceHighlight(sourceRun, false);
                SetSentenceHighlight(translatedRun, false);
            }
        }
        if (translationOffset < translation.Length) TranslationText.Inlines.Add(new Run(translation[translationOffset..]));
    }

    private static Run AddSentence(TextBlock block, string text, AlignedSentence sentence, ref int offset)
    {
        if (offset < sentence.Start) block.Inlines.Add(new Run(text[offset..sentence.Start]));
        var run = new Run(sentence.Text) { Focusable = false };
        block.Inlines.Add(run);
        offset = sentence.End;
        return run;
    }

    private static void SetSentenceHighlight(Run run, bool highlighted)
    {
        if (!highlighted)
        {
            run.ClearValue(TextElement.BackgroundProperty);
            run.ClearValue(TextElement.ForegroundProperty);
            return;
        }
        // In high contrast AccentSoft is the window surface. Use the system selection pair.
        run.SetResourceReference(TextElement.BackgroundProperty, SystemParameters.HighContrast ? "Popup.Hover" : "Popup.AccentSoft");
        if (SystemParameters.HighContrast) run.SetResourceReference(TextElement.ForegroundProperty, "Popup.HoverText");
    }

    private void OnOriginalWordDown(object sender, MouseButtonEventArgs e)
    {
        if (!DeepReadAvailable || CurrentTranslation is null || CurrentSource is not { } source ||
            OriginalPanel.Visibility != Visibility.Visible) return;

        var start = OriginalText.ContentStart;
        var hit = OriginalText.GetPositionFromPoint(e.GetPosition(OriginalText), snapToText: false);
        if (hit is null) return;
        // TextPointer symbol offsets include Run boundaries. Count only displayed UTF-16 text,
        // accounting for trimmed leading space and hits on the trailing half of a glyph.
        var offset = source.Length - source.AsSpan().TrimStart().Length + new TextRange(start, hit).Text.Length;
        if (hit.LogicalDirection == LogicalDirection.Backward) offset--;
        foreach (var token in DeepReadController.Tokenize(source))
        {
            if (offset < token.Start) break;
            if (offset >= token.End) continue;
            e.Handled = true; // A pinned card must not start dragging under the clicked word.
            DeepReadTokenPicked?.Invoke(token.Index, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
            break;
        }
    }
}
