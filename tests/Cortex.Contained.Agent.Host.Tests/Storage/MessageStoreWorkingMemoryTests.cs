using System.Text.Json.Nodes;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.History;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Agent.Host.WorkingMemory;
using Cortex.Contained.Contracts.Hub;
using Microsoft.Extensions.Logging.Abstractions;
using static Cortex.Contained.Agent.Host.Tests.WorkingMemory.WorkingMemoryTestKit;

namespace Cortex.Contained.Agent.Host.Tests.Storage;

public sealed class MessageStoreWorkingMemoryTests : IAsyncDisposable, IAsyncLifetime
{
    private static readonly string[] Private = ["webchat-default", "discord-dm", "discord-voice", "voice-default"];
    private readonly string tempDir = Path.Combine(Path.GetTempPath(), $"wm-{Guid.NewGuid():N}");
    private readonly MessageStore store;

    public MessageStoreWorkingMemoryTests()
    {
        this.store = new MessageStore(Path.Combine(this.tempDir, "messages.db"), NullLogger<MessageStore>.Instance);
    }

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

    public async ValueTask DisposeAsync()
    {
        await this.store.DisposeAsync();
        try { Directory.Delete(this.tempDir, recursive: true); } catch { /* best effort */ }
    }

    private static WorkingMemoryVersion Version(int version, string state = "Day B", long messageCursor = 0, long eventCursor = 0) =>
        new(version, [MindThread("wm_a", state: state)], messageCursor, eventCursor, 1, Now);

