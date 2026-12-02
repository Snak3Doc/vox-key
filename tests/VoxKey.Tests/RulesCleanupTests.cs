using VoxKey.Core.Cleanup;

namespace VoxKey.Tests;

public sealed class RulesCleanupTests
{
    private static string Clean(string input) => new RulesCleanup().Apply(input);

    // ---------------- Rule 1: fillers ----------------

    [Theory]
    [InlineData("Um, I think we should go.", "I think we should go.")]
    [InlineData("I think, um, that we should go.", "I think that we should go.")]
    [InlineData("Uh, hello.", "Hello.")]
    [InlineData("That was uhh interesting.", "That was interesting.")]
    [InlineData("Er, maybe not.", "Maybe not.")]
    [InlineData("Erm, hold on.", "Hold on.")]
    [InlineData("Ah, I see.", "I see.")]
    [InlineData("Hmm, let me think.", "Let me think.")]
    [InlineData("Mm, sure.", "Sure.")]
    [InlineData("Mhm, that works.", "That works.")]
    public void StandaloneFillersAreRemoved(string input, string expected)
    {
        Assert.Equal(expected, Clean(input));
    }

    [Theory]
    [InlineData("I like it.")]
    [InlineData("You know what I mean.")]
    [InlineData("So we should go.")]
    [InlineData("Well, that's that.")]
    [InlineData("Uh-huh, exactly.")]
    [InlineData("Okay, let's go.")]
    public void MeaningfulWordsAreKept(string input)
    {
        Assert.Equal(input, Clean(input));
    }

    [Theory]
    [InlineData("The summer was hot.")]
    [InlineData("Her answer was no.")]
    [InlineData("A hummingbird appeared.")]
    [InlineData("They are German.")]
    public void FillersInsideOtherWordsAreNotTouched(string input)
    {
        Assert.Equal(input, Clean(input));
    }

    [Fact]
    public void FillerRemovalIsCaseInsensitive()
    {
        Assert.Equal("Right then.", Clean("UM, right then."));
    }

    [Fact]
    public void SeveralFillersInOneSentenceAllGo()
    {
        Assert.Equal("I think we should go.", Clean("Um, I think, uh, we should, er, go."));
    }

    [Fact]
    public void ASentenceThatIsNothingButFillerBecomesEmpty()
    {
        Assert.Equal(string.Empty, Clean("Um, uh, erm."));
    }

    // ---------------- Rule 2: duplicate words ----------------

    [Theory]
    [InlineData("I went to the the shop.", "I went to the shop.")]
    [InlineData("We we should leave.", "We should leave.")]
    [InlineData("It was was fine.", "It was fine.")]
    public void ImmediateDuplicatesCollapse(string input, string expected)
    {
        Assert.Equal(expected, Clean(input));
    }

    [Theory]
    [InlineData("He had had enough.")]
    [InlineData("I knew that that was wrong.")]
    [InlineData("It is is that simple.")]
    [InlineData("Please do do come in.")]
    [InlineData("It was very very good.")]
    [InlineData("That is really really nice.")]
    [InlineData("The answer is no no.")]
    [InlineData("Bye bye.")]
    public void LegitimatelyDoubledWordsSurvive(string input)
    {
        Assert.Equal(input, Clean(input));
    }

    [Fact]
    public void TripledWordsCollapseToOne()
    {
        Assert.Equal("The shop is open.", Clean("The the the shop is open."));
    }

    [Fact]
    public void TheFirstSpellingWins()
    {
        Assert.Equal("The shop is open.", Clean("The the shop is open."));
    }

    [Fact]
    public void ADuplicateAcrossPunctuationIsLeftAlone()
    {
        Assert.Equal("No, no that's fine.", Clean("No, no that's fine."));
    }

    // ---------------- Rule 3: tidying ----------------

    [Fact]
    public void MultipleSpacesCollapse()
    {
        Assert.Equal("Hello there.", Clean("Hello     there."));
    }

    [Theory]
    [InlineData("Hello , there.", "Hello, there.")]
    [InlineData("Wait .", "Wait.")]
    [InlineData("Really ?", "Really?")]
    [InlineData("Stop !", "Stop!")]
    [InlineData("Listen ; then speak.", "Listen; then speak.")]
    [InlineData("Note : this.", "Note: this.")]
    public void SpacesBeforePunctuationGo(string input, string expected)
    {
        Assert.Equal(expected, Clean(input));
    }

    [Fact]
    public void OrphanedLeadingCommasGo()
    {
        Assert.Equal("Then we left.", Clean(", then we left."));
    }

    [Fact]
    public void DoubledCommasCollapse()
    {
        Assert.Equal("Yes, really.", Clean("Yes,, really."));
    }

    [Fact]
    public void ACommaBeforeAStrongerMarkIsDropped()
    {
        Assert.Equal("That's all.", Clean("That's all, ."));
    }

    [Fact]
    public void TheFirstLetterIsCapitalised()
    {
        Assert.Equal("Hello there.", Clean("hello there."));
    }

    [Theory]
    [InlineData("One. two. three.", "One. Two. Three.")]
    [InlineData("Really? yes.", "Really? Yes.")]
    [InlineData("Stop! now.", "Stop! Now.")]
    public void SentencesAfterStrongPunctuationAreCapitalised(string input, string expected)
    {
        Assert.Equal(expected, Clean(input));
    }

    [Fact]
    public void AbbreviationsKeepTheirShape()
    {
        Assert.Equal("Send it to e.g. Sam.", Clean("Send it to e.g. Sam."));
    }

    [Fact]
    public void SurroundingWhitespaceIsTrimmed()
    {
        Assert.Equal("Hello.", Clean("   Hello.   "));
    }

    // ---------------- End to end ----------------

    [Fact]
    public void AMessyDictationComesOutClean()
    {
        var input = "um, so I was, uh,  thinking that that we we should , maybe ship it .";

        Assert.Equal("So I was thinking that that we should, maybe ship it.", Clean(input));
    }

    [Fact]
    public void AlreadyCleanTextIsUnchanged()
    {
        const string input = "Let's ship the installer on Friday, then tell everyone.";

        Assert.Equal(input, Clean(input));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\n")]
    public void EmptyInputGivesEmptyOutput(string input)
    {
        Assert.Equal(string.Empty, Clean(input));
    }

    [Fact]
    public void TheStepHasAStableNameForLogging()
    {
        Assert.Equal("rules", new RulesCleanup().Name);
    }
}
