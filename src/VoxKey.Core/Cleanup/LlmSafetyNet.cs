using System.Text.RegularExpressions;

namespace VoxKey.Core.Cleanup;

public sealed record SafetyNetVerdict(bool Accepted, string Text, string? Reason)
{
    public static SafetyNetVerdict Accept(string text) => new(true, text, null);

    public static SafetyNetVerdict Reject(string reason) => new(false, string.Empty, reason);
}

/// <summary>
/// Decides whether the LLM's rewrite is usable (spec §6.4). A small model occasionally answers
/// the transcript, chats back, or drops half the content; when that happens the rules-only
/// text is used instead. Rejection reasons are logged, never the text.
/// </summary>
public static partial class LlmSafetyNet
{
    /// <summary>Openings that mean the model started talking to the user instead of cleaning.</summary>
    public static readonly string[] ChattyOpenings =
        ["Sure", "Here is", "Here's", "Certainly", "I can", "I'm sorry", "As an AI", "Cleaned"];

    public const double MinimumWordRatio = 0.50;
    public const double MaximumWordRatio = 1.30;

    public static SafetyNetVerdict Evaluate(string? candidate, string rulesText)
    {
        ArgumentNullException.ThrowIfNull(rulesText);

        var text = Unwrap(candidate ?? string.Empty);

        if (string.IsNullOrWhiteSpace(text))
        {
            return SafetyNetVerdict.Reject("empty output");
        }

        if (text.Contains("<transcript>", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("</transcript>", StringComparison.OrdinalIgnoreCase))
        {
            return SafetyNetVerdict.Reject("output contained transcript tags");
        }

        var opening = ChattyOpenings.FirstOrDefault(prefix =>
            text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            !rulesText.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

        if (opening is not null)
        {
            return SafetyNetVerdict.Reject($"output opened with \"{opening}\"");
        }

        var candidateWords = CountWords(text);
        var sourceWords = CountWords(rulesText);

        if (sourceWords > 0)
        {
            var ratio = candidateWords / (double)sourceWords;
            if (ratio < MinimumWordRatio)
            {
                return SafetyNetVerdict.Reject($"output too short ({ratio:P0} of the input's word count)");
            }

            if (ratio > MaximumWordRatio)
            {
                return SafetyNetVerdict.Reject($"output too long ({ratio:P0} of the input's word count)");
            }
        }

        return SafetyNetVerdict.Accept(text);
    }

    /// <summary>
    /// Strips the wrappers a chat model likes to add — code fences, surrounding quotes, and
    /// any &lt;think&gt; block if the no-thinking switch did not take.
    /// </summary>
    public static string Unwrap(string text)
    {
        var result = ThinkBlockPattern().Replace(text, string.Empty).Trim();
        result = CodeFencePattern().Replace(result, "$1").Trim();

        if (result.Length >= 2)
        {
            var first = result[0];
            var last = result[^1];
            var quoted = (first == '"' && last == '"')
                         || (first == '\'' && last == '\'')
                         || (first == '“' && last == '”');

            if (quoted)
            {
                result = result[1..^1].Trim();
            }
        }

        return result;
    }

    public static int CountWords(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    [GeneratedRegex(@"<think>.*?</think>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ThinkBlockPattern();

    [GeneratedRegex(@"^```[a-zA-Z]*\s*\n?(.*?)\n?```$",
        RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex CodeFencePattern();
}