    private async Task<long> CountAsync(string sql)
    {
        await using var connection = await this.store.OpenReaderAsync(CancellationToken.None);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private Task<long> SaveAsync(string channel, string role, string content, TimeSpan ago, MessageCategory category = MessageCategory.Normal) =>
        this.store.SaveMessageAsync(role == "user" ? "u" : "assistant", channel, role, content, Now - ago, category: category);

    private Task<string> AppendAsync(string type, string channel, TimeSpan ago, JsonObject payload) =>
        this.store.AppendAsync(new EventDraft(type, AuthorKinds.Main) { ChannelId = channel, Ts = Now - ago, Payload = payload }, CancellationToken.None);

    private Task<WorkingMemoryInputRows> ReadAsync(long afterMessage = 0, long afterEvent = 0, int limit = 400, TimeSpan? notBeforeAgo = null) =>
        this.store.ReadWorkingMemoryInputAsync(new WorkingMemoryInputQuery(afterMessage, afterEvent, Now - (notBeforeAgo ?? TimeSpan.FromHours(12)), Private, limit), CancellationToken.None);

    [Fact]
    public async Task TryWrite_ThenGetLatest_RoundTrips()
    {
        Assert.Null(await this.store.GetLatestWorkingMemoryAsync(CancellationToken.None));

        Assert.True(await this.store.TryWriteWorkingMemoryAsync(Version(1, messageCursor: 7, eventCursor: 9), 0, CancellationToken.None));
        var latest = await this.store.GetLatestWorkingMemoryAsync(CancellationToken.None);

        Assert.NotNull(latest);
        Assert.Equal(1, latest.Version);
        Assert.Equal("Day B", Assert.Single(latest.Threads).State);
        Assert.Equal(7, latest.MessageCursor);
        Assert.Equal(9, latest.EventCursor);
        Assert.Equal(1, latest.Coalesced);
        Assert.Equal(Now, latest.UpdatedAt);
    }

    [Fact]
    public async Task TryWrite_VersionConflict_ReturnsFalseAndKeepsTheRow()
    {
        await this.store.TryWriteWorkingMemoryAsync(Version(1), 0, CancellationToken.None);

        Assert.False(await this.store.TryWriteWorkingMemoryAsync(Version(1, "again"), 0, CancellationToken.None));
        Assert.False(await this.store.TryWriteWorkingMemoryAsync(Version(3, "stale"), 2, CancellationToken.None));
        Assert.True(await this.store.TryWriteWorkingMemoryAsync(Version(2, "next"), 1, CancellationToken.None));
        Assert.Equal("next", (await this.store.GetLatestWorkingMemoryAsync(CancellationToken.None))!.Threads[0].State);
    }

    [Fact]
    public async Task TryWrite_KeepsTheLast20Versions()
    {
        for (var v = 1; v <= 25; v++)
        {
            Assert.True(await this.store.TryWriteWorkingMemoryAsync(Version(v), v - 1, CancellationToken.None));
        }

        Assert.Equal(20, await this.CountAsync("SELECT COUNT(*) FROM WorkingMemoryVersions;"));
        Assert.Equal(6, await this.CountAsync("SELECT MIN(Version) FROM WorkingMemoryVersions;"));
    }

    [Fact]
    public async Task TryWrite_AppendsAContentFreeEvent()
    {
        await this.store.TryWriteWorkingMemoryAsync(Version(1, "zqwmbody secret plan"), 0, CancellationToken.None);

        Assert.Equal(1, await this.CountAsync("SELECT COUNT(*) FROM Events WHERE Type = 'working_memory_updated' AND json_extract(Payload, '$.version') = 1 AND json_extract(Payload, '$.sha256') IS NOT NULL AND json_extract(Payload, '$.threads') = 1;"));
        Assert.Equal(0, await this.CountAsync("SELECT COUNT(*) FROM Events WHERE Payload LIKE '%zqwmbody%';"));
    }

    [Fact]
    public async Task Clear_DeletesVersionsAndWritesAnEmptyMarkerAtTheCurrentCursors()
    {
        var lastMessage = await this.SaveAsync("discord-dm", "user", "hi", TimeSpan.FromMinutes(1));
        await this.store.TryWriteWorkingMemoryAsync(Version(1), 0, CancellationToken.None);
        await this.store.TryWriteWorkingMemoryAsync(Version(2), 1, CancellationToken.None);

        var deleted = await this.store.ClearWorkingMemoryAsync("owner", Now, CancellationToken.None);

        Assert.Equal(2, deleted);
        var marker = await this.store.GetLatestWorkingMemoryAsync(CancellationToken.None);
        Assert.NotNull(marker);
        Assert.Equal(3, marker.Version);
        Assert.Empty(marker.Threads);
        Assert.Equal(0, marker.Coalesced);
        Assert.Equal(lastMessage, marker.MessageCursor);
        Assert.Equal(1, await this.CountAsync("SELECT COUNT(*) FROM WorkingMemoryVersions;"));
        Assert.Equal(1, await this.CountAsync("SELECT COUNT(*) FROM Events WHERE Type = 'working_memory_cleared' AND json_extract(Payload, '$.reason') = 'owner' AND json_extract(Payload, '$.deletedVersions') = 2;"));
    }

    [Fact]
    public async Task Clear_PartADisabledAndNothingToClear_WritesNoMarkerAndNoEvent()
    {
        this.store.WorkingMemoryEnabled = () => false;
        Assert.Equal(0, await this.store.ClearWorkingMemoryAsync("reset", Now, CancellationToken.None));
        Assert.Equal(0, await this.CountAsync("SELECT COUNT(*) FROM WorkingMemoryVersions;"));
        Assert.Equal(0, await this.CountAsync("SELECT COUNT(*) FROM Events WHERE Type = 'working_memory_cleared';"));

        await this.store.TryWriteWorkingMemoryAsync(Version(1), 0, CancellationToken.None);
        await this.store.ClearWorkingMemoryAsync("owner", Now, CancellationToken.None);
        Assert.Equal(1, await this.CountAsync("SELECT COUNT(*) FROM Events WHERE Type = 'working_memory_cleared';"));

        Assert.Equal(0, await this.store.ClearWorkingMemoryAsync("reset_all", Now, CancellationToken.None));

        Assert.Equal(2, (await this.store.GetLatestWorkingMemoryAsync(CancellationToken.None))!.Version);
        Assert.Equal(1, await this.CountAsync("SELECT COUNT(*) FROM WorkingMemoryVersions;"));
        Assert.Equal(1, await this.CountAsync("SELECT COUNT(*) FROM Events WHERE Type = 'working_memory_cleared';"));
    }

    [Fact]
    public async Task Purge_PartADisabledAndNothingInWorkingMemory_WritesNoMarkerAndNoEvent()
    {
        this.store.WorkingMemoryEnabled = () => false;
        await this.SaveAsync("discord-dm", "user", "hi", TimeSpan.FromMinutes(1));

        await this.store.PurgeAsync(new MessagePurgeRequest(new HistoryPurgeScope("discord-dm", null)), CancellationToken.None);

        Assert.Equal(0, await this.CountAsync("SELECT COUNT(*) FROM WorkingMemoryVersions;"));
        Assert.Equal(0, await this.CountAsync("SELECT COUNT(*) FROM Events WHERE Type = 'working_memory_cleared';"));
    }

    [Fact]
    public async Task Clear_PartAEnabledAndEmpty_StillBumpsTheVersionSoAnInFlightWriterConflicts()
    {
        // An update that read "no versions" and is still calling the reflector.
        Assert.Equal(0, await this.store.ClearWorkingMemoryAsync("reset", Now, CancellationToken.None));

        Assert.False(await this.store.TryWriteWorkingMemoryAsync(Version(1, "built from reset content"), 0, CancellationToken.None));
        var latest = await this.store.GetLatestWorkingMemoryAsync(CancellationToken.None);
        Assert.Equal(1, latest!.Version);
        Assert.Empty(latest.Threads);
        Assert.Equal(0, await this.CountAsync("SELECT COUNT(*) FROM Events WHERE Type = 'working_memory_cleared';"));
        Assert.True(await this.store.TryWriteWorkingMemoryAsync(Version(2), 1, CancellationToken.None));
    }

    [Fact]
    public async Task Clear_PartAEnabledAndAlreadyEmpty_BumpsTheMarkerWithoutAnEvent()
    {
        await this.store.ClearWorkingMemoryAsync("reset", Now, CancellationToken.None);
        await this.store.ClearWorkingMemoryAsync("reset_all", Now, CancellationToken.None);

        Assert.Equal(2, (await this.store.GetLatestWorkingMemoryAsync(CancellationToken.None))!.Version);
        Assert.Equal(1, await this.CountAsync("SELECT COUNT(*) FROM WorkingMemoryVersions;"));
        Assert.Equal(0, await this.CountAsync("SELECT COUNT(*) FROM Events WHERE Type = 'working_memory_cleared';"));
    }

    [Fact]
    public async Task Purge_PartAEnabledAndNothingStored_WritesTheMarkerButNoEvent()
    {
        await this.SaveAsync("discord-dm", "user", "hi", TimeSpan.FromMinutes(1));

        await this.store.PurgeAsync(new MessagePurgeRequest(new HistoryPurgeScope("discord-dm", null)), CancellationToken.None);

        Assert.Equal(1, (await this.store.GetLatestWorkingMemoryAsync(CancellationToken.None))!.Version);
        Assert.False(await this.store.TryWriteWorkingMemoryAsync(Version(1), 0, CancellationToken.None));
        Assert.Equal(0, await this.CountAsync("SELECT COUNT(*) FROM Events WHERE Type = 'working_memory_cleared';"));
    }

    [Fact]
    public async Task Clear_AnInFlightWriterConflicts()
    {
        await this.store.TryWriteWorkingMemoryAsync(Version(1), 0, CancellationToken.None);
        await this.store.ClearWorkingMemoryAsync("reset", Now, CancellationToken.None);

        Assert.False(await this.store.TryWriteWorkingMemoryAsync(Version(2), 1, CancellationToken.None));
        Assert.True(await this.store.TryWriteWorkingMemoryAsync(Version(3), 2, CancellationToken.None));
    }

    [Fact]
    public async Task ReadInput_ReturnsOwnerAndAssistantRowsAndEvents_OfPrivateChannelsOnly()
    {
        var owner = await this.SaveAsync("discord-dm", "user", "leg press done", TimeSpan.FromMinutes(5));
        await this.SaveAsync("discord-guild", "user", "server chatter", TimeSpan.FromMinutes(4));
        await this.SaveAsync("discord-dm", "user", "task instruction", TimeSpan.FromMinutes(4), MessageCategory.Internal);
        var reply = await this.SaveAsync("discord-dm", "assistant", "nice", TimeSpan.FromMinutes(3));
        await this.AppendAsync(EventTypes.ToolResult, "discord-dm", TimeSpan.FromMinutes(3), new JsonObject { ["tool"] = "web_search", ["ok"] = true });
        await this.AppendAsync(EventTypes.ToolResult, "discord-guild", TimeSpan.FromMinutes(3), new JsonObject { ["tool"] = "web_search", ["ok"] = true });
        await this.AppendAsync(EventTypes.DeliveryAttempted, "discord-dm", TimeSpan.FromMinutes(2), new JsonObject { ["attempt"] = 2 });

        var rows = await this.ReadAsync();

        Assert.Equal([owner, reply], rows.Messages.Select(m => m.Id));
        var tool = Assert.Single(rows.Events);
        Assert.Equal(EventTypes.ToolResult, tool.Type);
        Assert.Equal("discord-dm", tool.ChannelId);
        Assert.True(rows.MessageCursor >= reply);
        Assert.True(rows.EventCursor >= tool.Seq);
    }

    [Fact]
    public async Task ReadInput_ProactiveRows_FollowTheOriginOfTheRunThatSentThem()
    {
        long fromPrivate;
        long fromGuild;
        long legacy;
        using (RunScope.Begin(new RunProvenance("run_private", AuthorKinds.Main, null, "discord-dm", null)))
        {
            fromPrivate = await this.SaveAsync("webchat-default", "assistant", "from a private turn", TimeSpan.FromMinutes(5), MessageCategory.Proactive);
        }

        using (RunScope.Begin(new RunProvenance("run_guild", AuthorKinds.Main, null, "discord-guild", null)))
        {
            fromGuild = await this.SaveAsync("discord-dm", "assistant", "text derived from server chatter", TimeSpan.FromMinutes(4), MessageCategory.Proactive);
        }

        legacy = await this.SaveAsync("discord-dm", "assistant", "stored outside any run", TimeSpan.FromMinutes(3), MessageCategory.Proactive);

        var rows = await this.ReadAsync();

        Assert.Equal([fromPrivate, legacy], rows.Messages.Select(m => m.Id));
        Assert.DoesNotContain(fromGuild, rows.Messages.Select(m => m.Id));
        Assert.Equal([legacy], rows.UnverifiedMessageIds.OrderBy(i => i));
    }

    [Fact]
    public async Task OriginLookups_UseTheFirstInsertEvent_EvenWhenALaterEventCarriesAnOrigin()
    {
        var row = await this.SaveAsync("discord-dm", "assistant", "stored outside any run", TimeSpan.FromMinutes(3), MessageCategory.Proactive);
        await this.store.AppendAsync(new EventDraft(EventTypes.MessageSent, AuthorKinds.Main) { ChannelId = "discord-dm", MessageRowId = row, Ts = Now - TimeSpan.FromMinutes(3) }, CancellationToken.None);
        await this.store.AppendAsync(new EventDraft(EventTypes.InternalNote, AuthorKinds.Main) { ChannelId = "discord-dm", MessageRowId = row, Ts = Now - TimeSpan.FromMinutes(2), Payload = new JsonObject { ["origin"] = "discord-guild" } }, CancellationToken.None);

        var origins = await this.store.GetNotificationOriginsAsync([row], CancellationToken.None);
        var input = await this.ReadAsync();

        Assert.Empty(origins);
        Assert.Equal([row], input.Messages.Select(m => m.Id));
        Assert.Equal([row], input.UnverifiedMessageIds);
    }

    [Fact]
    public async Task ReadInput_OrdinaryReplies_AreNeverUnverified()
    {
        long reply;
        using (RunScope.Begin(new RunProvenance("run_dm", AuthorKinds.Main, null, "discord-dm", null)))
        {
            reply = await this.SaveAsync("discord-dm", "assistant", "an ordinary reply", TimeSpan.FromMinutes(2));
        }

        var rows = await this.ReadAsync();

        Assert.Equal([reply], rows.Messages.Select(m => m.Id));
        Assert.Empty(rows.UnverifiedMessageIds);
    }

    [Fact]
    public async Task ReadInput_RepliesOfARunFromTheGuild_AreLeftOut()
    {
        long fromGuild;
        long ordinary;
        using (RunScope.Begin(new RunProvenance("run_completion", AuthorKinds.Main, null, "discord-dm", null) { OriginChannelId = "discord-guild" }))
        {
            fromGuild = await this.SaveAsync("discord-dm", "assistant", "result of a subagent started in the guild", TimeSpan.FromMinutes(3));
        }

        using (RunScope.Begin(new RunProvenance("run_dm", AuthorKinds.Main, null, "discord-dm", null)))
        {
            ordinary = await this.SaveAsync("discord-dm", "assistant", "an ordinary reply", TimeSpan.FromMinutes(2));
        }

        var rows = await this.ReadAsync();

        Assert.Equal([ordinary], rows.Messages.Select(m => m.Id));
        Assert.DoesNotContain(fromGuild, rows.Messages.Select(m => m.Id));
        Assert.Empty(rows.UnverifiedMessageIds);
    }

    [Fact]
    public async Task ReadInput_StartsAfterTheCursors_AndSkipsRowsOlderThanNotBefore()
    {
        var first = await this.SaveAsync("discord-dm", "user", "old", TimeSpan.FromMinutes(5));
        await this.SaveAsync("discord-dm", "user", "ancient", TimeSpan.FromHours(20));
        var second = await this.SaveAsync("webchat-default", "user", "new", TimeSpan.FromMinutes(1));

        var rows = await this.ReadAsync(afterMessage: first);

        Assert.Equal([second], rows.Messages.Select(m => m.Id));
    }

    [Fact]
    public async Task ReadInput_OverTheLimit_KeepsTheNewestInIdOrder()
    {
        var ids = new List<long>();
        for (var i = 0; i < 5; i++)
        {
            ids.Add(await this.SaveAsync("discord-dm", "user", "m" + i, TimeSpan.FromMinutes(10 - i)));
        }

        var rows = await this.ReadAsync(limit: 2);

        Assert.Equal(ids.Skip(3), rows.Messages.Select(m => m.Id));
        Assert.Equal(ids[^1], rows.MessageCursor);
    }

    [Fact]
    public async Task Purge_ClearsWorkingMemoryInTheSameTransaction()
    {
        await this.SaveAsync("discord-dm", "user", "hi", TimeSpan.FromMinutes(1));
        await this.store.TryWriteWorkingMemoryAsync(Version(1), 0, CancellationToken.None);

        await this.store.PurgeAsync(new MessagePurgeRequest(new HistoryPurgeScope("discord-dm", null)), CancellationToken.None);

        var latest = await this.store.GetLatestWorkingMemoryAsync(CancellationToken.None);
        Assert.NotNull(latest);
        Assert.Equal(2, latest.Version);
        Assert.Empty(latest.Threads);
        Assert.Equal(1, await this.CountAsync("SELECT COUNT(*) FROM Events WHERE Type = 'working_memory_cleared' AND json_extract(Payload, '$.reason') = 'purge';"));
    }
}
