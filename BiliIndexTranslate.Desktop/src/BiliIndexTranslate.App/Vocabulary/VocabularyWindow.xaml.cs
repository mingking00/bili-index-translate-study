using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using BiliIndexTranslate.App.Localization;
using BiliIndexTranslate.App.Popup;
using BiliIndexTranslate.Core.Diagnostics;
using BiliIndexTranslate.Core.Speech;
using BiliIndexTranslate.Core.Vocabulary;

namespace BiliIndexTranslate.App.Vocabulary;

/// <summary>One line of the list: the entry and the texts shown for it (single line each).</summary>
internal sealed class VocabularyRow
{
    public VocabularyRow(VocabularyEntry entry)
    {
        Entry = entry;
        Text = VocabularyEntry.NormalizeText(entry.Text);
        // The meaning tells apart the several senses saved for one word; the sentence count says what each one has.
        var preview = VocabularyEntry.NormalizeText(entry.Kind == VocabularyKind.Word ? entry.Meaning : entry.Translation);
        var contexts = entry.Contexts?.Count ?? 0;
        Preview = contexts > 0 ? (preview.Length > 0 ? preview + " · " : string.Empty) + Loc.T("Vocab_ContextCount", contexts) : preview;
        KindLabel = Loc.T(entry.Kind == VocabularyKind.Word ? "Vocab_KindWord" : "Vocab_KindSentence");
        AddedLabel = entry.AddedAt.ToLocalTime().ToString("d", CultureInfo.CurrentCulture);
    }

    public VocabularyEntry Entry { get; }
    public string Text { get; }
    public string Preview { get; }
    public string KindLabel { get; }
    public string AddedLabel { get; }

    public override string ToString() => Text;
}

