using BiliIndexTranslate.Core.Settings;
using BiliIndexTranslate.Core.Speech;

namespace BiliIndexTranslate.Core.Translation;

public enum QuickTranslateTone { Default, Natural, Academic, Concise }

public static class QuickTranslateTonePolicy
{
    public static string? BuildSystemInstruction(QuickTranslateTone tone, TargetLanguage target) => tone switch
    {
        QuickTranslateTone.Natural => $"Use natural, idiomatic {target.PromptName} with a conversational rhythm.",
        QuickTranslateTone.Academic => $"Use formal academic {target.PromptName} with precise terminology.",
        QuickTranslateTone.Concise => $"Use concise {target.PromptName}, removing redundancy without losing meaning.",
        _ => null,
    };

    public static TargetLanguage BuildBackTranslationTarget(string inputText, TargetLanguage forwardTarget, string defaultTargetCode)
    {
        var preferred = TargetLanguage.Resolve(defaultTargetCode).Code;
        var source = SpeechLanguage.TryDetect(inputText) switch
        {
            "zh-CN" => preferred == "zh-Hant" ? "zh-Hant" : "zh-Hans",
            "ja-JP" => "ja",
            "ko-KR" => "ko",
            "en-US" => "en",
            _ => QuickTranslateDirection.Resolve(inputText, "en", null).IsAutoFlipped ? "en" : preferred,
        };
        // Different Chinese scripts still represent the same language.
        static string Language(string code) => code is "zh-Hans" or "zh-Hant" ? "zh" : code;
        var forward = Language(TargetLanguage.Resolve(forwardTarget.Code).Code);
        if (Language(source) != forward) return TargetLanguage.Resolve(source);
        if (Language(preferred) != forward) return TargetLanguage.Resolve(preferred);
        return TargetLanguage.Resolve(forward == "en" ? "zh-Hans" : "en");
    }
}
