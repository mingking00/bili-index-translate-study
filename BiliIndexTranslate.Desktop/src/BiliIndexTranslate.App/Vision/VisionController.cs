using System.Text;
using BiliIndexTranslate.App.Input;
using BiliIndexTranslate.App.Localization;
using BiliIndexTranslate.App.Ocr;
using BiliIndexTranslate.App.Popup;
using BiliIndexTranslate.Core.Diagnostics;
using BiliIndexTranslate.Core.Selection;
using BiliIndexTranslate.Core.Session;
using BiliIndexTranslate.Core.Settings;
using BiliIndexTranslate.Core.Localization;
using BiliIndexTranslate.Core.Translation;

namespace BiliIndexTranslate.App.Vision;

/// <summary>
/// Screen snip → translation of the picture (cloud vision or local OCR), and "recognize screen text and copy it".
/// The live card is replaceable. Spatial pins have independent lifetimes and use the same cloud and
/// local pipelines. Every posted UI update checks the token captured before the request started.
/// </summary>
internal sealed class VisionController : IDisposable
{
    private readonly PopupPresenter _popup;
    private readonly DiagnosticsLog _log;
    private readonly Func<AppSettings> _settings;
    private readonly VisionTranslationService _visionService;
    private readonly OpenAiCompatibleTranslator _translator;
    private readonly Func<string, AppSettings, TranslationRequest> _buildRequest;
    private readonly Action<Action> _post;
    private readonly Action<Action> _postBackground;
    private readonly Action<SessionEvent> _dispatch;
    private readonly Action<string, string, bool> _showNotice;

    private CancellationTokenSource? _visionCts;
    private CancellationTokenSource? _ocrCopyCts;
    private readonly CancellationTokenSource _spatialShutdown = new();
    private bool _disposed;
    private bool _visionActive;
    private ScreenSnipCapture? _lastVisionCapture;

    /// <param name="settings">The current settings (read at each use, as the host replaces its settings object).</param>
    /// <param name="buildRequest">Builds a text translation request from recognized text (local OCR path).</param>
    /// <param name="post">Runs an action on the UI thread at normal priority (dropped after the host is disposed).</param>
    /// <param name="postBackground">Same at background priority, for streamed partial text.</param>
    /// <param name="dispatch">Sends an event to the reading session.</param>
    /// <param name="showNotice">Tray notice: title, message, warning.</param>
    public VisionController(
        PopupPresenter popup,
        DiagnosticsLog log,
        Func<AppSettings> settings,
        VisionTranslationService visionService,
        OpenAiCompatibleTranslator translator,
        Func<string, AppSettings, TranslationRequest> buildRequest,
        Action<Action> post,
        Action<Action> postBackground,
        Action<SessionEvent> dispatch,
        Action<string, string, bool> showNotice)
    {
        _popup = popup;
        _log = log;
        _settings = settings;
        _visionService = visionService;
        _translator = translator;
        _buildRequest = buildRequest;
        _post = post;
        _postBackground = postBackground;
        _dispatch = dispatch;
        _showNotice = showNotice;
    }

    /// <summary>A vision card (cloud or local) is the current card.</summary>
    public bool IsActive => _visionActive;

    /// <summary>Card retry key: starts the last capture again. False when no vision card is active (the session retries then).</summary>
    public bool RetryLast()
    {
        if (_visionActive && _lastVisionCapture is { } cap) { Begin(cap); return true; }
        return false;
    }

    /// <summary>The pinned window keeps its thumbnail. The live request and full-size retry image can go.</summary>
    public void Deactivate() => Reset();

    /// <summary>A text card is about to show: forget the vision card and its capture and cancel its request.</summary>
    public void Reset()
    {
        _visionActive = false;
        _lastVisionCapture = null;
        CancelVisionRequest();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelVisionRequest();
        CancelOcrCopy();
        CancelAndDispose(_spatialShutdown);
    }

    private static void CancelAndDispose(CancellationTokenSource source)
    {
        try { source.Cancel(); }
        catch (ObjectDisposedException) { }
        finally { source.Dispose(); }
    }

