using System.Collections.Concurrent;
using VoxKey.Core.Asr;
using VoxKey.Core.Models;
using VoxKey.Core.Pipeline;
using VoxKey.Core.Settings;

namespace VoxKey.Tests;

/// <summary>Stand-in ASR engine that returns canned text, in order.</summary>
internal sealed class FakeAsr : IAsrEngine
{
    private readonly Queue<string> _results;

    public FakeAsr(params string[] results) => _results = new Queue<string>(results);

    public ModelStatus Status => ModelStatus.Ready;

    public string Provider => "fake";

    public List<int> SampleCounts { get; } = [];

    public Exception? ThrowOnTranscribe { get; set; }

    public void Load()
    {
    }

    public string Transcribe(float[] samples16kMono)
    {
        SampleCounts.Add(samples16kMono.Length);

        if (ThrowOnTranscribe is not null)
        {
            throw ThrowOnTranscribe;
        }

        return _results.Count > 0 ? _results.Dequeue() : string.Empty;
    }

    public void Dispose()
    {
    }
}

internal sealed class FakePaster : IPaster
{
    public ConcurrentQueue<string> Pasted { get; } = new();

    public PasteOutcome Outcome { get; set; } = PasteOutcome.Pasted;

    public PasteOutcome Paste(string text)
    {
        Pasted.Enqueue(text);
        return Outcome;
    }
}

public sealed class DictationPipelineTests
{
    /// <summary>
    /// A job whose audio is loud enough to pass the speech gate, so these tests exercise the
    /// pipeline rather than the gate. <see cref="SilentJob"/> covers the other side.
    /// </summary>
    private static DictationJob Job(int samples = 16_000)
    {
        var audio = new float[samples];
        for (var i = 0; i < audio.Length; i++)
        {
            audio[i] = i % 2 == 0 ? 0.2f : -0.2f;
        }

        return new DictationJob(audio, DateTime.UtcNow.AddSeconds(-1), DateTime.UtcNow, RecordingMode.Hold);
    }

    private static DictationJob SilentJob(int samples = 16_000) =>
        new(new float[samples], DateTime.UtcNow.AddSeconds(-1), DateTime.UtcNow, RecordingMode.Hold);

    /// <summary>
    /// A long recording that pauses every few seconds, as real dictation does. The chunker
    /// only cuts at pauses, so continuous tone would deliberately stay in one piece.
    /// </summary>
    private static DictationJob LongJobWithPauses(double seconds)
    {
        const int rate = 16_000;
        var audio = new float[(int)(rate * seconds)];

        for (var i = 0; i < audio.Length; i++)
        {
            // 8 s of speech, then 0.4 s of quiet, repeating.
            var inCycle = (i % (int)(rate * 8.4)) / (double)rate;
            var loud = inCycle < 8.0;
            audio[i] = loud ? (i % 2 == 0 ? 0.2f : -0.2f) : 0f;
        }

        return new DictationJob(audio, DateTime.UtcNow.AddSeconds(-seconds), DateTime.UtcNow, RecordingMode.HandsFree);
    }

    private static async Task<T> WaitFor<T>(Func<T?> probe, TimeSpan? timeout = null) where T : class
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
        while (DateTime.UtcNow < deadline)
        {
            if (probe() is { } value)
            {
                return value;
            }

            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        throw new TimeoutException("The pipeline did not produce a result in time.");
    }

    [Fact]
    public async Task AJobIsTranscribedCleanedAndPasted()
    {
        var paster = new FakePaster();
        await using var pipeline = new DictationPipeline(
            new FakeAsr("um, I think we should ship it."), paster, () => new AppSettings());

        pipeline.Enqueue(Job());

        var result = await WaitFor(() => paster.Pasted.TryPeek(out var text) ? text : null);

        Assert.Equal("I think we should ship it.", result);
    }

    [Fact]
    public async Task RulesCleanupCanBeTurnedOff()
    {
        var paster = new FakePaster();
        var settings = new AppSettings { RulesCleanupEnabled = false, LlmCleanupEnabled = false };
        await using var pipeline = new DictationPipeline(
            new FakeAsr("um, I think we should ship it."), paster, () => settings);

        pipeline.Enqueue(Job());

        var result = await WaitFor(() => paster.Pasted.TryPeek(out var text) ? text : null);

        Assert.Equal("um, I think we should ship it.", result);
    }

