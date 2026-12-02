namespace VoxKey.Core.Models;

/// <summary>The outcome of running one <see cref="DictationJob"/> through the pipeline.</summary>
public sealed class DictationResult
{
    public required Guid JobId { get; init; }

    /// <summary>Parakeet's output, untouched.</summary>
    public required string RawText { get; init; }

    /// <summary>After rule-based cleanup, or <see cref="RawText"/> when that step is off.</summary>
    public required string RulesText { get; init; }

    /// <summary>The LLM's candidate text, or null when the LLM step did not run.</summary>
    public string? LlmText { get; init; }

    /// <summary>What actually gets pasted.</summary>
    public required string FinalText { get; init; }

    public TimeSpan AsrTime { get; init; }

    public TimeSpan LlmTime { get; init; }

    /// <summary>True when the LLM ran but its output was rejected by the safety net (spec §6.4).</summary>
    public bool LlmRejectedBySafetyNet { get; init; }

    /// <summary>Why the safety net rejected the LLM output. Never contains transcript text.</summary>
    public string? LlmRejectionReason { get; init; }
}