    // ---- Zero-OCR Vision Screen Snip --------------------------------------------------------------

    public void StartSnip()
    {
        if (ScreenSnipOverlay.IsActive) return;

        if (_popup.IsVisible) _dispatch(new SessionEvent.UserClosed());
        Dismiss();

        var selection = ScreenSnipOverlay.CaptureInteractive(message => _log.Info("snip", message), allowMultiple: true);
        if (selection is null) return;
        if (!selection.Spatial) { Begin(selection.Captures[0]); return; }
        for (var i = 0; i < selection.Captures.Count; i++)
            StartTranslation(selection.Captures[i], i + 1);
    }

    public void Begin(ScreenSnipCapture capture)
    {
        CancelVisionRequest();
        if (_popup.IsVisible && !_visionActive)
            _dispatch(new SessionEvent.UserClosed());

        _visionActive = true;
        _lastVisionCapture = capture;
        StartTranslation(capture, 0);
    }

    private sealed record VisionCard(PopupWindow? Pin, int Number, CancellationToken Token)
    {
        public string Caption(string? text) => string.IsNullOrEmpty(text) ? $"#{Number}" : $"#{Number} · {text}";
    }

    private void StartTranslation(ScreenSnipCapture capture, int number, VisionCard? retry = null)
    {
        if (_disposed) return;
        var anchor = new AnchorRect(capture.ScreenRect, capture.ScreenRect, 1, Math.Max(20, capture.ScreenRect.Height));
        var snapshot = new SelectionSnapshot(
            string.Empty,
            anchor,
            0,
            Environment.ProcessId,
            "ScreenSnip",
            EditableKind.NotEditable,
            SelectionOrigin.ScreenSnip,
            0);

        var settings = _settings();
        var route = VisionRouting.Decide(settings.VisionMode, settings.ApiFormat);
        var visionModel = VisionPromptBuilder.ResolveVisionModel(settings.VisionModel);
        var loading = route == VisionRoute.Local ? Loc.T("Vision_LoadingLocal") : Loc.T("Vision_Loading", visionModel);
        var thumbnail = capture.DecodeThumbnail();
        VisionCard card;
        if (retry?.Pin is { } existing)
        {
            card = retry;
            existing.ShowLoading(snapshot, card.Caption(loading), thumbnail);
        }
        else if (number > 0)
        {
            var pin = _popup.CreateSpatialPinnedCard(snapshot, thumbnail, $"#{number} · {loading}");
            if (_disposed || !pin.IsVisible) return;
            CancellationTokenSource lifetime;
            try { lifetime = CancellationTokenSource.CreateLinkedTokenSource(_spatialShutdown.Token); }
            catch (ObjectDisposedException) { return; }
            card = new VisionCard(pin, number, lifetime.Token);
            pin.Closed += OnPinClosed;
            void OnPinClosed(object? sender, EventArgs e)
            {
                pin.Closed -= OnPinClosed;
                CancelAndDispose(lifetime);
            }
        }
        else
        {
            _visionCts = new CancellationTokenSource();
            card = new VisionCard(null, 0, _visionCts.Token);
            _popup.ShowLoading(snapshot, loading, thumbnail);
        }

        if (route == VisionRoute.Unsupported)
        {
            // Cloud-only mode with a DeepLX or custom endpoint: nothing is sent; say what to change.
            var unsupported = DeeplxProtocol.Unsupported("Image translation", settings.UseRelay ? RequestRoute.Relay : RequestRoute.Direct, settings.ApiFormat);
            _log.Warn("vision", $"unsupported: mode={settings.VisionMode} format={settings.ApiFormat}");
            ShowError(card, capture, snapshot, unsupported with { TextKey = null, Message = ErrorText.Message(unsupported, Loc.Instance.Language) + " " + Loc.T("Vision_CloudUnsupportedHint") });
            return;
        }

        if (route == VisionRoute.Local)
        {
            _ = RunLocalVisionAsync(card, snapshot, capture, settings.Clone());
            return;
        }

        var target = settings.ResolvedTargetLanguage;
        var req = new ImageTranslationRequest(
            capture.DataUrl,
            target.Code,
            target.PromptName,
            visionModel,
            settings.BaseUrl,
            settings.UseRelay,
            settings.RelayPrefix,
            settings.ApiKey,
            settings.GlossaryText,
            settings.ApiFormat,
            settings.SourceLanguage);

        _ = RunVisionRequestAsync(card, snapshot, capture, req);
    }

