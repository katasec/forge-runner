using System.Text.Json;
using ForgeMission.Conversations.Contracts;
using ForgeMission.Core.Runtime;
using ForgeMission.Runner.Conversations;
using Microsoft.Extensions.AI;

namespace ForgeMission.Runner.Tests.Conversations;

/// <summary>Phase 54 Task 8b (B6/B8): every progress body leaves the runner as ordered chunk
/// messages before the fact that references it; the session-state outbox keeps only the small fact;
/// a crash between the chunks and the fact's outbox save is an ordinary Interrupted redelivery; the
/// 4 MiB cap fails the run with a short reason.</summary>
public sealed class ConversationBodyPublishingTests
{
    private static readonly string LargeReply = new string('x', 400_000) + "CODEWORD";

    [Fact]
    public async Task Every_body_is_sent_as_ordered_chunks_before_the_fact_that_references_it()
    {
        var bus = new FakeConversationBus();
        var command = bus.Start(GenericDurableMissionProcessorTests.Launch(GenericDurableMissionProcessorTests.Package()));

        await GenericDurableMissionProcessorTests.ProcessAsync(Processor(LargeReply), command, null, bus);

        var message = bus.Facts.First(f => f.Kind == ConversationEventKind.ParticipantMessage);
        Assert.Equal(LargeReply, bus.Text(message.Text));
        Assert.Equal(ConversationDeterministicIds.Body(message.EventId, ConversationBodyFields.Text), message.Text!.BodyId);
        Assert.Equal(3, bus.Chunks.Count(c => c.Body.BodyId == message.Text.BodyId));
        foreach (var fact in bus.Facts)
            AssertChunksPrecede(bus, fact);
        Assert.All(bus.Chunks, c => Assert.Equal(ConversationDeterministicIds.BodyChunk(c.Body.BodyId, c.Chunk.Index), c.Chunk.MessageId));
        Assert.All(bus.Chunks, c => Assert.Equal((command.ConversationId, "dev"), (c.ConversationId, c.TenantId)));
    }

    [Fact]
    public async Task A_hands_request_sends_its_arguments_and_continuation_chunks_before_the_request()
    {
        var bus = new FakeConversationBus();
        var command = bus.Start(GenericDurableMissionProcessorTests.Launch(GenericDurableMissionProcessorTests.Package(agent: true),
            MissionHandsProfile.ProjectWorkspace));

        await GenericDurableMissionProcessorTests.ProcessAsync(
            new MissionCommandProcessor(GenericDurableMissionProcessorTests.RequestingReadRunner()), command, null, bus);

        var request = Assert.Single(bus.Facts, f => f.Kind == ConversationEventKind.MissionHandsRequested);
        Assert.Equal(ConversationDeterministicIds.Body(request.EventId, ConversationBodyFields.Arguments), request.MissionHandsRequest!.Arguments.BodyId);
        Assert.Equal(ConversationDeterministicIds.Body(request.EventId, ConversationBodyFields.Continuation), request.OpaqueContinuation!.BodyId);
        AssertChunksPrecede(bus, request);
    }

    [Fact]
    public async Task A_crash_between_the_chunks_and_the_fact_is_interrupted_on_redelivery()
    {
        // The process dies after the first chunk of the large reply: that fact was never saved to
        // the outbox, so the redelivery is Interrupted and never publishes a fact whose chunks are missing.
        var bus = new FakeConversationBus();
        bus.FailChunk = (body, index) => body.Utf8Bytes > ConversationBodyLimits.ChunkBytes && index == 1;
        var command = bus.Start(GenericDurableMissionProcessorTests.Launch(GenericDurableMissionProcessorTests.Package()));
        WorkerSessionState? saved = null;

        await Assert.ThrowsAnyAsync<Exception>(() => GenericDurableMissionProcessorTests.ProcessAsync(
            Processor(LargeReply), command, null, bus, state => { saved = state; return Task.CompletedTask; }));
        Assert.Contains(bus.Chunks, c => c.Body.Utf8Bytes > ConversationBodyLimits.ChunkBytes);
        Assert.Null(saved!.PendingProgressJson);
        Assert.Equal(WorkerSessionPhase.ExecutingProvider, saved.Phase);
        var factsBefore = bus.Facts.Count;
        bus.FailChunk = (_, _) => false;

        var final = await GenericDurableMissionProcessorTests.ProcessAsync(
            new MissionCommandProcessor(new ThrowingExpertRunner()), command, saved, bus);

        Assert.Equal(WorkerSessionPhase.Terminal, final.Phase);
        Assert.Equal(ConversationRunStatus.Interrupted, Assert.Single(bus.Facts.Skip(factsBefore)).RunStatus);
        Assert.DoesNotContain(bus.Facts, f => f.Kind == ConversationEventKind.ParticipantMessage);
    }

