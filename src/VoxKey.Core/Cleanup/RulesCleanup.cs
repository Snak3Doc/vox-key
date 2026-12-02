using System.Text.RegularExpressions;

namespace VoxKey.Core.Cleanup;

/// <summary>
/// Rule-based tidying of Parakeet's punctuated output (spec §6.3). Runs before the LLM, so the
/// model gets a cleaner input, and stands alone when AI cleanup is off.
/// </summary>
public sealed partial class RulesCleanup : ITextCleanupStep
{
    /// <summary>
    /// Tokens removed wholesale. Deliberately excludes <c>like</c>, <c>you know</c>, <c>so</c>,
    /// <c>well</c>, <c>uh-huh</c> and <c>okay</c>, which carry meaning.
    /// </summary>
    public static readonly string[] FillerWords =
        ["um", "umm", "uh", "uhh", "er", "erm", "ah", "ahh", "hmm", "mm", "mhm"];

    /// <summary>
    /// Words that are legitimately said twice in a row ("he had had enough", "is is that
    /// right"), so the duplicate collapser leaves them alone.
    /// </summary>
    public static readonly string[] AllowedDoubledWords =
        ["had", "that", "is", "do", "very", "really", "no", "bye"];

    private static readonly HashSet<string> Allowed =
        new(AllowedDoubledWords, StringComparer.OrdinalIgnoreCase);

    public string Name => "rules";

    public string Apply(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var result = RemoveFillers(text);
        result = CollapseDuplicateWords(result);
        return Tidy(result);
    }

    /// <summary>
    /// Drops standalone fillers along with a comma on either side, so "I think, um, that"
    /// becomes "I think that" rather than "I think, , that".
    /// </summary>
    public static string RemoveFillers(string text) => FillerPattern().Replace(text, " ");

    /// <summary>"the the" → "the", leaving the allowlist alone.</summary>
    public static string CollapseDuplicateWords(string text) =>
        DuplicateWordPattern().Replace(text, match =>
            Allowed.Contains(match.Groups[1].Value) ? match.Value : match.Groups[1].Value);

    /// <summary>Spacing, stray commas and sentence capitalisation.</summary>
    public static string Tidy(string text)
    {
        var result = SpaceBeforePunctuationPattern().Replace(text, "$1");
        result = DoubleCommaPattern().Replace(result, ",");
        result = CommaBeforeStrongerMarkPattern().Replace(result, "$1");
        result = MultipleSpacePattern().Replace(result, " ");
        result = LeadingCommaPattern().Replace(result, string.Empty);
        result = result.Trim();

        // "Um, uh, erm." reduces to a bare ".", which must not be pasted. Anything with no
        // letters or digits left in it counts as nothing said (spec §6.2's empty-result path).
        if (!result.Any(char.IsLetterOrDigit))
        {
            return string.Empty;
        }

        result = SentenceStartPattern().Replace(result, match =>
            match.Groups[1].Value + char.ToUpperInvariant(match.Groups[2].Value[0]));

        if (char.IsLower(result[0]))
        {
            result = char.ToUpperInvariant(result[0]) + result[1..];
        }

        return result;
    }

    // (?<![\w-]) / (?![\w-]) keep "uh-huh" and "summer" intact while still matching a bare "uh".
    [GeneratedRegex(@",?\s*(?<![\w-])(?:um|umm|uh|uhh|er|erm|ah|ahh|hmm|mm|mhm)(?![\w-])\s*,?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FillerPattern();

    [GeneratedRegex(@"\b(\w+)(?:\s+\1\b)+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DuplicateWordPattern();

    [GeneratedRegex(@"\s+([,.?!;:])", RegexOptions.CultureInvariant)]
    private static partial Regex SpaceBeforePunctuationPattern();

    [GeneratedRegex(@",(?:\s*,)+", RegexOptions.CultureInvariant)]
    private static partial Regex DoubleCommaPattern();

    [GeneratedRegex(@",\s*([.?!;:])", RegexOptions.CultureInvariant)]
    private static partial Regex CommaBeforeStrongerMarkPattern();

    [GeneratedRegex(@"[^\S\r\n]{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex MultipleSpacePattern();

    [GeneratedRegex(@"^[\s,]*,[\s,]*", RegexOptions.CultureInvariant)]
    private static partial Regex LeadingCommaPattern();

    [GeneratedRegex(@"([.?!]\s+)(\p{Ll})", RegexOptions.CultureInvariant)]
    private static partial Regex SentenceStartPattern();
}
