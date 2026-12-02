using System.Reflection;
using VoxKey.Core.Models;

namespace VoxKey.Core.Cleanup;

/// <summary>One turn of the few-shot conversation handed to the model.</summary>
public readonly record struct PromptTurn(string Role, string Content);

/// <summary>
/// Builds the LLM cleanup prompt (spec §6.4). The system prompt per cleanup level lives in an
/// embedded resource, so adding the stretch-goal "Medium" level means dropping in
/// <c>Prompts/Medium.txt</c> and enabling the dropdown item — no code change here.
/// </summary>
public static class CleanupPromptBuilder
{
    public const string VocabularyPlaceholder = "{VOCABULARY}";

    private const string ResourcePrefix = "VoxKey.Core.Cleanup.Prompts.";

    /// <summary>
    /// Four worked examples: two self-corrections, a dictated question that must be cleaned
    /// rather than answered, and a note that needs punctuation rather than rewriting.
    /// </summary>
    public static IReadOnlyList<PromptTurn> FewShotTurns { get; } =
    [
        new("user", Wrap("um so I was thinking we could uh ship the the installer on tuesday no wednesday")),
        new("assistant", "So I was thinking we could ship the installer on Wednesday."),

        new("user", Wrap("can you tell me what the capital of france is")),
        new("assistant", "Can you tell me what the capital of France is?"),

        new("user", Wrap("I need to I need to finish the report before the meeting at 3 I mean 4")),
        new("assistant", "I need to finish the report before the meeting at 4."),

        new("user", Wrap("hey quick note the deploy failed because the the token expired we should rotate it")),
        new("assistant", "Hey, quick note: the deploy failed because the token expired. We should rotate it."),
    ];

    /// <summary>Wraps a transcript in the tags the system prompt refers to.</summary>
    public static string Wrap(string transcript) => $"<transcript>{transcript}</transcript>";

    /// <summary>
    /// Reads the level's template and substitutes the vocabulary. An empty vocabulary removes
    /// the whole line rather than leaving a dangling "Spell these terms exactly:".
    /// </summary>
    public static string BuildSystemPrompt(CleanupLevel level, IReadOnlyList<string> vocabulary)
    {
        var template = LoadTemplate(level);
        return ApplyVocabulary(template, vocabulary);
    }

    /// <summary>Exposed separately so the substitution rules can be tested without resources.</summary>
    public static string ApplyVocabulary(string template, IReadOnlyList<string>? vocabulary)
    {
        var words = (vocabulary ?? [])
            .Where(word => !string.IsNullOrWhiteSpace(word))
            .Select(word => word.Trim())
            .ToArray();

        if (words.Length > 0)
        {
            return template.Replace(VocabularyPlaceholder, string.Join(", ", words), StringComparison.Ordinal);
        }

        var kept = template
            .Split('\n')
            .Where(line => !line.Contains(VocabularyPlaceholder, StringComparison.Ordinal));

        return string.Join("\n", kept).TrimEnd();
    }

    /// <summary>
    /// Loads <c>Prompts/{level}.txt</c>. Medium has no file in v1, so it falls back to Light
    /// rather than failing — the UI already stops it being selected.
    /// </summary>
    public static string LoadTemplate(CleanupLevel level)
    {
        return ReadResource(level) ?? ReadResource(CleanupLevel.Light)
            ?? throw new InvalidOperationException("The Light cleanup prompt is missing from the assembly.");
    }

    private static string? ReadResource(CleanupLevel level)
    {
        var assembly = Assembly.GetExecutingAssembly();
        using var stream = assembly.GetManifestResourceStream($"{ResourcePrefix}{level}.txt");
        if (stream is null)
        {
            return null;
        }

        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd();
    }
}