    [Fact]
    public async Task AnEmptyTranscriptPastesNothingAndSaysSo()
    {
        var paster = new FakePaster();
        PipelineNotice? notice = null;
        await using var pipeline = new DictationPipeline(new FakeAsr("   "), paster, () => new AppSettings());
        pipeline.Notice += value => notice = value;

        pipeline.Enqueue(Job());

        await WaitFor(() => notice is null ? null : (object)notice);

        Assert.Equal(PipelineNotice.NothingHeard, notice);
        Assert.Empty(paster.Pasted);
    }

    [Fact]
    public async Task ATranscriptOfNothingButFillerCountsAsNothingHeard()
    {
        var paster = new FakePaster();
        PipelineNotice? notice = null;
        await using var pipeline = new DictationPipeline(new FakeAsr("Um, uh."), paster, () => new AppSettings());
        pipeline.Notice += value => notice = value;

        pipeline.Enqueue(Job());

        await WaitFor(() => notice is null ? null : (object)notice);

        Assert.Equal(PipelineNotice.NothingHeard, notice);
        Assert.Empty(paster.Pasted);
    }

    [Fact]
    public async Task ALongRecordingIsTranscribedInPiecesAndJoinedInOrder()
    {
        var paster = new FakePaster();
        var asr = new FakeAsr("First part.", "Second part.", "Third part.",
            "Fourth part.", "Fifth part.", "Sixth part.", "Seventh part.", "Eighth part.",
            "Ninth part.", "Tenth part.", "Eleventh part.", "Twelfth part.");
        var settings = new AppSettings { RulesCleanupEnabled = false, LlmCleanupEnabled = false };
        await using var pipeline = new DictationPipeline(asr, paster, () => settings);

        // Five minutes of speech with normal pauses: well past the chunking threshold.
        pipeline.Enqueue(LongJobWithPauses(300));

        var result = await WaitFor(() => paster.Pasted.TryPeek(out var text) ? text : null);

        Assert.True(asr.SampleCounts.Count > 1, "a five-minute clip should reach the engine in pieces");
        Assert.Equal(16_000 * 300, asr.SampleCounts.Sum());
        Assert.DoesNotContain(0, asr.SampleCounts);
        Assert.StartsWith("First part. Second part.", result);
    }

    [Fact]
    public async Task ContinuousSpeechWithNoPausesIsTranscribedWhole()
    {
        // Accuracy over latency: cutting here would clip a word, so the engine gets it all.
        var paster = new FakePaster();
        var asr = new FakeAsr("One long sentence.");
        await using var pipeline = new DictationPipeline(asr, paster, () => new AppSettings());

        pipeline.Enqueue(Job(samples: 16_000 * 120));

        await WaitFor(() => paster.Pasted.Count == 1 ? "done" : null);

        Assert.Equal([16_000 * 120], asr.SampleCounts);
    }

    [Fact]
    public async Task AShortRecordingStillReachesTheEngineWhole()
    {
        var paster = new FakePaster();
        var asr = new FakeAsr("Hello there.");
        await using var pipeline = new DictationPipeline(asr, paster, () => new AppSettings());

        pipeline.Enqueue(Job(samples: 16_000 * 5));

        await WaitFor(() => paster.Pasted.Count == 1 ? "done" : null);

        Assert.Equal([16_000 * 5], asr.SampleCounts);
    }

    [Fact]
    public async Task SilentAudioIsNeverTranscribed()
    {
        // Guards the reported bug: a short silent tap made the engine invent "Okay." / "Yeah."
        var paster = new FakePaster();
        var asr = new FakeAsr("Okay.");
        PipelineNotice? notice = null;
        await using var pipeline = new DictationPipeline(asr, paster, () => new AppSettings());
        pipeline.Notice += value => notice = value;

        pipeline.Enqueue(SilentJob());

        await WaitFor(() => notice is null ? null : (object)notice);

        Assert.Equal(PipelineNotice.NothingHeard, notice);
        Assert.Empty(paster.Pasted);
        Assert.Empty(asr.SampleCounts);
    }

