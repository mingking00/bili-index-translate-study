using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using BiliIndexTranslate.App.Localization;
using BiliIndexTranslate.Core.Vocabulary;

namespace BiliIndexTranslate.App.Popup;

public partial class PopupWindow
{
    private FamiliarWordMatch? _echo;
    private int _senseIndex;

    internal void ClearEcho()
    {
        if (EchoScroll.Visibility == Visibility.Collapsed) return;
        EchoScroll.Visibility = Visibility.Collapsed;
        EchoPills.Children.Clear();
        ShowEcho(null);
        ApplyBodyHeightBudget();
    }

    internal void RefreshEcho()
    {
        if (CurrentTranslation is null || CurrentSource is null || VocabularyActions is null) return;
        var selectedId = _echo?.Senses[_senseIndex].Id;
        var matches = VocabularyActions.FamiliarWords(CurrentSource);
        if (matches.Count == 0) { ClearEcho(); return; }

        EchoPills.Children.Clear();
        FamiliarWordMatch? selected = null;
        var index = 0;
        foreach (var match in matches)
        {
            var term = VocabularyEntry.NormalizeText(match.Senses[0].Text);
            var pill = new Button
            {
                Content = new TextBlock { Text = term, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 130 },
                Tag = match, ToolTip = term, Focusable = false, IsTabStop = false,
            };
            AutomationProperties.SetName(pill, term);
            pill.Click += (_, _) => ShowEcho(ReferenceEquals(_echo, match) ? null : match);
            EchoPills.Children.Add(pill);
            for (var i = 0; i < match.Senses.Count; i++)
            {
                if (match.Senses[i].Id != selectedId) continue;
                selected = match;
                index = i;
                break;
            }
        }
        EchoScroll.Visibility = Visibility.Visible;
        ShowEcho(selected, index);
        ApplyBodyHeightBudget();
    }

    private void ShowEcho(FamiliarWordMatch? match, int index = 0)
    {
        _echo = match;
        _senseIndex = index;
        foreach (Button pill in EchoPills.Children) pill.Style = ChipStyle(ReferenceEquals(pill.Tag, match));
        EchoScroll.ScrollToTop();
        EchoPreview.Visibility = match is null ? Visibility.Collapsed : Visibility.Visible;
        if (match is null)
        {
            EchoTerm.Text = EchoMeaning.Text = EchoCounts.Text = string.Empty;
            EchoAddButton.Visibility = Visibility.Collapsed;
            return;
        }

        var entry = match.Senses[index];
        EchoTerm.Text = entry.Text;
        EchoMeaning.Text = entry.Meaning;
        EchoSenseButton.Visibility = match.Senses.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        EchoSenseButton.Content = Loc.T("Echo_NextSense", index + 1, match.Senses.Count);
        var count = Loc.T("Echo_Contexts", entry.Contexts.Count, VocabularyContext.MaxPerEntry);
        EchoCounts.Text = entry.Review is { } review && (review.Right > 0 || review.Wrong > 0)
            ? Loc.T("Vocab_ReviewCount", review.Right, review.Wrong) + " · " + count : count;
        EchoAddButton.Visibility = VocabularyActions?.CanAddContext == true && match.Context is { } context
            && entry.Contexts.Count < VocabularyContext.MaxPerEntry && !entry.Contexts.Any(context.IsSameSentenceAs)
            ? Visibility.Visible : Visibility.Collapsed;
        RaiseLiveRegionChanged(EchoMeaning);
    }

    private void OnEchoClose(object sender, RoutedEventArgs e) => ShowEcho(null);

    private void OnEchoNextSense(object sender, RoutedEventArgs e)
    {
        if (_echo is { } match) ShowEcho(match, (_senseIndex + 1) % match.Senses.Count);
    }

    private void OnEchoAddSentence(object sender, RoutedEventArgs e)
    {
        if (_echo is { Context: { } context } match && VocabularyActions is { } actions)
            FlashCaption(actions.AddContextFromEcho(match.Senses[_senseIndex].Id, context));
    }
}
