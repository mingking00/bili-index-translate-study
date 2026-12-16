using System.Text.RegularExpressions;

namespace BiliIndexTranslate.Core.Vision;

public enum SmartExtractKind { Formula, Code }

public sealed record SmartExtractResult(SmartExtractKind Kind, string Content);

/// <summary>Pick a copyable snippet from the transcription. Only use the translation if there was no transcription.</summary>
public static partial class VisionSmartExtract
{
    public static SmartExtractResult? TryExtract(string? source, string? translation)
    {
        var text = (string.IsNullOrWhiteSpace(source) ? translation : source)?.Trim();
        if (string.IsNullOrEmpty(text)) return null;

        // A fenced program can itself contain dollar signs, regexes and LaTeX strings.
        var block = CodeFence().Match(text);
        if (block.Success)
        {
            var body = block.Groups[2].Value.TrimEnd();
            if (body.Length == 0) return null;
            var language = block.Groups[1].Value.ToLowerInvariant();
            return language is "math" or "latex" or "tex"
                ? new(SmartExtractKind.Formula, FencedMath(body) ?? body.Trim())
                : new(SmartExtractKind.Code, body);
        }

        if (FencedMath(text) is { } formula) return new(SmartExtractKind.Formula, formula);
        if (LooksLikeCode(text)) return new(SmartExtractKind.Code, text);
        return MathCommand().IsMatch(text) ? new(SmartExtractKind.Formula, text) : null;
    }

    private static string? FencedMath(string text)
    {
        foreach (Match match in MathFence().Matches(text))
        {
            var body = match.Groups["body"].Value.Trim();
            if (body.Length == 0) continue;
            // Single dollars also delimit prices in ordinary prose. Require a math signal.
            if (!match.Groups["inline"].Success || MathCommand().IsMatch(body) || MathOperator().IsMatch(body))
                return body;
        }
        return null;
    }

    private static bool LooksLikeCode(string text)
    {
        if (!text.Contains('\n')) return false;
        var signals = 0;
        var hasStatement = false;
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            var trimmed = line.Trim();
            if (Statement().IsMatch(trimmed)) hasStatement = true;
            else if (trimmed is not ("{" or "}" or "};" or "});" or "pass") && !SimpleReturn().IsMatch(trimmed)) continue;
            if (++signals >= 2 && hasStatement) return true;
        }
        return false;
    }

    [GeneratedRegex(@"(?m)^[ \t]*```([\w+#.-]*)[ \t]*\r?\n([\s\S]*?)^[ \t]*```[ \t]*\r?$")]
    private static partial Regex CodeFence();

    [GeneratedRegex(@"(?<!\\)(?:\$\$(?<body>[\s\S]+?)\$\$|\\\[(?<body>[\s\S]+?)\\\]|\\\((?<body>.+?)\\\)|(?<inline>\$)(?![\s$])(?<body>[^$\r\n]+?)(?<![\s\\])\$)")]
    private static partial Regex MathFence();

    [GeneratedRegex(@"[\w})]\s*[+*/=^_<>−-]\s*[\w({\\]")]
    private static partial Regex MathOperator();

    // An environment ends at its closing brace. Only command names need a letter boundary.
    [GeneratedRegex(@"(?<![a-zA-Z:\\])\\(?:
        begin\{(?:align|equation|gather|matrix|cases)\*?\}
        |(?:[dt]?frac|sum|i{1,3}nt|oint|sqrt|prod|lim|partial|nabla|infty|sin|cos|tan|log|ln
          |times|cdot|pm|approx|leq|geq|neq|binom|vec|hat|overline|mathbb|mathbf
          |alpha|beta|gamma|delta|epsilon|zeta|eta|theta|iota|kappa|lambda|mu|nu|xi|omicron|pi
          |rho|sigma|tau|upsilon|phi|chi|psi|omega|Gamma|Delta|Theta|Lambda|Xi|Pi|Sigma|Upsilon|Phi|Psi|Omega
          |var(?:epsilon|theta|phi|pi|rho|sigma))(?![a-zA-Z]))", RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex MathCommand();

    // A bare Python return can also be an English imperative. Require a stronger line alongside it.
    [GeneratedRegex(@"^return\s+\w+$")]
    private static partial Regex SimpleReturn();

    // Match statement shapes, not scattered keywords like 'class', 'public' or 'return' in prose.
    [GeneratedRegex(@"^(?:
        (?:async\s+)?(?:def|function)\s+\w+\s*\(
        |(?:(?:public|private|internal|sealed|abstract|static)\s+)*class\s+\w+\s*[{:]?$
        |(?:public|private|protected|internal|static|class)\s+[\w<>,.\[\] ]+[(;{:=]
        |(?:const|let|var|int|double|string|bool|auto)\s+\w+\s*[=;:]
        |(?:from\s+[\w.]+\s+)?import\s+\w+(?:[.,]\s*\w+)*(?:\s+as\s+\w+)?;?$
        |\#include\s*[<""]
        |return(?:;|\s+[^;]+;$|\s+[fr]?[""']|\s+\w+\s*[-+*/(\[])
        |[\w.]+\s*[+*/-]?=(?!=)
        |[\w.]+\(.*\);?$
        |(?:if|for|while)\s*\(.*\)\s*\{?$)", RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex Statement();
}
