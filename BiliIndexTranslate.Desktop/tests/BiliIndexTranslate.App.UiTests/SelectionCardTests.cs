using System.Runtime.CompilerServices;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Tools;
using Xunit;
using Xunit.Abstractions;

namespace BiliIndexTranslate.App.UiTests;

/// <summary>
/// Main flow, end to end against the real app: select text in a window → the card appears and fills in
/// while the answer streams → Esc closes it. Every test starts its own mock service, target window and app.
/// </summary>
public class SelectionCardTests
{
    private static readonly string Full = MockUpstream.FullText;

    private readonly ITestOutputHelper _output;

    public SelectionCardTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void Select_shows_streamed_card_and_escape_closes_it()
    {
        using var ui = new UiSession(Name());
        ui.Guard(() =>
        {
            ui.SelectAll();
            ui.WaitForCardText(Full);

            var chat = Assert.Single(ui.Mock.ChatRequests);
            Assert.True(chat.Stream, "the card should ask for a streamed answer");
            Assert.Equal("Index-Translate-9B", chat.Model);

            ui.PressEscape();
            Assert.True(ui.WaitForCardGone(), "card still visible 8 s after Esc");
        });
    }

    [Fact]
    public void TwoSentenceSelection_ReachesTheRequestIntact_AndShowsTheWordCount()
    {
        const string source = "The crew put off the launch when thick fog rolled in.\r\nThey will try again at dawn.";
        using var ui = new UiSession(Name(), targetText: source);
        ui.Guard(() =>
        {
            ui.SelectAll();
            ui.WaitForCardText(Full);
            Assert.Equal(source.ReplaceLineEndings(), RequestedText(Assert.Single(ui.Mock.ChatRequests)).ReplaceLineEndings());
            var count = Retry.WhileNull(() => ui.FindInApp("SelectionCount"), TimeSpan.FromSeconds(3)).Result;
            Assert.Equal("17 words", count?.Name);
            Assert.NotNull(ui.FindInApp("RereadButton"));
            ui.SaveCardPng("paragraph-selection.png");
        });
    }

    [Fact]
    public void ExplicitReread_ReplacesOneWordWithTheFullSelection()
    {
        const string source = "Launch.\r\nThe crew will try again at dawn.";
        using var ui = new UiSession(Name(), uiaSelectionEvents: false, targetText: source);
        ui.Guard(() =>
        {
            ui.SelectWithShiftEnd();
            ui.WaitForCardText(Full);
            Assert.Equal("Launch.", RequestedText(Assert.Single(ui.Mock.ChatRequests)));
            var button = Retry.WhileNull(() => ui.FindInApp("RereadButton"), TimeSpan.FromSeconds(3)).Result;
            Assert.NotNull(button);

            // Grow the selection without a mouse/key trigger. Only the explicit action should translate it.
            var box = ui.TargetWindow.FindFirstDescendant(ui.Automation.ConditionFactory.ByAutomationId("SourceText"));
            Assert.NotNull(box);
            box.Patterns.Text.Pattern.DocumentRange.Select();
            button.AsButton().Invoke();
            var corrected = Retry.WhileFalse(() => ui.Mock.ChatRequests.Count >= 2, TimeSpan.FromSeconds(6));
            Assert.True(corrected.Success, ui.DiagnosticsLog());
            Assert.Equal(source.ReplaceLineEndings(), RequestedText(ui.Mock.ChatRequests[1]).ReplaceLineEndings());
            ui.WaitForCardText(Full);
            Assert.True(Retry.WhileFalse(() => ui.FindInApp("SelectionCount")?.Name == "8 words",
                TimeSpan.FromSeconds(3)).Success, ui.DiagnosticsLog());
            Assert.Null(ui.FindInApp("RereadButton"));
            Assert.Contains("clipboard", ui.CaptionText());
            Assert.Equal(2, ui.Mock.ChatRequests.Count);
        });
    }

