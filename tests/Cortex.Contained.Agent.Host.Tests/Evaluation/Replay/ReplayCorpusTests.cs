using Cortex.Contained.Agent.Host.Evaluation.Replay;
using Cortex.Contained.Contracts.Hub;
using static Cortex.Contained.Agent.Host.Tests.Evaluation.Replay.ReplayFixtures;

namespace Cortex.Contained.Agent.Host.Tests.Evaluation.Replay;

public sealed class ReplayCorpusTests
{
    private const string Dm = "discord-dm";
    private const string Voice = "discord-voice-default";

    [Fact]
    public async Task ReadAsync_KeepsOwnerEmmaProactiveAndExternal_SkipsSystemToolAndUndelivered()
    {
        var store = Store(
            Row(Owner(1, Dm, T0, "hi")),
            Row(Emma(2, Dm, T0.AddSeconds(5), "hello")),
            Row(Emma(3, Dm, T0.AddSeconds(6), "sent", category: MessageCategory.Proactive)),
            Row(Emma(4, Dm, T0.AddSeconds(7), "/compact done", category: MessageCategory.System)),
            Row(Emma(5, Dm, T0.AddSeconds(8), "lost", category: MessageCategory.Undelivered)),
            Row(Owner(6, Dm, T0.AddSeconds(9), "x")) with { Role = "tool" });

        var messages = await new ReplayCorpusReader(store).ReadAsync(Dm, T0, T0.AddHours(1), CancellationToken.None);

        Assert.Equal([1L, 2L, 3L], messages.Select(m => m.Id));
        Assert.Equal("discord-dm", messages[0].ChannelId);
    }

    [Fact]
    public async Task ReadAsync_MoreRowsThanOnePage_ReturnsEveryInRangeRowOnceInOrder()
    {
        var to = T0.AddHours(2);
        var rows = new List<ReplayMessage>();
        for (var i = 1; i <= 50; i++)
        {
            rows.Add(Owner(i, Dm, to.AddMinutes(i), "after the range"));
        }

        for (var i = 51; i <= 1051; i++)
        {
            rows.Add(i % 2 == 0 ? Emma(i, Dm, T0.AddSeconds(i), "e" + i) : Owner(i, Dm, T0.AddSeconds(i), "o" + i));
        }

        var messages = await new ReplayCorpusReader(Store([.. rows])).ReadAsync(Dm, T0, to, CancellationToken.None);

        Assert.Equal(Enumerable.Range(51, 1001).Select(i => (long)i), messages.Select(m => m.Id));
    }

    [Fact]
    public async Task ReadPrivateEventsAsync_NoEventLog_IsNull_WithOne_AsksForTheFourTypesInTheRange()
    {
        Assert.Null(await new ReplayCorpusReader(Store(Array.Empty<ReplayMessage>())).ReadPrivateEventsAsync(T0, T0.AddHours(1), CancellationToken.None));

        var events = Substitute.For<Cortex.Contained.Agent.Host.Events.IEventQuery>();
        events.ListByTypesAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<Cortex.Contained.Agent.Host.Events.EventRecord>>([]));

        var read = await new ReplayCorpusReader(Store(Array.Empty<ReplayMessage>()), events).ReadPrivateEventsAsync(T0, T0.AddHours(1), CancellationToken.None);