    [Fact]
    public async Task JobsArePastedInTheOrderTheyWereQueued()
    {
        var paster = new FakePaster();
        await using var pipeline = new DictationPipeline(
            new FakeAsr("One.", "Two.", "Three."), paster, () => new AppSettings());

        pipeline.Enqueue(Job());
        pipeline.Enqueue(Job());
        pipeline.Enqueue(Job());

        await WaitFor(() => paster.Pasted.Count == 3 ? "done" : null);

        Assert.Equal(["One.", "Two.", "Three."], paster.Pasted.ToArray());
    }

    [Fact]
    public async Task TheQueueDepthRisesAndFallsBackToZero()
    {
        var paster = new FakePaster();
        var depths = new ConcurrentQueue<int>();
        await using var pipeline = new DictationPipeline(
            new FakeAsr("One.", "Two."), paster, () => new AppSettings());
        pipeline.QueueDepthChanged += depths.Enqueue;

        pipeline.Enqueue(Job());
        pipeline.Enqueue(Job());

        await WaitFor(() => paster.Pasted.Count == 2 && pipeline.QueueDepth == 0 ? "done" : null);

        Assert.Contains(depths, depth => depth >= 1);
        Assert.Equal(0, pipeline.QueueDepth);
    }

    [Fact]
    public async Task TheNoTextFieldOutcomeIsReported()
    {
        var paster = new FakePaster { Outcome = PasteOutcome.NoTextField };
        PipelineNotice? notice = null;
        await using var pipeline = new DictationPipeline(new FakeAsr("Hello there."), paster, () => new AppSettings());
        pipeline.Notice += value => notice = value;

        pipeline.Enqueue(Job());

        await WaitFor(() => notice is null ? null : (object)notice);

        Assert.Equal(PipelineNotice.NoTextField, notice);
    }

    [Fact]
    public async Task TheAdminWindowOutcomeIsReported()
    {
        var paster = new FakePaster { Outcome = PasteOutcome.AdminWindow };
        PipelineNotice? notice = null;
        await using var pipeline = new DictationPipeline(new FakeAsr("Hello there."), paster, () => new AppSettings());
        pipeline.Notice += value => notice = value;

        pipeline.Enqueue(Job());

        await WaitFor(() => notice is null ? null : (object)notice);

        Assert.Equal(PipelineNotice.AdminWindow, notice);
    }

    [Fact]
    public async Task AFailingJobDoesNotStopTheQueue()
    {
        var paster = new FakePaster();
        var asr = new FakeAsr("Second one.") { ThrowOnTranscribe = new InvalidOperationException("boom") };
        await using var pipeline = new DictationPipeline(asr, paster, () => new AppSettings());

        pipeline.Enqueue(Job());
        asr.ThrowOnTranscribe = null;
        pipeline.Enqueue(Job());

        var result = await WaitFor(() => paster.Pasted.TryPeek(out var text) ? text : null);

        Assert.Equal("Second one.", result);
    }

    [Fact]
    public async Task TheResultCarriesEveryStageOfTheText()
    {
        var paster = new FakePaster();
        DictationResult? result = null;
        await using var pipeline = new DictationPipeline(
            new FakeAsr("um, ship it on friday."), paster, () => new AppSettings());
        pipeline.JobCompleted += value => result = value;

        pipeline.Enqueue(Job());

        var completed = await WaitFor(() => result);

        Assert.Equal("um, ship it on friday.", completed.RawText);
        Assert.Equal("Ship it on friday.", completed.RulesText);
        Assert.Equal("Ship it on friday.", completed.FinalText);
        Assert.Null(completed.LlmText);
        Assert.False(completed.LlmRejectedBySafetyNet);
    }

    [Fact]
    public async Task TheWholeRecordingIsHandedToTheEngineInOnePass()
    {
        var paster = new FakePaster();
        var asr = new FakeAsr("Hello.");
        await using var pipeline = new DictationPipeline(asr, paster, () => new AppSettings());

        pipeline.Enqueue(Job(samples: 48_000));

        await WaitFor(() => paster.Pasted.Count == 1 ? "done" : null);

        Assert.Equal([48_000], asr.SampleCounts);
    }
}