    private static string RequestedText(RecordedRequest request)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(request.Body);
        var message = doc.RootElement.GetProperty("messages").EnumerateArray()
            .Single(m => m.GetProperty("role").GetString() == "user");
        return message.GetProperty("content").GetString()!;
    }

    [Fact]
    public void Card_fills_in_while_streaming()
    {
        using var ui = new UiSession(Name());
        ui.Guard(() =>
        {
            ui.SelectAll();
            var seen = ui.WaitForCardText(Full);

            // Segments are 400 ms apart, so a poller every ~25 ms should catch at least one state with part of the text.
            var partial = seen.Where(s => !string.IsNullOrEmpty(s.Text) && s.Text != Full && Full.StartsWith(s.Text!, StringComparison.Ordinal)).ToList();
            Assert.True(partial.Count >= 1,
                "never saw a partial text; states: " + string.Join(" ; ", seen.Select(s => $"'{s.Text}' [{s.Caption}]")));
            Assert.Contains(seen, s => s.Caption?.Contains("streaming", StringComparison.OrdinalIgnoreCase) == true);
        });
    }

    [Fact]
    public void Same_selection_again_is_served_from_the_cache()
    {
        using var ui = new UiSession(Name());
        ui.Guard(() =>
        {
            ui.SelectAll();
            ui.WaitForCardText(Full);
            ui.PressEscape();
            Assert.True(ui.WaitForCardGone(), "card still visible after Esc");
            var before = ui.Mock.ChatRequests.Count;
            Assert.Equal(1, before);

            ui.ClearSelection(); // select "elsewhere": a click collapses the selection
            ui.SelectAll();
            var seen = ui.WaitForCardText(Full);

            Assert.All(seen, s => Assert.Equal(Full, s.Text)); // complete from the first frame, no streaming
            Thread.Sleep(1500);
            Assert.Equal(before, ui.Mock.ChatRequests.Count);
        });
    }

    [Fact]
    public void Http_412_shows_an_error_card()
    {
        using var ui = new UiSession(Name(), failWithStatus: 412);
        ui.Guard(() =>
        {
            ui.SelectAll();
            var error = ui.WaitForError();
            Assert.Contains("412", error);
            Assert.NotEmpty(ui.Mock.ChatRequests);
            Assert.Null(ui.FindInApp("SpeakButton")); // collapsed on the error card, so not in the UIA tree
        });
    }

    [Fact]
    public void First_answer_503_is_retried_once_and_the_card_shows_the_translation()
    {
        using var ui = new UiSession(Name());
        ui.Mock.FailFirstChatRequests(1, 503);
        ui.Guard(() =>
        {
            ui.SelectAll();
            ui.WaitForCardText(Full);

            Assert.Equal(2, ui.Mock.ChatRequests.Count);
            var logged = Retry.WhileFalse(() => ui.DiagnosticsLog().Contains("retry 1/2 after HTTP 503", StringComparison.Ordinal), TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(100));
            Assert.False(logged.TimedOut, "no retry line in the log: " + ui.DiagnosticsLog());
        });
    }

    [Fact]
    public void Speak_button_appears_on_the_final_card_and_logs_one_request()
    {
        using var ui = new UiSession(Name());
        ui.Guard(() =>
        {
            ui.SelectAll();
            ui.WaitForCardText(Full);

            var button = Retry.WhileNull(() => ui.FindInApp("SpeakButton"), TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(100)).Result;
            Assert.NotNull(button);
            button.AsButton().Invoke();

            // Audio may be missing on the runner; the log line is written before the voice is asked, so it must not depend on it.
            var found = Retry.WhileFalse(() => ui.DiagnosticsLog().Contains("speak original (lang ", StringComparison.Ordinal),
                TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(200)).Success;
            Assert.True(found, "no 'speak original' log line within 5 s");
            Assert.Contains("speak original (lang en-US", ui.DiagnosticsLog(), StringComparison.Ordinal);

            // The voice lookup is synchronous, so one of these lines follows at once. Which one depends on the
            // runner's installed voices, so it is recorded, not asserted ("no voice for en-US" is a pass too).
            string[] outcomes = { "winrt voice", "sapi voice", "no voice for" };
            var voiceFound = Retry.WhileFalse(() => outcomes.Any(o => ui.DiagnosticsLog().Contains(o, StringComparison.Ordinal)),
                TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(200)).Success;
            var logText = ui.DiagnosticsLog();
            var chosen = outcomes.FirstOrDefault(o => logText.Contains(o, StringComparison.Ordinal));
            _output.WriteLine($"speech outcome: {chosen ?? "(none)"}");
            Assert.True(voiceFound, "no 'winrt voice', 'sapi voice' or 'no voice for' diagnostics line within 5 s");

            // Evidence only (the runner may have no audio device): did WinRT synthesize, and did playback report a failure?
            // Speech log lines carry engine, voice, sizes and error codes, never the text.
            if (chosen == "winrt voice")
            {
                Retry.WhileFalse(() =>
                {
                    var t = ui.DiagnosticsLog();
                    return t.Contains("winrt synthesized", StringComparison.Ordinal) || t.Contains("winrt synthesis failed", StringComparison.Ordinal);
                }, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(200));
                Thread.Sleep(1000); // a playback failure arrives after Play()
            }
            foreach (var line in ui.DiagnosticsLog().Split('\n').Where(l => l.Contains(" speech ", StringComparison.Ordinal)))
                _output.WriteLine("speech log: " + line.Trim());
        });
    }

    [Fact]
    public void Speak_with_uninstalled_voice_shows_readable_notice_that_stays_and_resets_on_reclick()
    {
        using var ui = new UiSession(Name(), customizeSettings: s => s.SourceLanguage = "uk");
        ui.Guard(() =>
        {
            ui.SelectAll();
            ui.WaitForCardText(Full);

            var cardHwnd = ui.FindCardWindow(includeHidden: false);
            Assert.NotEqual(IntPtr.Zero, cardHwnd);
            var widthBefore = ui.Automation.FromHandle(cardHwnd).BoundingRectangle.Width;

            var button = Retry.WhileNull(() => ui.FindInApp("SpeakButton"), TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(100)).Result;
            Assert.NotNull(button);
            button.AsButton().Invoke();

            var logged = Retry.WhileFalse(() => ui.DiagnosticsLog().Contains("no voice for uk-UA", StringComparison.Ordinal),
                TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(100)).Success;
            if (!logged)
            {
                _output.WriteLine("skipping missing-voice assertions because this machine has a uk-UA voice installed");
                return;
            }

            const string expected = "No Ukrainian voice is installed (Windows Settings \u2192 Time & language \u2192 Speech)";
            var notice = Retry.WhileNull(() => ui.FindInApp("NoticeText"), TimeSpan.FromSeconds(3), TimeSpan.FromMilliseconds(100)).Result;
            Assert.NotNull(notice);
            Assert.Equal(expected, notice.Name);

            var cardRect = ui.Automation.FromHandle(cardHwnd).BoundingRectangle;
            var noticeRect = notice.BoundingRectangle;
            Assert.True(noticeRect.Width > 0 && noticeRect.Height > 0, $"empty notice bounds: {noticeRect}");
            Assert.True(noticeRect.Left >= cardRect.Left && noticeRect.Right <= cardRect.Right && noticeRect.Bottom <= cardRect.Bottom,
                $"notice {noticeRect} extends outside card {cardRect}");
            Assert.True(cardRect.Width <= widthBefore + 24,
                $"notice widened the card from {widthBefore} px to {cardRect.Width} px");

            // Must stay readable well past the old 1.2 s flash window, and a second click must reset the timer
            // rather than letting the first timer clear the notice early.
            Thread.Sleep(2000);
            Assert.Equal(expected, ui.FindInApp("NoticeText")?.Name);

            button.AsButton().Invoke();
            Thread.Sleep(3500);
            Assert.Equal(expected, ui.FindInApp("NoticeText")?.Name);

            var cleared = Retry.WhileFalse(() => ui.FindInApp("NoticeText") is null,
                TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(200)).Success;
            Assert.True(cleared, "notice did not auto-clear after the reset duration");
        });
    }

    private static string Name([CallerMemberName] string name = "") => name;
}