    [Fact]
    public async Task A_crash_at_the_outbox_save_after_the_chunks_is_interrupted_on_redelivery()
    {
        var bus = new FakeConversationBus();
        var command = bus.Start(GenericDurableMissionProcessorTests.Launch(GenericDurableMissionProcessorTests.Package()));
        WorkerSessionState? saved = null;
        Task Save(WorkerSessionState state)
        {
            if (Pending(state)?.Kind == ConversationEventKind.ParticipantMessage)
                throw new InvalidOperationException("Process died before the outbox save.");
            saved = state;
            return Task.CompletedTask;
        }

        await Assert.ThrowsAnyAsync<Exception>(() =>
            GenericDurableMissionProcessorTests.ProcessAsync(Processor(LargeReply), command, null, bus, Save));
        Assert.Contains(bus.Chunks, c => c.Body.Utf8Bytes == System.Text.Encoding.UTF8.GetByteCount(LargeReply));
        var factsBefore = bus.Facts.Count;

        var final = await GenericDurableMissionProcessorTests.ProcessAsync(
            new MissionCommandProcessor(new ThrowingExpertRunner()), command, saved, bus);

        Assert.Equal(WorkerSessionPhase.Terminal, final.Phase);
        Assert.Equal(ConversationRunStatus.Interrupted, Assert.Single(bus.Facts.Skip(factsBefore)).RunStatus);
    }

    [Fact]
    public async Task A_crash_after_the_outbox_save_republishes_the_fact_without_resending_chunks()
    {
        var failOnce = true;
        var bus = new FakeConversationBus();
        bus.FailFact = fact => fact.Kind == ConversationEventKind.ParticipantMessage && failOnce && !(failOnce = false);
        var command = bus.Start(GenericDurableMissionProcessorTests.Launch(GenericDurableMissionProcessorTests.Package()));
        WorkerSessionState? saved = null;

        await Assert.ThrowsAnyAsync<Exception>(() => GenericDurableMissionProcessorTests.ProcessAsync(
            Processor(LargeReply), command, null, bus, state => { saved = state; return Task.CompletedTask; }));
        var pending = Pending(saved!)!;
        var chunksBefore = bus.Chunks.Count;
        var factsBefore = bus.Facts.Count;

        await GenericDurableMissionProcessorTests.ProcessAsync(new MissionCommandProcessor(new ThrowingExpertRunner()), command, saved, bus);

        var after = bus.Facts.Skip(factsBefore).ToList();
        Assert.Equal(chunksBefore, bus.Chunks.Count);
        Assert.Equal(pending.EventId, after[0].EventId);
        Assert.Equal(LargeReply, bus.Text(after[0].Text));
        Assert.Equal(ConversationRunStatus.Interrupted, after[^1].RunStatus);
    }

    [Fact]
    public async Task Session_state_stays_small_with_large_replies_and_a_large_continuation()
    {
        var saves = new List<byte[]>();
        Task Record(WorkerSessionState state)
        {
            saves.Add(JsonSerializer.SerializeToUtf8Bytes(state, WorkerSessionStateJsonContext.Default.WorkerSessionState));
            return Task.CompletedTask;
        }
        var bus = new FakeConversationBus();
        var reply = bus.Start(GenericDurableMissionProcessorTests.Launch(GenericDurableMissionProcessorTests.Package()));
        await GenericDurableMissionProcessorTests.ProcessAsync(Processor(new string('y', 1024 * 1024)), reply, null, bus, Record);

        var largeArgument = new string('z', 1024 * 1024);
        var pause = bus.Start(GenericDurableMissionProcessorTests.Launch(GenericDurableMissionProcessorTests.Package(agent: true),
            MissionHandsProfile.ProjectWorkspace));
        var waiting = await GenericDurableMissionProcessorTests.ProcessAsync(new MissionCommandProcessor(ReadRunner(largeArgument)), pause, null, bus, Record);

        var request = bus.Facts.Single(f => f.Kind == ConversationEventKind.MissionHandsRequested);
        Assert.True(request.OpaqueContinuation!.Utf8Bytes > 1024 * 1024);
        Assert.Equal(WorkerSessionPhase.WaitingForHands, waiting.Phase);
        Assert.True(saves.Max(s => s.Length) < 4096, $"Largest session save was {saves.Max(s => s.Length)} bytes.");
    }

