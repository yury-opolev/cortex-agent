using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Agent.Host.Consolidation;
using Cortex.Contained.Agent.Host.Tests.Agent.Context;
using Cortex.Contained.Agent.Host.Tests.Agent.Context.Digest;
using Cortex.Contained.Contracts.Llm;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.Agent;

/// <summary>LastMessageAt means "last time content was added": removals and maintenance never move it.</summary>
public sealed class LastMessageAtSemanticsTests
{
    private static readonly DateTimeOffset Old = DateTimeOffset.UtcNow.AddHours(-5);

    private static LlmMessage Msg(string role, string text) => new() { Role = role, Content = text };

    private static ConversationHistory OldHistory(params LlmMessage[] messages)
    {
        var history = new ConversationHistory();
        foreach (var message in messages)
        {
            history.Add(message);
        }

        history.LastMessageAt = Old;
        return history;
    }

    [Fact]
    public void RemovePrefix_Removes_DoesNotChangeLastMessageAt()
    {
        var a = Msg("user", "a");
        var history = OldHistory(a, Msg("assistant", "b"));

        Assert.True(history.RemovePrefix([a], history.Epoch));

        Assert.Equal(Old, history.LastMessageAt);
    }

    [Fact]
    public void RemoveReference_Removes_DoesNotChangeLastMessageAt()
    {
        var a = Msg("user", "a");
        var history = OldHistory(a, Msg("assistant", "b"));

        Assert.True(history.RemoveReference(a));

        Assert.Equal(Old, history.LastMessageAt);
    }

    [Fact]
    public void Trim_DropsMessages_DoesNotChangeLastMessageAt()
    {
        var history = OldHistory(Msg("user", "1"), Msg("assistant", "2"), Msg("user", "3"), Msg("assistant", "4"));

        history.Trim(2);

        Assert.Equal(2, history.Count);
        Assert.Equal(Old, history.LastMessageAt);
    }

    [Fact]
    public void Clear_IsAnOwnerAction_UpdatesLastMessageAt()
    {
        var history = OldHistory(Msg("user", "1"));

        history.Clear();

        Assert.True(history.LastMessageAt > Old);
    }

    [Fact]
    public void AddGroup_AppendOrGlue_ReplaceTrailing_UpdateLastMessageAt()
    {
        var history = OldHistory(Msg("user", "1"));
        history.AddGroup([Msg("assistant", "x")]);
        Assert.True(history.LastMessageAt > Old);

        history.LastMessageAt = Old;
        history.AppendOrGlueAssistant("y");
        Assert.True(history.LastMessageAt > Old);

        history.LastMessageAt = Old;
        history.ReplaceOrAppendTrailingAssistant("z");
        Assert.True(history.LastMessageAt > Old);
    }

    [Fact]
    public void RewriteHistory_ReplacesMessages_KeepsLastMessageAtAndBumpsEpoch()
    {
        var session = new AgentSession("c");
        session.AddMessage(Msg("user", "1"));
        SetLastMessageAt(session, Old);
        var epoch = session.HistoryEpoch;

        session.RewriteHistory([Msg("user", "stripped")]);

        Assert.Equal("stripped", session.GetHistory().Single().Content);
        Assert.Equal(Old, session.LastMessageAt);
        Assert.True(session.HistoryEpoch > epoch);
    }

    // ── Restore ──────────────────────────────────────────────────────────

    [Fact]
    public void RestoreSession_PreservesSavedTimestamps_AndConversationInfo()
    {
        var created = DateTimeOffset.UtcNow.AddDays(-3);
        var session = new AgentSession("conv");

        SessionSnapshotSerializer.RestoreSession(session, new SessionSnapshotEntry
        {
            ConversationId = "conv",
            CreatedAt = created,
            LastMessageAt = Old,
            History = [Msg("user", "hi")],
        });

        Assert.Equal(Old, session.LastMessageAt);
        Assert.Equal(created, session.CreatedAt);
        Assert.Equal(Old, session.ToConversationInfo().LastMessageAt);
    }

