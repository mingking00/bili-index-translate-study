using System.Text.Json.Serialization;
using BiliIndexTranslate.Core.Translation;

namespace BiliIndexTranslate.Core.Settings;

public enum ThemePreference { System, Light, Dark }

public enum EditableFieldPolicy
{
    /// <summary>Default: translate in documents and multi-line editors, skip address bars / search boxes / chat lines.</summary>
    SkipSingleLineInputs,
    SkipAllEditable,
    TranslateEverywhere,
}

public sealed record TargetLanguage(string Code, string DisplayName, string PromptName)
{
    public static readonly IReadOnlyList<TargetLanguage> All =
    [
        new("zh-Hans", "简体中文", "Simplified Chinese"),
        new("zh-Hant", "繁體中文", "Traditional Chinese"),
        new("en", "English", "English"),
        new("ja", "日本語", "Japanese"),
        new("ko", "한국어", "Korean"),
    ];

    public static TargetLanguage Resolve(string? code)
        => All.FirstOrDefault(l => string.Equals(l.Code, code, StringComparison.OrdinalIgnoreCase)) ?? All[0];
}

/// <summary>
/// User configuration. Plain data; validation/clamping lives in <see cref="Normalize"/> so that
/// malformed or hand-edited files never put the app into an impossible state.
/// </summary>
public sealed class AppSettings
{
    public const int CurrentSchemaVersion = 2;

    public const string DefaultBaseUrl = "https://index-translate.bilibili.com/v1";
    public const string DefaultRelayPrefix = "https://seep.eu.org/https://index-translate.bilibili.com/v1";
    public const string DefaultApiKey = "bili";
    public const string DefaultModel = "Index-Translate-9B";
    public const string DefaultVisionModel = "Index-Translate-35B-A3B";
    public static readonly IReadOnlyList<string> KnownModels = ["Index-Translate-2B", "Index-Translate-9B", "Index-Translate-35B-A3B", "Index-Nailong-9B"];
    public static readonly IReadOnlyList<string> KnownVisionModels = ["Index-Translate-35B-A3B", "Index-Translate-9B", "Index-Translate-2B"];

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    // Reading
    public bool AutoTranslate { get; set; } = true;
    public string TargetLanguage { get; set; } = "zh-Hans";
    public string SourceLanguage { get; set; } = "auto";
    public double TextScale { get; set; } = 1.0;
    public ThemePreference Theme { get; set; } = ThemePreference.System;
    /// <summary>Interface language: "auto" (the Windows display language), "en" or "zh-CN".</summary>
    public string UiLanguage { get; set; } = Localization.InterfaceLanguage.Auto;
    public bool ShowOriginalByDefault { get; set; }
    public EditableFieldPolicy EditableFieldPolicy { get; set; } = EditableFieldPolicy.SkipSingleLineInputs;
    public List<string> ExcludedProcesses { get; set; } = new();

    // Service
    public ApiFormat ApiFormat { get; set; } = ApiFormat.OpenAi;

    // Template of the custom API format (see CustomApiProtocol); unused by the other formats.
    public string CustomName { get; set; } = string.Empty;
    public string CustomMethod { get; set; } = "POST";
    public string CustomHeaders { get; set; } = string.Empty;
    public string CustomBody { get; set; } = string.Empty;
    public string CustomResultPath { get; set; } = string.Empty;
    public string CustomErrorPath { get; set; } = string.Empty;

    [JsonIgnore]
    public CustomApiTemplate CustomTemplate => new(CustomName, CustomMethod, CustomHeaders, CustomBody, CustomResultPath, CustomErrorPath);
    public string BaseUrl { get; set; } = DefaultBaseUrl;
    public string Model { get; set; } = DefaultModel;
    public string VisionModel { get; set; } = DefaultVisionModel;

    /// <summary>Cloud vision model or local OCR for screen snips. A file without this field keeps Auto.</summary>
    [JsonConverter(typeof(VisionModeJsonConverter))]
    public VisionMode VisionMode { get; set; } = VisionMode.Auto;
    public bool UseRelay { get; set; }
    public string RelayPrefix { get; set; } = DefaultRelayPrefix;
    public string GlossaryText { get; set; } = string.Empty;

    /// <summary>In-memory only. Persisted through <see cref="SettingsStore"/> as a protected blob.</summary>
    [JsonIgnore]
    public string ApiKey { get; set; } = DefaultApiKey;

    // Global shortcuts
    public const string DefaultQuickTranslateHotkey = "Alt+Shift+Q";
    public bool QuickTranslateHotkeyEnabled { get; set; } = true;
    public string QuickTranslateHotkey { get; set; } = DefaultQuickTranslateHotkey;
    public bool HotkeyEnabled { get; set; } = true;
    public string Hotkey { get; set; } = "Alt+Q";
    public bool SnipHotkeyEnabled { get; set; } = true;
    public string SnipHotkey { get; set; } = "Alt+Shift+S";