    [Fact]
    public async Task The_hands_request_and_the_waiting_phase_are_one_outbox_save()
    {
        var saved = new List<WorkerSessionState>();
        var bus = new FakeConversationBus();
        var command = bus.Start(GenericDurableMissionProcessorTests.Launch(GenericDurableMissionProcessorTests.Package(agent: true),
            MissionHandsProfile.ProjectWorkspace));

        await GenericDurableMissionProcessorTests.ProcessAsync(new MissionCommandProcessor(GenericDurableMissionProcessorTests.RequestingReadRunner()),
            command, null, bus, state => { saved.Add(state); return Task.CompletedTask; });

        var firstWaiting = saved.First(s => s.Phase == WorkerSessionPhase.WaitingForHands);
        Assert.Equal(ConversationEventKind.MissionHandsRequested, Pending(firstWaiting)?.Kind);
    }

    [Fact]
    public async Task A_reply_over_the_body_cap_fails_the_run_with_a_short_reason()
    {
        var bus = new FakeConversationBus();
        var command = bus.Start(GenericDurableMissionProcessorTests.Launch(GenericDurableMissionProcessorTests.Package()));

        var final = await GenericDurableMissionProcessorTests.ProcessAsync(
            Processor(new string('x', ConversationBodyLimits.MaxBodyBytes + 1)), command, null, bus);

        Assert.Equal(WorkerSessionPhase.Terminal, final.Phase);
        Assert.DoesNotContain(bus.Facts, f => f.Kind == ConversationEventKind.ParticipantMessage);
        var error = Assert.Single(bus.Facts, f => f.Kind == ConversationEventKind.Error);
        Assert.Contains($"the limit is {ConversationBodyLimits.MaxBodyBytes} bytes", bus.Text(error.Reason), StringComparison.Ordinal);
        Assert.Equal(ConversationRunStatus.Failed, bus.Facts[^1].RunStatus);
        Assert.All(bus.Chunks, c => Assert.True(c.Body.Utf8Bytes <= ConversationBodyLimits.MaxBodyBytes));
    }

    [Fact]
    public async Task Tool_arguments_over_the_body_cap_fail_the_run_instead_of_pausing()
    {
        var bus = new FakeConversationBus();
        var command = bus.Start(GenericDurableMissionProcessorTests.Launch(GenericDurableMissionProcessorTests.Package(agent: true),
            MissionHandsProfile.ProjectWorkspace));

        var final = await GenericDurableMissionProcessorTests.ProcessAsync(
            new MissionCommandProcessor(ReadRunner(new string('z', ConversationBodyLimits.MaxBodyBytes))), command, null, bus);

        Assert.Equal(WorkerSessionPhase.Terminal, final.Phase);
        Assert.DoesNotContain(bus.Facts, f => f.Kind == ConversationEventKind.MissionHandsRequested);
        Assert.Contains("arguments body", bus.Text(bus.Facts.Single(f => f.Kind == ConversationEventKind.Error).Reason), StringComparison.Ordinal);
        Assert.Equal(ConversationRunStatus.Failed, bus.Facts[^1].RunStatus);
    }

    [Fact]
    public void An_error_reason_over_the_cap_is_replaced_by_a_fixed_short_reason()
    {
        var bus = new FakeConversationBus();
        var command = bus.Start(null);

        var error = ConversationFacts.Error(command, Guid.NewGuid(), null, new string('r', ConversationBodyLimits.MaxBodyBytes + 1));

        Assert.Equal(ConversationFacts.ReasonTooLarge, System.Text.Encoding.UTF8.GetString(Assert.Single(error.Bodies).Utf8.Span));
    }

    [Fact]
    public void Chunk_messages_carry_the_body_properties_raw_bytes_and_deterministic_ids()
    {
        var conversationId = Guid.NewGuid();
        var body = ConversationBodies.Create(Guid.NewGuid(), ConversationBodyFields.Text, LargeReply);

        var messages = ConversationBodies.Chunks(body)
            .Select(chunk => AzureServiceBusConversationProgressPublisher.ChunkMessage(conversationId, "tenant", body.Reference, chunk)).ToList();

        Assert.Equal(3, messages.Count);
        for (var index = 0; index < messages.Count; index++)
        {
            var message = messages[index];
            Assert.Equal(ConversationDeterministicIds.BodyChunk(body.Reference.BodyId, index).ToString("N"), message.MessageId);
            Assert.Equal(conversationId.ToString("N"), message.SessionId);
            Assert.Equal(ConversationBodyLimits.ChunkLength(body.Reference.Utf8Bytes, index), message.Body.ToArray().Length);
            Assert.True(message.Body.ToArray().Length <= ConversationBodyLimits.ChunkBytes);
            var properties = message.ApplicationProperties;
            Assert.Equal("tenant", properties["tenant_id"]);
            Assert.Equal(ConversationBodyChunkProperties.BodyChunk, properties[ConversationBodyChunkProperties.MessageKind]);
            Assert.Equal(body.Reference.BodyId.ToString("N"), properties[ConversationBodyChunkProperties.BodyId]);
            Assert.Equal(index, properties[ConversationBodyChunkProperties.ChunkIndex]);
            Assert.Equal(3, properties[ConversationBodyChunkProperties.ChunkCount]);
            Assert.Equal(body.Reference.Utf8Bytes, properties[ConversationBodyChunkProperties.BodyBytes]);
            Assert.Equal(body.Reference.Sha256, properties[ConversationBodyChunkProperties.BodySha256]);
        }
        Assert.Equal(body.Utf8.ToArray(), messages.SelectMany(m => m.Body.ToArray()).ToArray());
    }