    [Fact]
    public void RestoreSession_LegacySnapshot_FallsBackToNewestMessageTimestamp()
    {
        var newest = DateTimeOffset.UtcNow.AddHours(-9);
        var session = new AgentSession("conv");

        SessionSnapshotSerializer.RestoreSession(session, new SessionSnapshotEntry
        {
            ConversationId = "conv",
            History =
            [
                new LlmMessage { Role = "user", Content = "a", Timestamp = newest.AddMinutes(-5) },
                new LlmMessage { Role = "assistant", Content = "b", Timestamp = newest },
            ],
        }, DateTimeOffset.UtcNow.AddHours(-2));

        Assert.Equal(newest, session.LastMessageAt);
    }

    [Fact]
    public void RestoreSession_LegacySnapshotWithoutMessageTimestamps_FallsBackToSavedAt()
    {
        var savedAt = DateTimeOffset.UtcNow.AddHours(-2);
        var session = new AgentSession("conv");

        SessionSnapshotSerializer.RestoreSession(session, new SessionSnapshotEntry
        {
            ConversationId = "conv",
            History = [new LlmMessage { Role = "user", Content = "a", Timestamp = default }],
        }, savedAt);

        Assert.Equal(savedAt, session.LastMessageAt);
    }

    // ── AgentActivity end to end (real runtime as the activity source) ──

    [Fact]
    public async Task AgentActivity_AfterRestoringVoiceSessionLastActiveHoursAgo_IsNotBusy()
    {
        var store = ContextRuntimeHarness.Sessions();
        var session = store.GetOrCreate("voice-default");
        SessionSnapshotSerializer.RestoreSession(session, new SessionSnapshotEntry
        {
            ConversationId = "voice-default",
            LastMessageAt = DateTimeOffset.UtcNow.AddHours(-5),
            History = [Msg("user", "hi"), Msg("assistant", "hello")],
        });

        Assert.Equal(BusyReason.None, await CheckAsync(ContextRuntimeHarness.Create(Llm(), store, new AgentMessageChannel())));
    }

    [Fact]
    public async Task AgentActivity_AfterCompactingIdleVoiceConversation_IsNotBusy()
    {
        var store = ContextRuntimeHarness.Sessions();
        var session = store.GetOrCreate("voice-default");
        for (var i = 0; i < 8; i++)
        {
            session.AddMessage(Msg("user", $"u{i}"));
            session.AddMessage(Msg("assistant", $"a{i}"));
        }

        SetLastMessageAt(session, DateTimeOffset.UtcNow.AddHours(-5));
        var runtime = ContextRuntimeHarness.Create(Llm(), store, new AgentMessageChannel(), digests: new InMemoryConversationDigestStore());

        Assert.Equal(MaintenanceCompactionOutcome.Merged, await runtime.CompactForMaintenanceAsync("voice-default", 8, CancellationToken.None));

        Assert.Equal(BusyReason.None, await CheckAsync(runtime));
    }

    private static ILlmClient Llm()
    {
        var llm = Substitute.For<ILlmClient>();
        llm.CompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new LlmCompletionResult { Success = true, Content = DigestTestContent.Valid });
        return llm;
    }

    private static async Task<BusyReason> CheckAsync(AgentRuntime runtime)
    {
        var owner = Substitute.For<IOwnerMessageClock>();
        using var activity = new AgentActivity(runtime, owner, () => 0, _ => false, () => 20, new FakeTimeProvider(DateTimeOffset.UtcNow));
        return await activity.CheckAsync(CancellationToken.None);
    }

    private static void SetLastMessageAt(AgentSession session, DateTimeOffset value) =>
        typeof(AgentSession).GetProperty(nameof(AgentSession.LastMessageAt))!.SetValue(session, value);
}
