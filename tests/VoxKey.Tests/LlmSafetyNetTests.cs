using VoxKey.Core.Cleanup;

namespace VoxKey.Tests;

public sealed class LlmSafetyNetTests
{
    private const string Rules = "I think we should ship the installer on Wednesday and tell everyone.";

    [Fact]
    public void AFaithfulRewriteIsAccepted()
    {
        const string candidate = "I think we should ship the installer on Wednesday and tell everyone.";

        var verdict = LlmSafetyNet.Evaluate(candidate, Rules);

        Assert.True(verdict.Accepted);
        Assert.Equal(candidate, verdict.Text);
        Assert.Null(verdict.Reason);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void EmptyOutputIsRejected(string? candidate)
    {
        var verdict = LlmSafetyNet.Evaluate(candidate, Rules);

        Assert.False(verdict.Accepted);
        Assert.Equal("empty output", verdict.Reason);
    }

    [Fact]
    public void OutputUnderHalfTheWordCountIsRejected()
    {
        var verdict = LlmSafetyNet.Evaluate("Ship it Wednesday.", Rules);

        Assert.False(verdict.Accepted);
        Assert.Contains("too short", verdict.Reason);
    }

    [Fact]
    public void OutputOverOneHundredAndThirtyPercentIsRejected()
    {
        var padded = string.Join(" ", Enumerable.Repeat("word", 20));

        var verdict = LlmSafetyNet.Evaluate(padded, Rules);

        Assert.False(verdict.Accepted);
        Assert.Contains("too long", verdict.Reason);
    }

    [Fact]
    public void ExactlyHalfTheWordsIsAccepted()
    {
        var source = string.Join(" ", Enumerable.Repeat("word", 10));
        var candidate = string.Join(" ", Enumerable.Repeat("word", 5));

        Assert.True(LlmSafetyNet.Evaluate(candidate, source).Accepted);
    }

    [Fact]
    public void ExactlyOneHundredAndThirtyPercentIsAccepted()
    {
        var source = string.Join(" ", Enumerable.Repeat("word", 10));
        var candidate = string.Join(" ", Enumerable.Repeat("word", 13));

        Assert.True(LlmSafetyNet.Evaluate(candidate, source).Accepted);
    }

    [Theory]
    [InlineData("Sure")]
    [InlineData("Here is")]
    [InlineData("Here's")]
    [InlineData("Certainly")]
    [InlineData("I can")]
    [InlineData("I'm sorry")]
    [InlineData("As an AI")]
    [InlineData("Cleaned")]
    public void ChattyOpeningsAreRejected(string opening)
    {
        var candidate = $"{opening} the cleaned text you asked for about shipping on Wednesday.";

        var verdict = LlmSafetyNet.Evaluate(candidate, Rules);

        Assert.False(verdict.Accepted);
        Assert.Contains(opening, verdict.Reason);
    }

    [Fact]
    public void ChattyOpeningsAreMatchedCaseInsensitively()
    {
        var verdict = LlmSafetyNet.Evaluate("SURE, we should ship the installer on Wednesday now.", Rules);

        Assert.False(verdict.Accepted);
    }

    [Fact]
    public void AnOpeningTheSpeakerActuallyUsedIsKept()
    {
        const string source = "Sure we can ship the installer on Wednesday and tell everyone about it.";
        const string candidate = "Sure, we can ship the installer on Wednesday and tell everyone about it.";

        Assert.True(LlmSafetyNet.Evaluate(candidate, source).Accepted);
    }

    [Theory]
    [InlineData("<transcript>I think we should ship the installer on Wednesday and tell everyone.</transcript>")]
    [InlineData("I think we should ship the installer on Wednesday and tell everyone.</transcript>")]
    public void TranscriptTagsAreRejected(string candidate)
    {
        var verdict = LlmSafetyNet.Evaluate(candidate, Rules);

        Assert.False(verdict.Accepted);
        Assert.Contains("transcript tags", verdict.Reason);
    }

    [Fact]
    public void TheSourceWordCountOfZeroDisablesTheRatioCheck()
    {
        Assert.True(LlmSafetyNet.Evaluate("Anything at all.", string.Empty).Accepted);
    }

    [Fact]
    public void ARejectionReasonNeverContainsTheText()
    {
        var verdict = LlmSafetyNet.Evaluate("Ship it.", Rules);

        Assert.DoesNotContain("Ship it", verdict.Reason);
    }
}

public sealed class LlmUnwrapTests
{
    [Fact]
    public void SurroundingDoubleQuotesAreStripped()
    {
        Assert.Equal("Ship it on Wednesday.", LlmSafetyNet.Unwrap("\"Ship it on Wednesday.\""));
    }

    [Fact]
    public void SmartQuotesAreStripped()
    {
        Assert.Equal("Ship it.", LlmSafetyNet.Unwrap("“Ship it.”"));
    }

    [Fact]
    public void QuotesInsideTheTextAreKept()
    {
        Assert.Equal("He said \"no\" twice.", LlmSafetyNet.Unwrap("He said \"no\" twice."));
    }

    [Fact]
    public void CodeFencesAreStripped()
    {
        Assert.Equal("Ship it on Wednesday.", LlmSafetyNet.Unwrap("```\nShip it on Wednesday.\n```"));
    }

    [Fact]
    public void LanguageTaggedCodeFencesAreStripped()
    {
        Assert.Equal("Ship it.", LlmSafetyNet.Unwrap("```text\nShip it.\n```"));
    }

    [Fact]
    public void ThinkingBlocksAreStripped()
    {
        var raw = "<think>The user wants me to clean this up.</think>\nShip it on Wednesday.";

        Assert.Equal("Ship it on Wednesday.", LlmSafetyNet.Unwrap(raw));
    }

    [Fact]
    public void AMultilineThinkingBlockIsStripped()
    {
        var raw = "<think>\nFirst I will\nconsider the options.\n</think>Ship it.";

        Assert.Equal("Ship it.", LlmSafetyNet.Unwrap(raw));
    }

    [Fact]
    public void OutputThatIsNothingButThinkingBecomesEmpty()
    {
        Assert.Equal(string.Empty, LlmSafetyNet.Unwrap("<think>hmm</think>"));
        Assert.False(LlmSafetyNet.Evaluate("<think>hmm</think>", "some rules text here").Accepted);
    }

    [Fact]
    public void PlainTextIsUntouched()
    {
        Assert.Equal("Ship it.", LlmSafetyNet.Unwrap("Ship it."));
    }
}