/// <summary>
/// The vocabulary book: search, delete, clear, export to Anki and the backup file (export, import after a preview). Follows the store, so a star clicked on a card shows up
/// here at once. Opened from the tray menu or with <c>--vocabulary</c>.
/// </summary>
public partial class VocabularyWindow : Window
{
    private readonly VocabularyStore _store;
    private readonly SpeechPlayer _speech;
    private readonly DiagnosticsLog? _log;
    private readonly ObservableCollection<VocabularyRow> _rows = [];
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromMinutes(1) };
    private bool _attached;
    private bool _closed;
    private DateTime _timelineDate;
    private bool _exporting;
    private bool _importing;
    private bool _refreshing;
    private ContextReviewSession? _reviewSession;
    private VocabularyMastery _mastery;
    private bool IsFiltered => _mastery != VocabularyMastery.All || !string.IsNullOrWhiteSpace(SearchBox.Text);

    internal VocabularyWindow(VocabularyStore store, SpeechPlayer speech, DiagnosticsLog? log = null)
    {
        InitializeComponent();
        _store = store;
        _speech = speech;
        _log = log;
        MasteryAll.Checked += (_, _) => SetMastery(VocabularyMastery.All);
        MasteryNeedsPractice.Checked += (_, _) => SetMastery(VocabularyMastery.NeedsPractice);
        MasteryUnpracticed.Checked += (_, _) => SetMastery(VocabularyMastery.Unpracticed);
        MasteryMastered.Checked += (_, _) => SetMastery(VocabularyMastery.Mastered);
        PropertyChangedEventManager.AddHandler(Loc.Instance, OnLanguageChanged, nameof(Loc.Language));
        EntryList.ItemsSource = _rows;
        EntryList.SelectionChanged += (_, _) =>
        {
            if (_refreshing) return; // Refresh rebuilds the selection and updates the details once at its end
            UpdateButtons();
            ShowDetails();
        };
        // Why the book cannot be changed, and whether a damaged file was set aside when it loaded: an empty book
        // must not look like lost words without saying where the old file is.
        if (_store.ReadOnlyReason == VocabularyReadOnlyReason.Unreadable)
            Loc.Bind(ReadOnlyNotice, System.Windows.Controls.TextBlock.TextProperty, "Vocab_UnreadableNotice");
        if (_store.SetAsideFileName is { } setAside)
        {
            SetAsideNotice.Text = Loc.T("Vocab_SetAsideNotice", setAside);
            SetAsideNotice.Visibility = Visibility.Visible;
        }
        Refresh();
        _clock.Tick += (_, _) => RefreshDates();
        Activated += (_, _) => RefreshDates();
        Loaded += (_, _) =>
        {
            if (_closed || _attached) return;
            _attached = true;
            _store.Changed += OnStoreChanged;
            _clock.Start();
        };
        Closed += (_, _) =>
        {
            _closed = true;
            if (_attached)
            {
                _attached = false;
                _clock.Stop();
                _store.Changed -= OnStoreChanged;
            }
            _speech.Stop();
        };
    }

    private void OnLanguageChanged(object? sender, PropertyChangedEventArgs e) => Refresh();

    private void SetMastery(VocabularyMastery mastery)
    {
        _mastery = mastery;
        Refresh();
    }

    private void OnStoreChanged()
    {
        if (_closed) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(OnStoreChanged);
            return;
        }
        if (IsLoaded) Refresh();
    }

    private void Refresh()
    {
        var selected = EntryList.SelectedItems.OfType<VocabularyRow>().Select(r => r.Entry.Id).ToHashSet(StringComparer.Ordinal);
        var all = _store.Entries;
        UpdateHealth(all, DateTimeOffset.Now);
        var search = VocabularyEntry.Filter(all, SearchBox.Text);
        var shown = VocabularyMasteryFilter.Filter(search, _mastery);
        MasteryAll.Content = Loc.T("Vocab_MasteryAll", search.Count);
        MasteryNeedsPractice.Content = Loc.T("Vocab_MasteryNeedsPractice", VocabularyMasteryFilter.Count(search, VocabularyMastery.NeedsPractice));
        MasteryUnpracticed.Content = Loc.T("Vocab_MasteryUnpracticed", VocabularyMasteryFilter.Count(search, VocabularyMastery.Unpracticed));
        MasteryMastered.Content = Loc.T("Vocab_MasteryMastered", VocabularyMasteryFilter.Count(search, VocabularyMastery.Mastered));

        _refreshing = true;
        try
        {
            _rows.Clear();
            foreach (var entry in shown) _rows.Add(new VocabularyRow(entry));
            foreach (var row in _rows.Where(r => selected.Contains(r.Entry.Id))) EntryList.SelectedItems.Add(row);
        }
        finally { _refreshing = false; }

        CountText.Text = IsFiltered
            ? Loc.T("Vocab_CountFiltered", shown.Count, all.Count)
            : Loc.T("Vocab_Count", all.Count);
        Loc.Bind(ExportButton, ContentControl.ContentProperty, IsFiltered ? "Vocab_ExportFiltered" : "Vocab_Export");
        EmptyText.Visibility = all.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ReadOnlyNotice.Visibility = _store.IsReadOnly ? Visibility.Visible : Visibility.Collapsed;
        UpdateButtons();
        ShowDetails();
    }

    private void RefreshDates()
    {
        var now = DateTimeOffset.Now;
        UpdateHealth(_store.Entries, now);
        if (_detailEntry is not { } entry) return;
        UpdateReviewLabel(entry, now);
        if (_timelineDate != now.Date) ShowContexts(VocabularyDetails.For(entry), now);
    }

    private void UpdateHealth(IReadOnlyList<VocabularyEntry> entries, DateTimeOffset now)
    {
        MemoryHealthStrip.Visibility = entries.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        var health = FsrsScheduler.Summarize(entries, now);
        DueCountText.Text = Loc.T("Vocab_DueCount", health.DueCount);
        DueCountText.SetResourceReference(TextBlock.ForegroundProperty, health.DueCount > 0 ? "Popup.Accent" : "Ui.TextSecondary");
        LearningCountText.Text = Loc.T("Vocab_LearningCount", health.LearningCount);
        StableCountText.Text = Loc.T("Vocab_StableCount", health.StableCount);
        UnpracticedCountText.Text = Loc.T("Vocab_UnpracticedCount", health.UnpracticedCount);
        ReviewDueButton.Visibility = health.DueCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateForecast(ReviewForecast.Build(entries, now));
    }

    internal void UpdateForecast(ReviewForecastSummary forecast)
    {
        static string Label(int offset) => offset == 0
            ? Loc.T("Vocab_ForecastToday") : Loc.T("Vocab_ForecastOffset", offset);

        ForecastSummary.Text = forecast.TotalDueInWindow == 0
            ? Loc.T("Vocab_ForecastClear")
            : Loc.T("Vocab_ForecastSummary", forecast.TotalDueInWindow, Label(forecast.PeakDayOffset),
                forecast.TodayRetention.ToString("0%", CultureInfo.CurrentCulture));
        ForecastBars.ItemsSource = forecast.Days.Select(day => new
        {
            Label = Label(day.DayOffset),
            Count = day.DueCount == 0 ? string.Empty : day.DueCount.ToString(CultureInfo.CurrentCulture),
            BarHeight = 4 + Math.Round(24.0 * day.DueCount / Math.Max(1, forecast.PeakDueCount)),
            IsPeak = forecast.PeakDueCount > 0 && day.DayOffset == forecast.PeakDayOffset,
        }).ToArray();
    }

    private void UpdateButtons()
    {
        var readOnly = _store.IsReadOnly;
        ReviewStartButton.IsEnabled = _store.Count > 0;
        DeleteButton.IsEnabled = !readOnly && EntryList.SelectedItems.Count > 0;
        ClearButton.IsEnabled = !readOnly && _store.Count > 0;
        ExportButton.IsEnabled = !_exporting && _rows.Count > 0;
        // A backup is the whole book as version 2: a book from a newer version is not backed up here (that would drop what the newer version added).
        ExportBackupButton.IsEnabled = !_exporting && _store.Count > 0 && !readOnly;
        ImportBackupButton.IsEnabled = !_exporting && !_importing && !readOnly;
    }

    // ---- details ------------------------------------------------------------------------------

    private VocabularyEntry? _detailEntry;

    /// <summary>Shows the selected entry in the detail area; with none or several selected, a hint instead.</summary>
    private void ShowDetails()
    {
        var selected = EntryList.SelectedItems.OfType<VocabularyRow>().ToList();
        var shownId = selected.Count == 1 ? selected[0].Entry.Id : null;
        if (!string.Equals(shownId, _detailEntry?.Id, StringComparison.Ordinal))
        {
            _speech.Stop(); // another entry (or none): stop reading the old one and drop its notice
            SpeechNotice.Visibility = Visibility.Collapsed;
        }
        if (selected.Count != 1)
        {
            _detailEntry = null;
            DetailContent.Visibility = Visibility.Collapsed;
            DetailHint.Visibility = Visibility.Visible;
            DetailHint.Text = selected.Count == 0 ? Loc.T("Vocab_DetailNone") : Loc.T("Vocab_DetailMany", selected.Count);
            DetailScroll.ScrollToTop();
            return;
        }

        var entry = selected[0].Entry;
        var d = VocabularyDetails.For(entry);
        var isWord = entry.Kind == VocabularyKind.Word;
        _detailEntry = entry;
        DetailHint.Visibility = Visibility.Collapsed;
        DetailContent.Visibility = Visibility.Visible;
        DetailText.Text = d.Text;
        AutomationProperties.SetName(DetailText, d.Text);
        SpeakTextButton.IsEnabled = d.Text.Length > 0;

        SetField(ReadingRow, DetailReading, "Vocab_DetailReading", d.Reading);
        SetField(GrammarRow, DetailGrammar, "Vocab_DetailGrammar", d.Grammar);
        SetField(MeaningRow, DetailMeaning, isWord ? "Vocab_DetailMeaning" : "Vocab_DetailTranslation", d.Meaning);
        SetField(NuanceRow, DetailNuance, "Vocab_DetailNuance", d.Nuance);
        SetField(MemoryAidRow, DetailMemoryAid, "Vocab_DetailMemoryAid", d.MemoryAid);
        SetField(CollocationsRow, DetailCollocations, "Vocab_DetailCollocations", d.Collocations);
        SetField(ExampleRow, DetailExampleSource, "Vocab_DetailExample", d.ExampleSource);
        SetField(ExampleTargetRow, DetailExampleTarget, "Vocab_DetailExampleTranslation", d.ExampleTarget);
        var now = DateTimeOffset.Now;
        ShowContexts(d, now);
        UpdateReviewLabel(entry, now);
        SetField(LanguagesRow, DetailLanguages, "Vocab_DetailLanguages", LanguagesText(d));
        SetField(AddedRow, DetailAdded, "Vocab_DetailAdded", entry.AddedAt.ToLocalTime().ToString("f", CultureInfo.CurrentCulture));
        DetailScroll.ScrollToTop();
    }

    private void UpdateReviewLabel(VocabularyEntry entry, DateTimeOffset now)
    {
        var review = entry.Review;
        var label = review.Right > 0 || review.Wrong > 0 ? Loc.T("Vocab_ReviewCount", review.Right, review.Wrong) : string.Empty;
        if (review.Fsrs?.NextDueAt is { } due)
        {
            var days = (due.ToLocalTime().Date - now.Date).Days;
            var hint = due <= now ? Loc.T("Vocab_DueNow") : days switch
            {
                0 => Loc.T("Vocab_DueToday", due.ToLocalTime().ToString("t", CultureInfo.CurrentCulture)),
                1 => Loc.T("Vocab_DueTomorrow"),
                _ => Loc.T("Vocab_DueInDays", days),
            };
            label = label.Length == 0 ? hint : label + " · " + hint;
        }
        SetField(ReviewRow, DetailReview, "Vocab_DetailReview", label);
    }

    private void ShowContexts(VocabularyDetails details, DateTimeOffset now)
    {
        _timelineDate = now.Date;
        DetailContexts.Children.Clear();
        ContextsRow.Visibility = details.Contexts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var line in details.Contexts.OrderByDescending(c => c.AddedAt))
        {
            var row = new DockPanel { Margin = new Thickness(0, 5, 0, 2) };
            var date = new TextBlock
            {
                Text = RelativeEncounterDate.Format(line.AddedAt, now, Loc.Instance.Language),
                FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center,
            };
            date.SetResourceReference(TextBlock.ForegroundProperty, "Popup.TextSecondary");
            var pill = new Border
            {
                Child = date, CornerRadius = new CornerRadius(10), Padding = new Thickness(6, 2, 6, 2),
                Width = 86, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 10, 0),
                ToolTip = line.AddedAt.ToLocalTime().ToString("f", CultureInfo.CurrentCulture),
            };
            pill.SetResourceReference(Border.BackgroundProperty, "Popup.SurfaceAlt");
            row.Children.Add(pill);

            var speak = new Button();
            speak.SetResourceReference(StyleProperty, "SpeakContext");
            DockPanel.SetDock(speak, Dock.Right);
            AutomationProperties.SetName(speak, Loc.T("Vocab_SpeakContext") + " · " + line.Text);
            speak.Click += (_, _) => Speak(line.Text, "context");
            row.Children.Add(speak);

            var block = new TextBlock { TextWrapping = TextWrapping.Wrap, LineHeight = 21 };
            ReviewPresentation.RenderSentence(block, line, review: false);
            AutomationProperties.SetName(block, Loc.T("Vocab_DetailContexts") + ": " + line.Text);
            row.Children.Add(block);
            DetailContexts.Children.Add(row);
        }
    }

    /// <summary>Fills one field and hides its row when there is no text. The value reads as "label: text" to a screen reader.</summary>
    private static void SetField(Panel row, TextBlock value, string labelKey, string text)
    {
        row.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        value.Text = text;
        AutomationProperties.SetName(value, text.Length > 0 ? Loc.T(labelKey) + ": " + text : string.Empty);
    }

    private static string LanguagesText(VocabularyDetails d)
    {
        var ui = Loc.Instance.Language;
        string Name(string tag) => LanguageNames.For(tag, ui);
        if (d.SourceLanguage.Length > 0 && d.TargetLanguage.Length > 0) return Name(d.SourceLanguage) + " → " + Name(d.TargetLanguage);
        if (d.TargetLanguage.Length > 0) return "→ " + Name(d.TargetLanguage);
        return d.SourceLanguage.Length > 0 ? Name(d.SourceLanguage) : string.Empty;
    }

    private void OnSpeakTextClick(object sender, RoutedEventArgs e) => Speak(_detailEntry?.Text, "original");

    private void OnSpeakExampleClick(object sender, RoutedEventArgs e) => Speak(_detailEntry?.ExampleSource, "example");

    /// <summary>Reads text aloud like the cards do: Shift+click is slow, no installed voice for the language shows the same notice.</summary>
    private void Speak(string? text, string what)
    {
        if (_detailEntry is not { } entry || string.IsNullOrWhiteSpace(text)) return;
        var slow = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        var lang = SpeechLanguage.Guess(text, entry.SourceLanguage);
        _log?.Info("speech", $"speak vocabulary {what} (lang {lang}{(slow ? ", slow" : string.Empty)}, {text.Length} chars)");
        var result = _speech.TrySpeak(text, lang, slow);
        if (result == SpeakResult.Started)
        {
            SpeechNotice.Visibility = Visibility.Collapsed;
            return;
        }
        SpeechNotice.Text = SpeechMessages.For(result, lang);
        SpeechNotice.Visibility = Visibility.Visible;
        DetailScroll.ScrollToTop();
    }

    private void OnSearchChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => Refresh();

    private void OnListKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Delete) return;
        DeleteSelected();
        e.Handled = true;
    }

    private void OnDelete(object sender, RoutedEventArgs e) => DeleteSelected();

    private void DeleteSelected()
    {
        if (_store.IsReadOnly) return;
        var ids = EntryList.SelectedItems.OfType<VocabularyRow>().Select(r => r.Entry.Id).ToList();
        if (ids.Count == 0) return;
        StatusText.Text = string.Empty;
        if (!_store.RemoveMany(ids)) StatusText.Text = Loc.T("Vocab_SaveFailed");
    }

    private void OnClear(object sender, RoutedEventArgs e)
    {
        if (_store.IsReadOnly || _store.Count == 0) return;
        var answer = MessageBox.Show(this, Loc.T("Vocab_ClearConfirm", _store.Count), Loc.T("Vocab_Title"),
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;
        StatusText.Text = string.Empty;
        if (!_store.Clear()) StatusText.Text = Loc.T("Vocab_SaveFailed");
    }

    private async void OnExport(object sender, RoutedEventArgs e)
    {
        if (_exporting) return;
        try
        {
            // Snapshot exactly the rows on screen before opening the file dialog.
            var filtered = IsFiltered;
            var entries = _rows.Select(row => row.Entry).ToArray();
            if (entries.Length == 0) return;
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = Loc.T("Vocab_ExportTitle"),
                Filter = "Text (*.txt)|*.txt",
                DefaultExt = ".txt",
                AddExtension = true,
                OverwritePrompt = true,
                FileName = "BiliIndexTranslate-anki-" + DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".txt",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            };
            if (dialog.ShowDialog(this) != true) return;

            _exporting = true;
            UpdateButtons();
            var target = dialog.FileName;
            await Task.Run(() => AnkiExport.WriteFile(target, entries));
            _log?.Info("vocab", $"exported {entries.Length} entries to Anki text{(filtered ? " (filtered)" : string.Empty)}");
            StatusText.Text = Loc.T(filtered ? "Vocab_ExportFilteredSaved" : "Vocab_ExportSaved", entries.Length, Path.GetFileName(target));
        }
        catch (Exception ex)
        {
            _log?.Warn("vocab", $"export failed ({ex.GetType().Name})");
            StatusText.Text = Loc.T("Vocab_ExportFailed", ex.Message);
        }
        finally
        {
            _exporting = false;
            UpdateButtons();
        }
    }
    // ---- backup -------------------------------------------------------------------------------

    private async void OnExportBackup(object sender, RoutedEventArgs e)
    {
        if (_exporting || _store.IsReadOnly) return;
        try
        {
            // The whole book (not the filtered list), newest first, taken here on the UI thread.
            var entries = _store.Entries;
            if (entries.Count == 0) return;
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = Loc.T("Vocab_BackupExportTitle"),
                Filter = Loc.T("Vocab_BackupFilter"),
                DefaultExt = ".json",
                AddExtension = true,
                OverwritePrompt = true,
                FileName = "bili-index-translate-vocabulary-" + DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".json",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            };
            if (dialog.ShowDialog(this) != true) return;

            _exporting = true;
            UpdateButtons();
            var target = dialog.FileName;
            var by = "desktop " + (typeof(VocabularyWindow).Assembly.GetName().Version?.ToString(3) ?? "?");
            await Task.Run(() => VocabularyBackup.WriteFile(target, entries, by, DateTimeOffset.UtcNow));
            _log?.Info("vocab", $"exported a backup of {entries.Count} entries");
            StatusText.Text = Loc.T("Vocab_BackupExportSaved", entries.Count, Path.GetFileName(target));
        }
        catch (Exception ex)
        {
            _log?.Warn("vocab", $"backup export failed ({ex.GetType().Name})");
            StatusText.Text = Loc.T("Vocab_ExportFailed", ex.Message);
        }
        finally
        {
            _exporting = false;
            UpdateButtons();
        }
    }

    private async void OnImportBackup(object sender, RoutedEventArgs e)
    {
        if (_importing || _exporting || _store.IsReadOnly) return;
        try
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = Loc.T("Vocab_BackupImportTitle"),
                Filter = Loc.T("Vocab_BackupFilter"),
                CheckFileExists = true,
                Multiselect = false,
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            };
            if (dialog.ShowDialog(this) != true) return;

            _importing = true;
            UpdateButtons();
            StatusText.Text = string.Empty;
            var path = dialog.FileName;
            VocabularyBackupReadResult read;
            try
            {
                read = await Task.Run(() => VocabularyBackup.ReadFile(path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                _log?.Warn("vocab", $"backup file could not be read ({ex.GetType().Name})");
                StatusText.Text = Loc.T("Vocab_ImportReadFailed", ex.Message);
                return;
            }
            if (read.Content is not { } backup)
            {
                StatusText.Text = read.Failure switch
                {
                    VocabularyBackupFailure.TooNew => Loc.T("Vocab_ImportTooNew"),
                    VocabularyBackupFailure.TooBig => Loc.T("Vocab_ImportTooBig", VocabularyBackup.MaxFileBytes / (1024 * 1024)),
                    _ => Loc.T("Vocab_ImportNotBackup"),
                };
                return;
            }

            // The preview: what an import would do now. Nothing is written until the user says yes.
            if (_store.PreviewImport(backup) is not { } plan)
            {
                StatusText.Text = Loc.T("Vocab_ReadOnlyFlash");
                return;
            }
            var c = plan.Counts;
            var name = Path.GetFileName(path);
            if (!plan.Changed)
            {
                MessageBox.Show(this, Loc.T("Vocab_ImportNothing", name, c.Same + c.Duplicate, c.Kept, c.OverCapacity, c.Invalid),
                    Loc.T("Vocab_BackupImportTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var answer = MessageBox.Show(this, Loc.T("Vocab_ImportPreview", name, c.New, c.Same + c.Duplicate, c.Kept, c.OverCapacity, c.Invalid),
                Loc.T("Vocab_BackupImportTitle"), MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes) return;

            // The store plans again under its lock: the book may have changed while the dialog was open.
            var outcome = _store.Import(backup);
            switch (outcome.Result)
            {
                case VocabularyImportResult.Imported:
                case VocabularyImportResult.Unchanged:
                    var done = outcome.Plan!.Counts;
                    StatusText.Text = Loc.T("Vocab_ImportDone", done.New, done.Same + done.Duplicate, done.Kept, done.OverCapacity, done.Invalid);
                    break;
                case VocabularyImportResult.ReadOnly:
                    StatusText.Text = Loc.T("Vocab_ReadOnlyFlash");
                    break;
                default:
                    StatusText.Text = Loc.T("Vocab_SaveFailed");
                    break;
            }
        }
        finally
        {
            _importing = false;
            UpdateButtons();
        }
    }

    // ---- R3 offline 3-sentence review ---------------------------------------------------------

    private void OnReviewStart(object sender, RoutedEventArgs e) => StartReview();

    private void OnReviewDue(object sender, RoutedEventArgs e) => StartReview(dueOnly: true);

    private void StartReview() => StartReview(dueOnly: false);

    private void StartReview(bool dueOnly)
    {
        StatusText.Text = string.Empty;
        var entries = _store.Entries;
        var now = DateTimeOffset.UtcNow;
        if (dueOnly) entries = entries.Where(entry => FsrsScheduler.IsDue(entry, now)).ToArray();
        if (entries.Count == 0)
        {
            StatusText.Text = Loc.T("Review_Empty");
            return;
        }

        var round = ContextReviewPlanner.PlanFsrsRound(entries, now);
        if (round.Questions.Count == 0)
            round = ContextReviewPlanner.PlanLegacyFlipRound(entries);
        else if (!dueOnly && round.Questions.Count < ContextReviewPlanner.DefaultRoundSize)
            StatusText.Text = Loc.T("Review_NeedMore", round.Questions.Count);

        if (round.Questions.Count == 0)
        {
            StatusText.Text = Loc.T("Review_Empty");
            return;
        }

        _reviewSession = new ContextReviewSession(
            round,
            isReadOnly: _store.IsReadOnly,
            recordReview: (id, remembered) => _store.RecordReview(id, remembered),
            reloadBeforeRetry: Refresh);
        ShowReviewStep();
    }

    private void OnReviewReveal(object sender, RoutedEventArgs e) => RevealReview();
    private void OnReviewRemember(object sender, RoutedEventArgs e) => RateReview(remembered: true);
    private void OnReviewAgain(object sender, RoutedEventArgs e) => RateReview(remembered: false);
    private void OnReviewSkip(object sender, RoutedEventArgs e) => SkipReview();
    private void OnReviewClose(object sender, RoutedEventArgs e) => CloseReview();
    private void OnReviewSpeak(object sender, RoutedEventArgs e) => SpeakReview();

    private void OnReviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!ReviewPanel.IsVisible || _reviewSession is not { } session || SearchBox.IsKeyboardFocusWithin
            || Keyboard.FocusedElement is TextBoxBase || e.OriginalSource is TextBoxBase) return;
        ReviewPresentation.HandleKey(e, session, ReviewRevealButton, ReviewAnotherRoundButton,
            RevealReview, RateReview, SkipReview, SpeakReview, StartReview, CloseReview);
    }

    private void SpeakReview()
    {
        if (_reviewSession is { } session) ReviewPresentation.Speak(session, _store, _speech, ReviewSpeechNotice);
    }

    private void RevealReview()
    {
        if (_reviewSession?.CurrentQuestion is not { } q || !_reviewSession.Reveal()) return;
        RenderQuestion(q, revealed: true);
        ReviewScroll.Focus();
        ReviewAnswerPanel.BringIntoView();
    }

    private void RateReview(bool remembered)
    {
        if (_reviewSession is null) return;
        var status = _reviewSession.Rate(remembered);
        if (status == ContextReviewRateStatus.SaveFailed)
        {
            ReviewErrorText.Text = Loc.T("Review_SaveFailed");
            ReviewErrorText.Visibility = Visibility.Visible;
            return;
        }
        var preserveStatus = status == ContextReviewRateStatus.Missing;
        if (preserveStatus)
            StatusText.Text = Loc.T("Review_Missing");
        ShowReviewStep(preserveStatus);
    }

    private void SkipReview()
    {
        if (_reviewSession?.Skip() == true) ShowReviewStep();
    }

    private void CloseReview()
    {
        _speech.Stop();
        _reviewSession?.Close();
        _reviewSession = null;
        ReviewPanel.Visibility = Visibility.Collapsed;
        VocabMainGrid.Visibility = Visibility.Visible;
        ReviewStartButton.Focus();
    }

    private void ShowReviewStep(bool preserveStatus = false)
    {
        if (_reviewSession is not { } session) return;
        _speech.Stop();
        ReviewSpeechNotice.Visibility = ReviewErrorText.Visibility = Visibility.Collapsed;
        ReviewPanel.Visibility = Visibility.Visible;
        ReviewReadOnlyBanner.Visibility = session.IsReadOnly ? Visibility.Visible : Visibility.Collapsed;
        ReviewQuestionPanel.Visibility = session.IsFinished ? Visibility.Collapsed : Visibility.Visible;
        ReviewSummaryPanel.Visibility = session.IsFinished ? Visibility.Visible : Visibility.Collapsed;
        VocabMainGrid.Visibility = session.IsFinished ? Visibility.Visible : Visibility.Collapsed;
        if (session.CurrentQuestion is not { } q)
        {
            ReviewRememberedCount.Text = session.RememberedCount.ToString(CultureInfo.CurrentCulture);
            ReviewPracticeCount.Text = session.PracticeAgainCount.ToString(CultureInfo.CurrentCulture);
            ReviewSkippedCount.Text = session.SkippedCount.ToString(CultureInfo.CurrentCulture);
            var doneText = Loc.T("Review_Done", session.RememberedCount, session.PracticeAgainCount, session.SkippedCount);
            if (!preserveStatus) StatusText.Text = doneText;
            AutomationProperties.SetName(ReviewSummaryPanel, doneText);
            ReviewAnotherRoundButton.Focus();
            return;
        }

        ReviewPresentation.RenderHeader(session, q, ReviewModeText, ReviewHeaderText, ReviewSteps);
        RenderQuestion(q, session.IsRevealed);
        ReviewScroll.ScrollToTop();
        ReviewRevealButton.Focus();
    }

    private void RenderQuestion(ContextReviewQuestion q, bool revealed)
    {
        ReviewPresentation.RenderQuestion(q, revealed, ReviewPromptText, ReviewKeysText, ReviewMeaningText, ReviewEvidenceText);
        ReviewAnswerPanel.Visibility = revealed ? Visibility.Visible : Visibility.Collapsed;
        ReviewRevealButton.Visibility = revealed ? Visibility.Collapsed : Visibility.Visible;
        ReviewRememberButton.Visibility = ReviewAgainButton.Visibility = revealed ? Visibility.Visible : Visibility.Collapsed;
    }
}