    private void ShowResult(VisionCard card, SelectionSnapshot snapshot, string text, string caption, bool partial = false)
    {
        if (card.Pin is { } pin) pin.ShowTranslation(snapshot, text, card.Caption(caption), partial);
        else _popup.ShowVisionTranslation(snapshot, text, caption, partial);
    }

    private void ShowError(VisionCard card, ScreenSnipCapture capture, SelectionSnapshot snapshot, TranslationError error)
    {
        var caption = error.Route == RequestRoute.Relay ? "relay" : null;
        if (card.Pin is not { } pin) { _popup.ShowError(snapshot, error, caption); return; }
        pin.ShowError(snapshot, error, card.Caption(caption));
        // Only failed pins retain their PNG for retry. Never retry through the live reading session.
        pin.RetryRequested += Retry;
        pin.Closed += DetachRetry;
        void DetachRetry(object? sender, EventArgs e)
        {
            pin.RetryRequested -= Retry;
            pin.Closed -= DetachRetry;
        }
        void Retry()
        {
            DetachRetry(pin, EventArgs.Empty);
            if (!card.Token.IsCancellationRequested) StartTranslation(capture, card.Number, card);
        }
    }

    private async Task RunVisionRequestAsync(
        VisionCard card,
        SelectionSnapshot baseSnapshot,
        ScreenSnipCapture capture,
        ImageTranslationRequest req)
    {
        ImageTranslationResult? ok = null;
        TranslationError? error = null;

        // Deltas arrive faster than the popup can be laid out and placed. The popup is given the newest
        // one after the pending rendering and input have been handled, and the ones in between are skipped.
        var live = new LatestValueRelay<ImageTranslationDelta>(
            deliver => _postBackground(deliver),
            delta =>
            {
                if (card.Token.IsCancellationRequested) return;
                var liveSnap = string.IsNullOrWhiteSpace(delta.ExtractedSourceText)
                    ? baseSnapshot
                    : baseSnapshot with { Text = delta.ExtractedSourceText };
                ShowResult(card, liveSnap, delta.Translation, Loc.T("Vision_Streaming", delta.Model), partial: true);
            });

        try
        {
            ok = await _visionService.TranslateImageAsync(
                req,
                card.Token,
                delta =>
                {
                    if (!card.Token.IsCancellationRequested) live.Offer(delta);
                }).ConfigureAwait(false);
        }
        catch (TranslationException ex)
        {
            error = ex.Error;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            error = new TranslationError(TranslationErrorKind.Network, Loc.T("App_UnexpectedVisionError", ex.GetType().Name), RequestRoute.Direct);
        }

        if (card.Token.IsCancellationRequested) return;

        _post(() =>
        {
            // The result below is final; a delta that is still waiting must not be drawn over it.
            live.Clear();
            if (card.Token.IsCancellationRequested) return;

            if (ok is not null)
            {
                _log.Info("vision", $"ok via {ok.Route} {ok.ElapsedMs:0} ms ({ok.Model}), srcChars={ok.ExtractedSourceText.Length}");
                var finalSnap = baseSnapshot with { Text = ok.ExtractedSourceText };
                var glossaryPart = ok.GlossaryHitCount > 0 ? " · " + Loc.T("Caption_Glossary", ok.GlossaryHitCount) : string.Empty;
                var speedPart = ok.IsCached ? " · " + Loc.T("Caption_Instant") : $" · {ok.Route.ToString().ToLowerInvariant()}";
                ShowResult(card, finalSnap, ok.Translation, $"{ok.Model} · {Loc.T("Vision_Tag")}{glossaryPart}{speedPart}");
            }
            else if (error is not null && error.Kind != TranslationErrorKind.Cancelled)
            {
                _log.Warn("vision", $"fail {error}");
                ShowError(card, capture, baseSnapshot, error);
            }
        });
    }

