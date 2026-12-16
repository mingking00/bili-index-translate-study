using System.Text.Json;
using BiliIndexTranslate.Core.ContextExplain;
using BiliIndexTranslate.Core.Translation;
using Xunit;

namespace BiliIndexTranslate.Core.Tests;

public class DeepReadControllerTests
{
    private const string Canonical =
        "The crew put off the launch when thick fog rolled in. They will try again at dawn.";

    private static ContextExplainRequest BuildReq(long selId, long reqId, ContextTargetSpan span)
        => new(selId, reqId, span, ApiFormat.OpenAi, "https://mock.example/v1", "sk-test", "Index-Translate-9B", "zh-Hans", "Simplified Chinese");

    private static ContextExplainResult MakeExplainResult(long selId, long reqId, ContextTargetSpan span, string term, string meaning, params string[] evidence)
    {
        var val = ContextEvidenceValidator.Validate(span, evidence);
        return new ContextExplainResult(
            selId,
            reqId,
            span,
            new ContextExplainAnswer(term, meaning, val.ValidSpans, "en-US"),
            val,
            RequestRoute.Direct,
            12.0,
            "Index-Translate-9B");
    }

    [Fact]
    public void OpenAndPickContinuousPhrase_IsStrictlyLocal_AndPreviewsOnlyFirstSentence()
    {
        var cancelCalls = 0;
        var ctrl = new DeepReadController(() => cancelCalls++);
        ctrl.Open(1, Canonical);

        Assert.Equal(DeepReadStage.PickingTarget, ctrl.Stage);
        Assert.Equal(17, ctrl.Tokens.Count);
        Assert.Equal("put", ctrl.Tokens[2].Text);
        Assert.Equal("off", ctrl.Tokens[3].Text);

        // Pick "put" then extend range to "off" -> continuous phrase "put off" at [9, 16) in sentence 1 [0, 53).
        var single = ctrl.SelectToken(2, extendRange: false);
        Assert.True(single.IsValid);
        Assert.Equal("put", ctrl.PendingSpan!.Target);

        var phrase = ctrl.SelectToken(3, extendRange: true);
        Assert.True(phrase.IsValid);
        Assert.Equal(DeepReadStage.PreviewReady, ctrl.Stage);
        Assert.Equal("The crew put off the launch when thick fog rolled in.", ctrl.PendingSpan!.Sentence);
        Assert.Equal("put off", ctrl.PendingSpan.Target);
        Assert.Equal(9, ctrl.PendingSpan.Start);
        Assert.Equal(16, ctrl.PendingSpan.End);
        Assert.Equal(1, cancelCalls); // only the Open reset; zero upstream explain requests
    }

    [Fact]
    public void ActiveTokens_UseParagraphOffsetsAndKeepTheAnchorWhenExtendingInReverse()
    {
        var ctrl = new DeepReadController();
        ctrl.Open(1, "We try again. They will try again at dawn.");
        int[] Selected() => ctrl.Tokens.Where(t => ctrl.IsTokenSelected(t.Index)).Select(t => t.Index).ToArray();

        Assert.Empty(Selected());
        ctrl.SelectToken(6);
        Assert.Equal([6], Selected());
        ctrl.SelectToken(4, extendRange: true);
        Assert.Equal([4, 5, 6], Selected());
        ctrl.SelectToken(7, extendRange: true);
        Assert.Equal([6, 7], Selected());
        Assert.False(ctrl.IsTokenSelected(-1));
        Assert.False(ctrl.IsTokenSelected(ctrl.Tokens.Count));
        ctrl.SelectToken(1, extendRange: true);
        Assert.Empty(Selected());
        ctrl.PickSpan(3, 6);
        Assert.Equal([1], Selected());
        ctrl.Close();
        Assert.Empty(Selected());
        ctrl.Open(2, Canonical);
        Assert.Empty(Selected());
    }

