using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using BiliIndexTranslate.App.Localization;
using BiliIndexTranslate.Core.Session;

namespace BiliIndexTranslate.App.Popup;

internal sealed partial class LookupHistoryWindow : Window
{
    private readonly LookupHistory _history;
    private readonly Action<LookupHistoryEntry>? _onStar;
    private readonly Action? _onSave;
    private readonly DispatcherTimer _feedbackTimer = new() { Interval = TimeSpan.FromMilliseconds(1600) };
    private TextBlock? _feedback;
    private bool _attached;
    private volatile bool _closed;

    public LookupHistoryWindow(LookupHistory history, Action<LookupHistoryEntry>? onStar, Action? onSave)
    {
        _history = history;
        _onStar = onStar;
        _onSave = onSave;
        InitializeComponent();
        _feedbackTimer.Tick += (_, _) => HideFeedback();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_closed || _attached) return;
        _attached = true;
        _history.Changed += OnHistoryChanged;
        PropertyChangedEventManager.AddHandler(Loc.Instance, OnLanguageChanged, nameof(Loc.Language));
        RefreshCards();
        SearchBox.Focus();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        if (_attached)
        {
            _history.Changed -= OnHistoryChanged;
            PropertyChangedEventManager.RemoveHandler(Loc.Instance, OnLanguageChanged, nameof(Loc.Language));
            _attached = false;
        }
        HideFeedback();
        base.OnClosed(e);
    }

    private void OnLanguageChanged(object? sender, PropertyChangedEventArgs e) => OnHistoryChanged();

    private void OnHistoryChanged()
    {
        if (_closed) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(OnHistoryChanged);
            return;
        }
        if (_closed || !IsLoaded) return;
        RefreshCards();
    }

    private void OnFilterChanged(object sender, RoutedEventArgs e)
    {
        if (_closed || !_attached || !IsLoaded) return;
        RefreshCards();
        Scroller.ScrollToTop();
    }

    private void RefreshCards()
    {
        HideFeedback();
        var filter = SelectionFilter.IsChecked == true ? LookupHistoryFilter.Text
            : VisionFilter.IsChecked == true ? LookupHistoryFilter.Vision : LookupHistoryFilter.All;
        var entries = _history.Query(SearchBox.Text, filter);
        var count = _history.Items.Count;
        CountText.Text = count == 1 ? Loc.T("Lookup_One") : Loc.T("Lookup_Count", count);
        ClearButton.Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
        EmptyText.Text = count == 0 ? Loc.T("Lookup_Empty") : Loc.T("Lookup_NoMatches");
        EmptyText.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Cards.ItemsSource = entries.Select(entry => new Card(entry, _onStar is not null)).ToArray();
    }

    private void OnPreviewKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        Close();
    }

    private void OnClear(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, Loc.T("Lookup_ClearConfirm"), Title, MessageBoxButton.YesNo,
            MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        _history.Clear();
        _onSave?.Invoke();
    }

    private void OnRemove(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Card card } && _history.Remove(card.Entry)) _onSave?.Invoke();
    }

    private void OnCopy(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Card card, Tag: TextBlock feedback }) return;
        try
        {
            Clipboard.SetText(card.Entry.Translation);
            Flash(feedback, Loc.T("Popup_Copied"));
        }
        catch (ExternalException) { Flash(feedback, Loc.T("Popup_ClipboardBusy")); }
    }

    private void OnStar(object sender, RoutedEventArgs e)
    {
        if (_onStar is null || sender is not Button { DataContext: Card card, Tag: TextBlock feedback }) return;
        try
        {
            _onStar(card.Entry);
            Flash(feedback, Loc.T("Vocab_Added"));
        }
        catch (InvalidOperationException) { Flash(feedback, Loc.T("Vocab_SaveFailed")); }
    }

    private void Flash(TextBlock feedback, string message)
    {
        HideFeedback();
        _feedback = feedback;
        feedback.Text = message;
        feedback.Visibility = Visibility.Visible;
        _feedbackTimer.Start();
    }

    private void HideFeedback()
    {
        _feedbackTimer.Stop();
        if (_feedback is not null) _feedback.Visibility = Visibility.Collapsed;
        _feedback = null;
    }

    private sealed class Card(LookupHistoryEntry entry, bool canStar)
    {
        public LookupHistoryEntry Entry { get; } = entry;
        public string Kind { get; } = entry.IsVision ? Loc.T("Lookup_Vision") : Loc.T("Lookup_Selection");
        public string AppName { get; } = entry.SourceApp.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? entry.SourceApp[..^4] : entry.SourceApp;
        public string Time { get; } = entry.CreatedAt.LocalDateTime.ToString(
            entry.CreatedAt.LocalDateTime.Date == DateTime.Today ? "HH:mm" : "MMM d, HH:mm", CultureInfo.CurrentCulture);
        public Visibility AppVisibility => string.IsNullOrWhiteSpace(AppName) ? Visibility.Collapsed : Visibility.Visible;
        public Visibility SourceVisibility { get; } = string.IsNullOrWhiteSpace(entry.SourceText) ? Visibility.Collapsed : Visibility.Visible;
        public Visibility StarVisibility { get; } = canStar && !string.IsNullOrWhiteSpace(entry.SourceText) ? Visibility.Visible : Visibility.Collapsed;
    }
}
