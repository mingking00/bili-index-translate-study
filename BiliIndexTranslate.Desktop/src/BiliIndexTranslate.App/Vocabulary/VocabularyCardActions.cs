using BiliIndexTranslate.App.Localization;
using BiliIndexTranslate.Core.ContextExplain;
using BiliIndexTranslate.Core.Settings;
using BiliIndexTranslate.Core.Study;
using BiliIndexTranslate.Core.Vocabulary;

namespace BiliIndexTranslate.App.Vocabulary;

/// <summary>
/// Local vocabulary operations shared by the reading and study cards. Only explicit user actions write to the book.
/// </summary>
internal sealed class VocabularyCardActions
{
    private readonly VocabularyStore _store;
    private readonly Func<AppSettings> _settings;

    public VocabularyCardActions(VocabularyStore store, Func<AppSettings> settings)
    {
        _store = store;
        _settings = settings;
    }

    /// <summary>Raised after the book changed, whoever changed it (a card, the Vocabulary window). May be on any thread.</summary>
    public event Action? Changed
    {
        add => _store.Changed += value;
        remove => _store.Changed -= value;
    }

    private string TargetCode => _settings().ResolvedTargetLanguage.Code;

    public bool IsSentenceSaved(string? source) => !string.IsNullOrWhiteSpace(source) && _store.Contains(VocabularyKind.Sentence, source, TargetCode);

    /// <summary>A word is saved when a compatible entry (same headword, source language known or equal) is in the book.</summary>
    public bool IsWordSaved(StudyCardItem card, StudyDeck deck)
        => !string.IsNullOrWhiteSpace(card.Term) && _store.FindHeadword(VocabularyKind.Word, card.Term, deck.SourceLanguage, TargetCode).Count > 0;

    public VocabularyToggleResult ToggleSentence(string source, string translation)
    {
        var settings = _settings();
        return _store.Toggle(VocabularyEntry.ForSentence(source, translation, settings.SourceLanguage, settings.ResolvedTargetLanguage.Code));
    }

    /// <summary>The saved senses of this card's word (compatible headwords), newest first: what the star's menu lists.</summary>
    public IReadOnlyList<VocabularyEntry> SavedSenses(StudyCardItem card, StudyDeck deck)
        => string.IsNullOrWhiteSpace(card.Term) ? [] : _store.FindHeadword(VocabularyKind.Word, card.Term, deck.SourceLanguage, TargetCode);

    /// <summary>The star on a word that is not saved yet: saves it once.</summary>
    public string AddWord(StudyCardItem card, StudyDeck deck)
        => Message(_store.AddWord(VocabularyEntry.ForStudyCard(card, deck, TargetCode)).Result);

    /// <summary>"Save as a new meaning" in the menu.</summary>
    public string AddSense(StudyCardItem card, StudyDeck deck)
        => Message(_store.AddSense(VocabularyEntry.ForStudyCard(card, deck, TargetCode)).Result);

    /// <summary>Existing compatible senses of an R1 context-explain term, newest first.</summary>
    public IReadOnlyList<VocabularyEntry> SavedSensesForContextExplain(ContextExplainResult explain)
        => string.IsNullOrWhiteSpace(explain.Answer.Term)
            ? []
            : _store.FindHeadword(VocabularyKind.Word, explain.Answer.Term, explain.Answer.SourceLanguage, TargetCode);

    public string SaveContextExplainNewWord(ContextExplainResult explain)
        => Message(_store.AddWord(VocabularyEntry.ForContextExplain(explain, TargetCode), VocabularyEntry.ContextFromExplain(explain)).Result);

    public string SaveContextExplainNewSense(ContextExplainResult explain)
        => Message(_store.AddSense(VocabularyEntry.ForContextExplain(explain, TargetCode), VocabularyEntry.ContextFromExplain(explain)).Result);

    public IReadOnlyList<FamiliarWordMatch> FamiliarWords(string source)
        => FamiliarWordMatcher.Match(source, _store.Entries);

    public bool CanAddContext => !_store.IsReadOnly;

    public string AddContextFromEcho(string entryId, VocabularyContext context)
        => Message(_store.AddContextFromEcho(entryId, context));

    public string AddContextToSense(string entryId, ContextExplainResult explain)
        => Message(_store.AddContext(entryId, VocabularyEntry.ContextFromExplain(explain)));

    public string Message(VocabularyContextResult result) => result switch
    {
        VocabularyContextResult.Added => Loc.T("Vocab_ContextAdded"),
        VocabularyContextResult.Exists => Loc.T("Vocab_ContextExists"),
        VocabularyContextResult.Full => Loc.T("Vocab_ContextFull", VocabularyContext.MaxPerEntry),
        VocabularyContextResult.ReadOnly => Loc.T(_store.ReadOnlyReason == VocabularyReadOnlyReason.Unreadable ? "Vocab_UnreadableFlash" : "Vocab_ReadOnlyFlash"),
        _ => Loc.T("Vocab_SaveFailed"),
    };

    /// <summary>
    /// "Remove" on one row of the menu: deletes that one entry, and only when it is still a saved sense of this card's word
    /// (anything else is refused and nothing is deleted).
    /// </summary>
    public string RemoveSense(StudyCardItem card, StudyDeck deck, string id)
    {
        if (_store.IsReadOnly) return Message(VocabularyAddResult.ReadOnly);
        if (!SavedSenses(card, deck).Any(e => string.Equals(e.Id, id, StringComparison.Ordinal))) return Message(VocabularyAddResult.Invalid);
        return _store.Remove(id) ? Loc.T("Vocab_Removed") : Message(VocabularyAddResult.SaveFailed);
    }

    public string Message(VocabularyAddResult result) => result switch
    {
        VocabularyAddResult.Added => Loc.T("Vocab_Added"),
        VocabularyAddResult.Exists => Loc.T("Vocab_Exists"),
        VocabularyAddResult.Full => Loc.T("Vocab_Full", VocabularyStore.MaxEntries),
        VocabularyAddResult.ReadOnly => Loc.T(_store.ReadOnlyReason == VocabularyReadOnlyReason.Unreadable ? "Vocab_UnreadableFlash" : "Vocab_ReadOnlyFlash"),
        _ => Loc.T("Vocab_SaveFailed"),
    };

    /// <summary>The caption shown after a click on a star.</summary>
    public string Message(VocabularyToggleResult result) => result switch
    {
        VocabularyToggleResult.Added => Loc.T("Vocab_Added"),
        VocabularyToggleResult.Removed => Loc.T("Vocab_Removed"),
        VocabularyToggleResult.ReadOnly => Loc.T(_store.ReadOnlyReason == VocabularyReadOnlyReason.Unreadable ? "Vocab_UnreadableFlash" : "Vocab_ReadOnlyFlash"),
        VocabularyToggleResult.Full => Loc.T("Vocab_Full", VocabularyStore.MaxEntries),
        _ => Loc.T("Vocab_SaveFailed"),
    };
}