    [Fact]
    public void SelectingAcrossSentenceBoundary_EntersInvalidTarget_AndBlocksConfirm()
    {
        var ctrl = new DeepReadController();
        ctrl.Open(1, Canonical);

        // Token 10 = "in", Token 11 = "They" (crosses sentence 1 -> sentence 2)
        ctrl.SelectToken(10, extendRange: false);
        var cross = ctrl.SelectToken(11, extendRange: true);

        Assert.False(cross.IsValid);
        Assert.Equal(ContextSelectionFailureReason.SpansMultipleSentences, ctrl.ValidationFailure);
        Assert.Equal(DeepReadStage.InvalidTarget, ctrl.Stage);
        Assert.Null(ctrl.PendingSpan);
    }

    [Fact]
    public async Task CloseWhileExplaining_CancelsAndDropsLateResult_WithoutThrowing()
    {
        var cancelled = 0;
        var gate = new TaskCompletionSource<ContextExplainResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ctrl = new DeepReadController(() => cancelled++);
        ctrl.Open(7, Canonical);
        ctrl.PickSpan(9, 16);

        var pending = ctrl.ConfirmExplainAsync(BuildReq, (_, _) => gate.Task);
        Assert.Equal(DeepReadStage.Explaining, ctrl.Stage);

        // User closes deep-read panel mid-flight; main translation remains unaffected.
        ctrl.Close();
        Assert.Equal(DeepReadStage.Closed, ctrl.Stage);
        Assert.True(cancelled >= 2);

        // Late response resolves after close -> must be discarded cleanly.
        var span = ContextSentenceExtractor.ExtractFromParagraph(Canonical, 9, 16).Span!;
        gate.SetResult(MakeExplainResult(7, 1, span, "put off", "推迟", "the launch"));
        var res = await pending;
        Assert.Null(res);
        Assert.Equal(DeepReadStage.Closed, ctrl.Stage);
        Assert.Null(ctrl.Result);
    }

    [Fact]
    public async Task SwitchingTargetMidFlight_DiscardsStaleFirstResponse_AndShowsEvidenceToggle()
    {
        var firstGate = new TaskCompletionSource<ContextExplainResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ctrl = new DeepReadController();
        ctrl.Open(9, Canonical);
        ctrl.PickSpan(9, 16); // "put off"

        var firstTask = ctrl.ConfirmExplainAsync(BuildReq, (req, _) => firstGate.Task);
        Assert.Equal(DeepReadStage.Explaining, ctrl.Stage);

        // User switches to "at dawn" in sentence 2 before first finishes.
        var dawnStart = Canonical.IndexOf("at dawn", StringComparison.Ordinal);
        ctrl.PickSpan(dawnStart, dawnStart + "at dawn".Length);
        Assert.Equal(DeepReadStage.PreviewReady, ctrl.Stage);

        var secondRes = await ctrl.ConfirmExplainAsync(
            BuildReq,
            (req, _) => Task.FromResult<ContextExplainResult?>(MakeExplainResult(req.SelectionId, req.RequestId, req.Span, "at dawn", "在黎明时分", "try again")));

        Assert.NotNull(secondRes);
        Assert.Equal(DeepReadStage.Explained, ctrl.Stage);
        Assert.Equal("at dawn", ctrl.Result!.Answer.Term);
        Assert.Equal(0, ctrl.ActiveEvidenceIndex);

        // Toggle evidence chip off and on.
        ctrl.ToggleEvidenceHighlight(0);
        Assert.Null(ctrl.ActiveEvidenceIndex);
        ctrl.ToggleEvidenceHighlight(0);
        Assert.Equal(0, ctrl.ActiveEvidenceIndex);

        // Late first response arrives -> ignored, "at dawn" stays on screen.
        var firstSpan = ContextSentenceExtractor.ExtractFromParagraph(Canonical, 9, 16).Span!;
        firstGate.SetResult(MakeExplainResult(9, 1, firstSpan, "put off", "推迟", "the launch"));
        Assert.Null(await firstTask);
        Assert.Equal("at dawn", ctrl.Result.Answer.Term);
    }
}