    // ---- Local OCR: read the image on this PC, then translate the recognized text -------------------

    /// <summary>
    /// The screenshot never leaves the process. Only the recognized text goes to the translation service.
    /// </summary>
    private async Task RunLocalVisionAsync(
        VisionCard card,
        SelectionSnapshot baseSnapshot,
        ScreenSnipCapture capture,
        AppSettings s)
    {
        OcrOutcome ocr;
        try
        {
            ocr = await Task.Run(() => WindowsOcr.RecognizeAsync(capture.DataUrl, s.SourceLanguage, card.Token), card.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            ocr = new OcrOutcome(string.Empty, OcrFailure.Error, ex.GetType().Name);
        }

        if (card.Token.IsCancellationRequested) return;

        if (!ocr.IsSuccess)
        {
            _post(() =>
            {
                if (card.Token.IsCancellationRequested) return;
                _log.Warn("vision", $"local OCR failed: {ocr.Failure} {ocr.Detail}{OcrEngineLog(ocr, s.SourceLanguage)}");
                ShowError(card, capture, baseSnapshot, OcrError(ocr));
            });
            return;
        }

        var srcSnap = baseSnapshot with { Text = ocr.Text };
        var modelLabel = ServiceLabels.ModelLabel(s);
        var captionStreaming = Loc.T("Vision_LocalStreaming", modelLabel);

        _post(() =>
        {
            if (card.Token.IsCancellationRequested) return;
            _log.Info("vision", $"local OCR ok, chars={ocr.Text.Length}{OcrEngineLog(ocr, s.SourceLanguage)}");
            var loading = Loc.T("Vision_LocalTranslating", modelLabel);
            if (card.Pin is { } pin) pin.SetCaption(card.Caption(loading));
            else _popup.SetVisionCaption(loading);
        });

        var live = new LatestValueRelay<string>(
            deliver => _postBackground(deliver),
            partial =>
            {
                if (card.Token.IsCancellationRequested) return;
                ShowResult(card, srcSnap, partial, captionStreaming, partial: true);
            });

        TranslationResult? ok = null;
        TranslationError? error = null;
        try
        {
            ok = await _translator.TranslateAsync(
                _buildRequest(ocr.Text, s),
                card.Token,
                partial =>
                {
                    if (!card.Token.IsCancellationRequested) live.Offer(partial);
                }).ConfigureAwait(false);
        }
        catch (TranslationException ex)
        {
            error = ex.Error;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            error = new TranslationError(TranslationErrorKind.Network, Loc.T("App_UnexpectedVisionError", ex.GetType().Name), RequestRoute.Direct);
        }

        if (card.Token.IsCancellationRequested) return;

        _post(() =>
        {
            live.Clear();
            if (card.Token.IsCancellationRequested) return;

            if (ok is not null)
            {
                _log.Info("vision", $"local ok via {ok.Route} {ok.ElapsedMs:0} ms ({ok.Model}), srcChars={ocr.Text.Length}");
                var glossaryPart = ok.GlossaryHitCount > 0 ? " · " + Loc.T("Caption_Glossary", ok.GlossaryHitCount) : string.Empty;
                ShowResult(card, srcSnap, ok.Translation, $"{ok.Model} · {Loc.T("Vision_LocalTag")}{glossaryPart} · {ok.Route.ToString().ToLowerInvariant()}");
            }
            else if (error is not null && error.Kind != TranslationErrorKind.Cancelled)
            {
                _log.Warn("vision", $"local fail {error}");
                ShowError(card, capture, srcSnap, error);
            }
        });
    }

    /// <summary>Log suffix naming the OCR engine language tag and, when an explicit Source language had no OCR pack, that the system language was used instead. Tags only, never recognized text.</summary>
    private static string OcrEngineLog(OcrOutcome ocr, string? sourceLanguage)
    {
        var engine = string.IsNullOrEmpty(ocr.EngineLanguage) ? string.Empty : $", engine={ocr.EngineLanguage}";
        var fallback = ocr.SourceLanguageMissing ? $", no OCR language pack for source '{sourceLanguage}', used the system languages" : string.Empty;
        return engine + fallback;
    }

    private static string OcrFailureMessage(OcrOutcome ocr) => ocr.Failure switch
    {
        OcrFailure.EngineUnavailable => Loc.T("Ocr_EngineUnavailable"),
        OcrFailure.NoText => Loc.T("Ocr_NoText") + " " + Loc.T("Ocr_NoTextHint"),
        OcrFailure.InvalidImage => Loc.T("Ocr_ImageFailed", ocr.Detail ?? "?"),
        _ => Loc.T("Ocr_Failed", ocr.Detail ?? "?"),
    };

    private static TranslationError OcrError(OcrOutcome ocr)
        => new(TranslationErrorKind.EmptyResult, OcrFailureMessage(ocr), RequestRoute.Direct);

    // ---- Recognize screen text and copy it (local only, no network) ---------------------------------

    public void StartOcrCopy()
    {
        if (ScreenSnipOverlay.IsActive) return;

        if (_popup.IsVisible) _dispatch(new SessionEvent.UserClosed());
        Dismiss();

        var selection = ScreenSnipOverlay.CaptureInteractive(message => _log.Info("snip", message));
        if (selection is null) return;
        var cap = selection.Captures[0];

        CancelOcrCopy();
        var cts = new CancellationTokenSource();
        _ocrCopyCts = cts;
        _ = RunOcrCopyAsync(cap.DataUrl, _settings().SourceLanguage, cts);
    }

    private async Task RunOcrCopyAsync(string dataUrl, string sourceLanguage, CancellationTokenSource cts)
    {
        OcrOutcome ocr;
        try
        {
            ocr = await Task.Run(() => WindowsOcr.RecognizeAsync(dataUrl, sourceLanguage, cts.Token), cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            ocr = new OcrOutcome(string.Empty, OcrFailure.Error, ex.GetType().Name);
        }

        if (cts.IsCancellationRequested) return;

        _post(() =>
        {
            if (!ReferenceEquals(_ocrCopyCts, cts)) return;
            var title = Loc.T("Ocr_CopyTitle");
            if (!ocr.IsSuccess)
            {
                _log.Warn("ocr", $"copy: recognition failed: {ocr.Failure} {ocr.Detail}{OcrEngineLog(ocr, sourceLanguage)}");
                _showNotice(title, OcrFailureMessage(ocr), true);
                return;
            }

            var count = ocr.Text.EnumerateRunes().Count();
            if (ClipboardFallback.TryWriteText(ocr.Text))
            {
                _log.Info("ocr", $"copy: ok, chars={count}{OcrEngineLog(ocr, sourceLanguage)}");
                _showNotice(title, Loc.T("Ocr_Copied", count), false);
            }
            else
            {
                _log.Warn("ocr", "copy: clipboard busy");
                _showNotice(title, Loc.T("Ocr_CopyFailed"), true);
            }
        });
    }

    private void CancelOcrCopy()
    {
        if (_ocrCopyCts is null) return;
        try { _ocrCopyCts.Cancel(); } catch (Exception) { }
        _ocrCopyCts.Dispose();
        _ocrCopyCts = null;
    }

    /// <summary>Closes the vision card: cancels its request, makes any late result stale and hides the popup.</summary>
    public void Dismiss()
    {
        CancelVisionRequest();
        _visionActive = false;
        _lastVisionCapture = null;
        _popup.Hide();
    }

    private void CancelVisionRequest()
    {
        if (_visionCts is null) return;
        try { _visionCts.Cancel(); } catch (Exception) { }
        _visionCts.Dispose();
        _visionCts = null;
    }
}
