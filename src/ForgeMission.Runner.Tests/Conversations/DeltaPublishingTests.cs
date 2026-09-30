using System.Runtime.CompilerServices;
using ForgeMission.Conversations.Contracts;
using ForgeMission.Core.Experts;
using ForgeMission.Core.Runtime;
using ForgeMission.Runner.Conversations;

namespace ForgeMission.Runner.Tests.Conversations;

/// <summary>Phase 53.8: a streamed step's text leaves the runner as batched, live-only
/// <c>ParticipantDelta</c> facts, published directly (no session saves) and always before the
/// step's completed message; a failed delta publish never fails the run.</summary>
public sealed class DeltaPublishingTests
{
    [Fact]
    public async Task Deltas_JoinToTheFinalText_AndAllPrecedeTheCompletedMessage()
    {
        var published = new List<ConversationProgress>();
        var command = Command();

        var state = await new MissionCommandProcessor(Runners(new ChunkRunner("Hel", "lo, ", "wor", "ld")), clock: new StoppedClock())
            .ProcessAsync(command, "dev", null, (_, _) => Task.CompletedTask,
                (progress, _, _) => { published.Add(progress); return Task.CompletedTask; }, CancellationToken.None);

        Assert.Equal(WorkerSessionPhase.Terminal, state.Phase);
        var deltas = published.Where(p => p.Kind == ConversationEventKind.ParticipantDelta).ToList();
        // The first chunk goes at once; the clock never moves, so the rest is flushed before the step completes.
        Assert.Equal(["Hel", "lo, world"], deltas.Select(d => d.Text));
        Assert.All(deltas, d => Assert.Equal((command.RunId, 1, ConversationParticipant.Forge), (d.RunId, d.Attempt, d.Participant)));
        Assert.Equal(2, deltas.Select(d => d.EventId).Distinct().Count());

        var stepMessage = published.First(p => p.Kind == ConversationEventKind.ParticipantMessage);
        Assert.Equal(string.Concat(deltas.Select(d => d.Text)), stepMessage.Text);
        Assert.True(published.IndexOf(deltas[^1]) < published.IndexOf(stepMessage));
        Assert.Equal(ConversationRunStatus.Completed, published[^1].RunStatus);
    }

    [Fact]
    public async Task Deltas_CauseNoSessionSaves()
    {
        async Task<int> SavesFor(params string[] chunks)
        {
            var saves = 0;
            await new MissionCommandProcessor(Runners(new ChunkRunner(chunks)), clock: new SteppingClock())
                .ProcessAsync(Command(), "dev", null, (_, _) => { saves++; return Task.CompletedTask; },
                    (_, _, _) => Task.CompletedTask, CancellationToken.None);
            return saves;
        }

        Assert.Equal(await SavesFor("one reply"), await SavesFor([.. Enumerable.Range(0, 40).Select(i => $"chunk {i} ")]));
    }

    [Fact]
    public async Task A_failed_delta_publish_is_dropped_and_the_run_still_completes()
    {
        var published = new List<ConversationProgress>();

        var state = await new MissionCommandProcessor(Runners(new ChunkRunner("a", "b")))
            .ProcessAsync(Command(), "dev", null, (_, _) => Task.CompletedTask, (progress, _, _) =>
            {
                if (progress.Kind == ConversationEventKind.ParticipantDelta)
                    throw new InvalidOperationException("Service Bus unavailable.");
                published.Add(progress);
                return Task.CompletedTask;
            }, CancellationToken.None);

        Assert.Equal(WorkerSessionPhase.Terminal, state.Phase);
        Assert.Contains(published, p => p.Kind == ConversationEventKind.ParticipantMessage && p.Text == "ab");
        Assert.Equal(ConversationRunStatus.Completed, published[^1].RunStatus);
    }

    [Fact]
    public void Batcher_sends_the_first_chunk_then_every_interval_or_at_the_size_limit()
    {
        var clock = new StoppedClock();
        var batcher = new ConversationDeltaBatcher(clock);

        Assert.Equal("a", batcher.Add("a"));
        Assert.Null(batcher.Add("b"));
        clock.Advance(ConversationDeltaBatcher.Interval - TimeSpan.FromMilliseconds(1));
        Assert.Null(batcher.Add("c"));
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal("bcd", batcher.Add("d"));

        var big = new string('x', ConversationDeltaBatcher.MaxChars);
        Assert.Equal(big, batcher.Add(big));

        Assert.Null(batcher.Add("e"));
        Assert.Equal("e", batcher.Drain());
        Assert.Null(batcher.Drain());
        Assert.Equal("next step", batcher.Add("next step"));
    }

    private static ConversationCommand Command() => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
        ConversationCommandKind.StartMission, "Durable", "hello", [], null,
        Launch: new DurableMissionLaunch(Guid.NewGuid(), 1, "sha256:definition", "definition", MissionHandsProfile.NoHands,
            GenericDurableMissionProcessorTests.Package()));

    private static Dictionary<string, IExpertRunner> Runners(IExpertRunner runner) =>
        new(StringComparer.Ordinal) { [DurableMissionPackageValidator.DefaultProviderProfile] = runner };

    /// <summary>Streams fixed chunks; the non-streaming path must not be taken.</summary>
    private sealed class ChunkRunner(params string[] chunks) : IExpertRunner
    {
        public Task<StepEnvelope> RunAsync(ExpertDefinition expert, Dictionary<string, object> context, CancellationToken ct = default) =>
            throw new InvalidOperationException("A tool-free llm step must stream.");

        public async IAsyncEnumerable<string> StreamAsync(ExpertDefinition expert, Dictionary<string, object> context,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var chunk in chunks)
            {
                await Task.Yield();
                yield return chunk;
            }
        }
    }

    /// <summary>A clock that moves only when told to.</summary>
    private sealed class StoppedClock : TimeProvider
    {
        private long _ticks;
        public void Advance(TimeSpan by) => _ticks += by.Ticks;
        public override long GetTimestamp() => _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }

    /// <summary>A clock that moves a full interval on every reading, so every chunk is sent.</summary>
    private sealed class SteppingClock : TimeProvider
    {
        private long _ticks;
        public override long GetTimestamp() => _ticks += ConversationDeltaBatcher.Interval.Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }
}
