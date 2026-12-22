using System.Text;
using System.Text.Json;
using Cortex.Contained.Channels.Discord.Dialog;

namespace Cortex.Contained.Channels.Discord.Tests.Dialog;

public sealed class DialogClientTests
{
    [Fact]
    public void Serialize_WritesTheTypeFirstAndCamelCaseFields()
    {
        var json = DialogClient.Serialize(new AgentTextMessage("t1", "Logged."));

        Assert.Equal("""{"type":"agent_text","turnId":"t1","delta":"Logged."}""", json);
    }

    [Fact]
    public void Parse_ReadsTheSidecarsUserTurn()
    {
        const string json = """{"type":"user_turn","turnId":"t1","text":"Log a set.","language":"en","preemptive":false,"audioMs":900,"eosToTurnMs":380,"sttMs":250,"vadStopMs":210,"smartTurnMs":35,"pTurn":0.97,"speechStartMs":4200,"speechEndMs":5100}""";

        var message = DialogClient.Parse(Encoding.UTF8.GetBytes(json));

        Assert.Equal(
            new UserTurnMessage
            {
                TurnId = "t1", Text = "Log a set.", Language = "en", AudioMs = 900, EosToTurnMs = 380, SttMs = 250,
                VadStopMs = 210, SmartTurnMs = 35, PTurn = 0.97, SpeechStartMs = 4200, SpeechEndMs = 5100,
            },
            message);
    }

    [Theory]
    [InlineData("""{"type":"no_such_message"}""")]
    [InlineData("""not json""")]
    [InlineData("""{"turnId":"t1"}""")]
    public void Parse_UnknownOrMalformed_IsNull(string json)
    {
        Assert.Null(DialogClient.Parse(Encoding.UTF8.GetBytes(json)));
    }

    [Fact]
    public void EveryMessage_RoundTrips()
    {
        DialogMessage[] messages =
        [
            new SessionStartMessage("discord-voice-default", null), new SessionEndMessage(), new UserStartedSpeakingMessage(),
            new UserStoppedSpeakingMessage(), new UserTurnMessage { TurnId = "t1", Text = "Hi" }, new TurnConfirmedMessage("t1", "Hi"),
            new TurnResumedMessage("t1"), new AgentTextMessage("t1", "Hi"), new AgentDoneMessage("t1"), new AgentToolStartedMessage("t1"),
            new BotStartedSpeakingMessage("t1"), new BotStoppedSpeakingMessage("t1", "Hi", Interrupted: false),
            new TurnFinishedMessage("t1"), new InterruptedMessage("t1", "Hi"), new SpeakMessage("p1", "Hello", "en"), new CancelMessage("t1"),
        ];

        foreach (var message in messages)
        {
            var json = DialogClient.Serialize(message);
            Assert.StartsWith("{\"type\":", json, StringComparison.Ordinal);
            Assert.Equal(message, DialogClient.Parse(Encoding.UTF8.GetBytes(json)));
        }
    }

    [Fact]
    public async Task RunAsync_SendsPostedFramesInOrderAndDispatchesWhatArrives()
    {
        var socket = new FakeDialogSocket();
        var client = new DialogClient(socket);
        var handler = new RecordingHandler();
        client.Post(new AgentTextMessage("t1", "One "));
        client.PostAudio(new byte[] { 1, 2 });
        client.Post(new AgentDoneMessage("t1"));
        socket.ReceiveJson("""{"type":"bot_started_speaking","turnId":"t1"}""");
        socket.ReceiveAudio([7, 7]);
        socket.Close();

        await client.RunAsync(handler, CancellationToken.None);

        Assert.Equal(new BotStartedSpeakingMessage("t1"), Assert.Single(handler.Messages));
        Assert.Equal(new byte[] { 7, 7 }, Assert.Single(handler.Audio));
        Assert.Equal(
            ["agent_text", "pcm", "agent_done"],
            socket.Sent.Select(frame => frame.IsText ? JsonDocument.Parse(frame.Data).RootElement.GetProperty("type").GetString() : "pcm"));
    }

    private sealed class RecordingHandler : IDialogHandler
    {
        public List<DialogMessage> Messages { get; } = [];

        public List<byte[]> Audio { get; } = [];

        public Task OnMessageAsync(DialogMessage message)
        {
            this.Messages.Add(message);
            return Task.CompletedTask;
        }

        public Task OnAudioAsync(ReadOnlyMemory<byte> pcm)
        {
            this.Audio.Add(pcm.ToArray());
            return Task.CompletedTask;
        }
    }
}