    // Timing / capture
    public int StabilizationDelayMs { get; set; } = 250;
    public int MinChars { get; set; } = 2;
    public int MaxChars { get; set; } = 3000;
    public bool UseUiaSelectionEvents { get; set; } = true;

    // Diagnostics / lifecycle
    public bool DiagnosticsFileLogging { get; set; }
    public bool OnboardingCompleted { get; set; }

    /// <summary>
    /// Installed (Velopack) builds look for a new version about a minute after start and then every 24 hours.
    /// A settings file written before this option existed has no such field and keeps this default, so no
    /// schema migration is needed. Running at Windows start-up is not stored here: the registry is the source of truth.
    /// </summary>
    public bool AutoCheckForUpdates { get; set; } = true;

    public AppSettings Clone()
    {
        var c = (AppSettings)MemberwiseClone();
        c.ExcludedProcesses = new List<string>(ExcludedProcesses);
        return c;
    }

    public bool IsProcessExcluded(string processName)
        => ExcludedProcesses.Any(p => string.Equals(p, processName, StringComparison.OrdinalIgnoreCase));

    public void SetProcessExcluded(string processName, bool excluded)
    {
        ExcludedProcesses.RemoveAll(p => string.Equals(p, processName, StringComparison.OrdinalIgnoreCase));
        if (excluded) ExcludedProcesses.Add(processName);
    }

    /// <summary>Clamps every value into a safe range and fills blanks with defaults. Idempotent.</summary>
    public AppSettings Normalize()
    {
        TargetLanguage = Settings.TargetLanguage.Resolve(TargetLanguage).Code;
        if (string.IsNullOrWhiteSpace(SourceLanguage)) SourceLanguage = "auto";
        TextScale = double.IsFinite(TextScale) ? Math.Clamp(Math.Round(TextScale, 2), 0.8, 1.6) : 1.0;
        if (!Enum.IsDefined(Theme)) Theme = ThemePreference.System;
        UiLanguage = Localization.InterfaceLanguage.NormalizeSetting(UiLanguage);
        if (!Enum.IsDefined(EditableFieldPolicy)) EditableFieldPolicy = EditableFieldPolicy.SkipSingleLineInputs;
        ExcludedProcesses = (ExcludedProcesses ?? new List<string>())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (!Enum.IsDefined(ApiFormat)) ApiFormat = ApiFormat.OpenAi;
        if (!Enum.IsDefined(VisionMode)) VisionMode = VisionMode.Auto;
        CustomName = (CustomName ?? string.Empty).Trim();
        CustomMethod = string.Equals(CustomMethod?.Trim(), "GET", StringComparison.OrdinalIgnoreCase) ? "GET" : "POST";
        CustomHeaders = (CustomHeaders ?? string.Empty).Replace("\r\n", "\n").Trim();
        CustomBody = (CustomBody ?? string.Empty).Replace("\r\n", "\n").Trim();
        CustomResultPath = (CustomResultPath ?? string.Empty).Trim();
        CustomErrorPath = (CustomErrorPath ?? string.Empty).Trim();
        BaseUrl = string.IsNullOrWhiteSpace(BaseUrl) ? DefaultBaseUrl : BaseUrl.Trim();
        Model = string.IsNullOrWhiteSpace(Model) ? DefaultModel : Model.Trim();
        VisionModel = string.IsNullOrWhiteSpace(VisionModel) ? DefaultVisionModel : VisionModel.Trim();
        RelayPrefix = string.IsNullOrWhiteSpace(RelayPrefix) ? DefaultRelayPrefix : RelayPrefix.Trim();
        GlossaryText = string.IsNullOrWhiteSpace(GlossaryText)
            ? string.Empty
            : (GlossaryText.Length > 64000 ? GlossaryText[..64000] : GlossaryText).Replace("\r\n", "\n").Trim();
        // The built-in key belongs to the default service; a DeepLX or custom endpoint that needs no token gets no key at all.
        if (string.IsNullOrWhiteSpace(ApiKey)) ApiKey = ApiFormat == ApiFormat.OpenAi ? DefaultApiKey : string.Empty;
        QuickTranslateHotkey = string.IsNullOrWhiteSpace(QuickTranslateHotkey) ? DefaultQuickTranslateHotkey : QuickTranslateHotkey.Trim();
        Hotkey = string.IsNullOrWhiteSpace(Hotkey) ? "Alt+Q" : Hotkey.Trim();
        SnipHotkey = string.IsNullOrWhiteSpace(SnipHotkey) ? "Alt+Shift+S" : SnipHotkey.Trim();

        StabilizationDelayMs = Math.Clamp(StabilizationDelayMs, 120, 800);
        MinChars = Math.Clamp(MinChars, 1, 20);
        MaxChars = Math.Clamp(MaxChars, 200, 20000);
        if (MinChars > MaxChars) MinChars = 1;
        SchemaVersion = CurrentSchemaVersion;
        return this;
    }

    public TargetLanguage ResolvedTargetLanguage => Settings.TargetLanguage.Resolve(TargetLanguage);
}
