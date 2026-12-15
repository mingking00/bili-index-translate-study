using System.Text;
using BiliIndexTranslate.Core.Settings;

namespace BiliIndexTranslate.Core.Translation;

/// <summary>Choose a target for one palette request without changing the user's reading settings.</summary>
public static class QuickTranslateDirection
{
    public static (TargetLanguage Target, bool IsAutoFlipped, bool IsManual) Resolve(
        string? text, string defaultTargetCode, string? manualTargetCode)
    {
        if (!string.IsNullOrWhiteSpace(manualTargetCode))
            return (TargetLanguage.Resolve(manualTargetCode), false, true);

        var target = TargetLanguage.Resolve(defaultTargetCode);
        if (string.IsNullOrWhiteSpace(text) || target.Code is not ("zh-Hans" or "zh-Hant" or "en"))
            return (target, false, false);

        var han = 0;
        var latin = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            var v = rune.Value;
            // Kana and Hangul rule out both flips, even in text with many shared ideographs.
            if (v is >= 0x3040 and <= 0x30FF or >= 0x31F0 and <= 0x31FF or >= 0xFF66 and <= 0xFF9F
                or >= 0x1AFF0 and <= 0x1AFFF or >= 0x1B000 and <= 0x1B16F
                or >= 0x1100 and <= 0x11FF or >= 0x3130 and <= 0x318F or >= 0xA960 and <= 0xA97F
                or >= 0xAC00 and <= 0xD7FF or >= 0xFFA0 and <= 0xFFDC)
                return (target, false, false);

            if (!Rune.IsLetter(rune)) continue;
            if (v is >= 0x3400 and <= 0x4DBF or >= 0x4E00 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF
                or >= 0x20000 and <= 0x2FA1F or >= 0x30000 and <= 0x3347F)
                han++;
            else if (v is <= 0x024F or >= 0x1E00 and <= 0x1EFF or >= 0x2C60 and <= 0x2C7F
                or >= 0xA720 and <= 0xA7FF or >= 0xAB30 and <= 0xAB6F or >= 0xFF21 and <= 0xFF5A)
                latin++;
        }

        if (target.Code == "en" && latin > 0 && han == 0) return (TargetLanguage.Resolve("zh-Hans"), true, false);
        if (target.Code != "en" && han > 0 && han >= latin) return (TargetLanguage.Resolve("en"), true, false);
        return (target, false, false);
    }

    public static TargetLanguage NextTarget(string currentCode)
    {
        var targets = TargetLanguage.All;
        for (var i = 0; i < targets.Count; i++)
            if (string.Equals(targets[i].Code, currentCode, StringComparison.OrdinalIgnoreCase))
                return targets[(i + 1) % targets.Count];
        return targets[0];
    }
}