        Assert.Empty(read!);
        await events.Received(1).ListByTypesAsync(
            Arg.Is<IReadOnlyCollection<string>>(types => string.Join(",", types.Order()) == "delivery_attempted,internal_note,message_sent,tool_result"),
            T0,
            T0.AddHours(1),
            ReplayCorpusReader.EventLimit,
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public void CanonicalChannel_VoiceConversation_IsDiscordVoice()
    {
        Assert.Equal("discord-voice", ReplayCorpusReader.CanonicalChannel(Voice));
    }

    [Fact]
    public void SplitSessions_SilenceOverTheGap_StartsANewSession()
    {
        var messages = new[] { Owner(1, Dm, T0, "a"), Emma(2, Dm, T0.AddMinutes(1), "b"), Owner(3, Dm, T0.AddMinutes(90), "c") };

        var sessions = ReplaySessionFinder.SplitSessions(messages, TimeSpan.FromMinutes(60));

        Assert.Equal(2, sessions.Count);
        Assert.Equal(2, sessions[0].Count);
    }

    [Fact]
    public async Task FindAsync_DateRangeQuery_ReturnsSessionsWithOwnerMessages()
    {
        var finder = new ReplaySessionFinder(
            new ReplayCorpusReader(Store(Owner(1, Voice, T0, "set a timer"), Emma(2, Voice, T0.AddSeconds(3), "done"), Emma(3, Voice, T0.AddHours(3), "reminder"))),
            (_, _, _, _) => Task.FromResult<IReadOnlyList<ReplayTopicHit>>([]),
            TimeSpan.FromMinutes(60));

        var sessions = await finder.FindAsync([new ReplaySessionQuery(ReplaySessionTypes.Gym, Voice, T0.AddHours(-1), T0.AddHours(4), null)], CancellationToken.None);

        var session = Assert.Single(sessions);
        Assert.Equal("discord-voice-default:20261130T1000", session.Id);
        Assert.Equal("discord-voice", session.ChannelId);
        Assert.Equal((1, 2), (session.OwnerMessages, session.Messages));
    }

    [Fact]
    public async Task FindAsync_TopicHit_ReturnsTheWholeSessionAroundTheHit()
    {
        var store = Store(Owner(1, Dm, T0, "new GPU?"), Emma(2, Dm, T0.AddMinutes(1), "which one"), Owner(3, Dm, T0.AddMinutes(20), "RTX"), Emma(4, Dm, T0.AddMinutes(21), "ok"));
        var finder = new ReplaySessionFinder(
            new ReplayCorpusReader(store),
            (topic, _, _, _) => Task.FromResult<IReadOnlyList<ReplayTopicHit>>([new ReplayTopicHit(Dm, T0.AddMinutes(20), T0.AddMinutes(20))]),
            TimeSpan.FromMinutes(60));

        var sessions = await finder.FindAsync([new ReplaySessionQuery(ReplaySessionTypes.Hardware, null, T0.AddDays(-1), T0.AddDays(1), "GPU")], CancellationToken.None);

        var session = Assert.Single(sessions);
        Assert.Equal((T0, T0.AddMinutes(21)), (session.From, session.To));
        Assert.Equal(ReplaySessionTypes.Hardware, session.Type);
    }

    [Fact]
    public void Build_EveryOwnerMessage_IsAPointWithRealReplyNextMessageAndPause()
    {
        var conversation = new[]
        {
            Emma(1, Dm, T0.AddHours(-1), "earlier"),
            Owner(2, Dm, T0, "hi"),
            Emma(3, Dm, T0.AddSeconds(5), "hello"),
            Emma(4, Dm, T0.AddSeconds(6), "how was it"),
            Owner(5, Dm, T0.AddMinutes(2), "good"),
            Emma(6, Dm, T0.AddMinutes(2).AddSeconds(5), "great"),
        };
        var session = new ReplaySession("s", ReplaySessionTypes.AiTopics, Dm, "discord-dm", T0, T0.AddMinutes(2).AddSeconds(5), 2, 5);

        var points = ReplayPointBuilder.Build(session, conversation, TimeSpan.FromMinutes(5), TimeZoneInfo.Utc);

        Assert.Equal(2, points.Count);
        Assert.Equal(("hi", "good", "hello\n\nhow was it", true), (points[0].OwnerMessage, points[0].NextOwnerMessage, points[0].RealReply, points[0].AfterPause));
        Assert.Contains("EMMA: earlier", points[0].RecentContext, StringComparison.Ordinal);
        Assert.Equal((null, "great", false), (points[1].NextOwnerMessage, points[1].RealReply, points[1].AfterPause));
        Assert.Equal(2L, points[0].MessageId);
    }

    [Fact]
    public void Number_OverTheCap_KeepsEvenlySpacedPointsInTimeOrder()
    {
        var session = new ReplaySession("s", ReplaySessionTypes.Gym, Dm, "discord-dm", T0, T0.AddHours(1), 10, 10);
        var conversation = Enumerable.Range(0, 10).Select(i => Owner(i + 1, Dm, T0.AddMinutes(i), "m" + i)).ToArray();

        var numbered = ReplayPointBuilder.Number(ReplayPointBuilder.Build(session, conversation, TimeSpan.FromMinutes(5), TimeZoneInfo.Utc), 4);

        Assert.Equal(["p0000", "p0001", "p0002", "p0003"], numbered.Select(p => p.Id));
        Assert.Equal(["m0", "m2", "m5", "m7"], numbered.Select(p => p.OwnerMessage));
    }
}
