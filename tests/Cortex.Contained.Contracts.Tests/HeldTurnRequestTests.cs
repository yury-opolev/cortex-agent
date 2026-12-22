using System.Text.Json;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Contracts.Tests;

public class HeldTurnRequestTests
{
    [Fact]
    public void FromProperties_ReadsTheTurnAndItsAction()
    {
        var properties = new Dictionary<string, string>
        {
            ["voice"] = "true",
            [HeldTurnRequest.TurnIdProperty] = "c1",
            [HeldTurnRequest.ActionProperty] = "release",
        };

        Assert.Equal(new HeldTurnRequest { TurnId = "c1", Action = HeldTurnAction.Release }, HeldTurnRequest.FromProperties(properties));
    }

    [Fact]
    public void FromProperties_IsNullWithoutATurnOrWithAnUnknownAction()
    {
        Assert.Null(HeldTurnRequest.FromProperties(null));
        Assert.Null(HeldTurnRequest.FromProperties(new Dictionary<string, string> { ["voice"] = "true" }));
        Assert.Null(HeldTurnRequest.FromProperties(new Dictionary<string, string>
        {
            [HeldTurnRequest.TurnIdProperty] = "c1",
            [HeldTurnRequest.ActionProperty] = "maybe",
        }));
    }

    [Fact]
    public void AHeldMessage_CrossesTheHubAsJson()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var message = new HubInboundMessage
        {
            ConversationId = "discord-voice-default",
            ChannelId = "discord-voice",
            SenderIdHash = "h",
            Text = "Log a set.",
            Held = new HeldTurnRequest { TurnId = "c1", Action = HeldTurnAction.Hold },
        };

        var copy = JsonSerializer.Deserialize<HubInboundMessage>(JsonSerializer.Serialize(message, options), options);

        Assert.Equal(message.Held, copy!.Held);
    }
}