    [Fact]
    public void Fact_messages_are_addressed_by_event_and_conversation()
    {
        var bus = new FakeConversationBus();
        var fact = ConversationFacts.Message(bus.Start(null), Guid.NewGuid(), null, "hi").Fact;

        var message = AzureServiceBusConversationProgressPublisher.FactMessage(fact, "tenant");

        Assert.Equal(fact.EventId.ToString("N"), message.MessageId);
        Assert.Equal(fact.ConversationId.ToString("N"), message.SessionId);
        Assert.Equal("tenant", message.ApplicationProperties["tenant_id"]);
        Assert.False(message.ApplicationProperties.ContainsKey(ConversationBodyChunkProperties.MessageKind));
        Assert.DoesNotContain("\"hi\"", message.Body.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Output_chunks_use_existing_raw_envelope_and_run_bound_deterministic_ids()
    {
        var command = new FakeConversationBus().Start(null);
        byte[] bytes = [0, 255, 128];
        var relative = "outputs/" + new string('a', 64) + "/1/result.bin";
        var content = new MissionContentReference(ConversationDeterministicIds.Body(command.RunId!.Value,
            "mission-content/output/" + relative["outputs/".Length..]), bytes.Length,
            ConversationBodies.Sha256Hex(bytes), "application/octet-stream", MissionContentKind.Output);
        var fact = ConversationFacts.Artifact(command, Guid.NewGuid(), 1,
            new(content.ContentId.ToString("N"), content.ContentType, "result.bin", content, relative), bytes);
        var chunk = Assert.Single(fact.ContentChunks!);
        var message = AzureServiceBusConversationProgressPublisher.ContentChunkMessage(chunk, "tenant");
        Assert.Equal(bytes, message.Body.ToArray());
        Assert.Equal(command.ConversationId.ToString("N"), message.SessionId);
        Assert.Equal(ConversationDeterministicIds.BodyChunk(content.ContentId, 0).ToString("N"), message.MessageId);
        Assert.Equal("tenant", message.ApplicationProperties["tenant_id"]);
        Assert.True(MissionContentChunkProperties.TryRead(message.ApplicationProperties.ToDictionary(), message.Body.ToMemory(), out var restored));
        Assert.Equal(command.RunId, restored.OwnerCommandId);
        Assert.Equal(content, restored.Reference);
    }

    private static MissionCommandProcessor Processor(string reply) =>
        new(new FakeExpertRunner((_, _) => new StepEnvelope(reply)));

    private static FakeExpertRunner ReadRunner(string argument) => new((_, context) =>
    {
        context["tool_calls"] = (IReadOnlyList<FunctionCallContent>)[new FunctionCallContent("provider-call", "Read",
            new Dictionary<string, object?> { ["file_path"] = argument })];
        return new StepEnvelope("requesting read");
    });

    private static ConversationProgress? Pending(WorkerSessionState state) => state.PendingProgressJson is { } json
        ? JsonSerializer.Deserialize(json, ConversationContractsJsonContext.Default.ConversationProgress)
        : null;

    /// <summary>Every chunk of every body <paramref name="fact"/> references was sent, in index
    /// order, before the fact.</summary>
    private static void AssertChunksPrecede(FakeConversationBus bus, ConversationProgress fact)
    {
        var factIndex = bus.Sent.IndexOf(fact);
        foreach (var reference in References(fact))
        {
            var chunks = bus.Sent.Select((entry, index) => (entry, index))
                .Where(e => e.entry is SentChunk c && c.Body.BodyId == reference.BodyId).ToList();
            Assert.Equal(ConversationBodyLimits.ChunkCount(reference.Utf8Bytes), chunks.Count);
            Assert.All(chunks, c => Assert.True(c.index < factIndex));
            Assert.Equal(Enumerable.Range(0, chunks.Count), chunks.Select(c => ((SentChunk)c.entry).Chunk.Index));
        }
    }

    private static IEnumerable<ConversationBodyReference> References(ConversationProgress fact) =>
        new[] { fact.Text, fact.Reason, fact.MissionHandsRequest?.Arguments, fact.OpaqueContinuation }.OfType<ConversationBodyReference>();
}
