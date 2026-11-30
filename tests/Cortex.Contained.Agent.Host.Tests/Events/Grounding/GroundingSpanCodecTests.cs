using System.Text.Json.Nodes;
using Cortex.Contained.Agent.Host.Events.Grounding;

namespace Cortex.Contained.Agent.Host.Tests.Events.Grounding;

public sealed class GroundingSpanCodecTests
{
    private const string Text = "You slept 7h47m and fell asleep at 23:10, sleep score 92%";

    private static GroundingResult Canonical() =>
        GroundingTestKit.Check(Text, evidence: [("ev_fitbit", """{"startTime":"2026-11-29T23:10:00.000","minutesAsleep":467}""")]);

    [Fact]
    public void EncodeDecode_RoundTrips()
    {
        var result = Canonical();

        var decoded = GroundingSpanCodec.Decode(JsonNode.Parse(GroundingSpanCodec.Encode(result).ToJsonString()));

        Assert.NotNull(decoded);
        Assert.Equal(result.Spans, decoded.Spans);
        Assert.Equal((result.TextSha, result.Grounded, result.Ungrounded, result.Partial), (decoded.TextSha, decoded.Grounded, decoded.Ungrounded, decoded.Partial));
    }

    [Fact]
    public void Encode_IsContentFree()
    {
        var json = GroundingSpanCodec.Encode(Canonical()).ToJsonString();

        Assert.DoesNotContain("7h47m", json, StringComparison.Ordinal);
        Assert.DoesNotContain("23:10", json, StringComparison.Ordinal);
        Assert.DoesNotContain("92", json, StringComparison.Ordinal);
        Assert.Contains("\"k\":\"duration\"", json, StringComparison.Ordinal);
        Assert.Contains("\"st\":\"u\"", json, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{"v":2,"textSha":"abc","spans":[]}""")]
    [InlineData("""{"v":1,"spans":[]}""")]
    [InlineData("not json")]
    public void Deserialize_AbsentOrForeign_IsNull(string? json)
    {
        Assert.Null(GroundingSpanCodec.Deserialize(json));
    }

    [Fact]
    public void Decode_UnknownSpanCodes_AreSkipped()
    {
        var decoded = GroundingSpanCodec.Decode(JsonNode.Parse("""{"v":1,"textSha":"abc","spans":[{"s":0,"l":2,"k":"color","st":"g"},{"s":3,"l":2,"k":"number","st":"g","ev":"ev_1"}]}"""));

        Assert.Equal([new GroundingSpan(3, 2, GroundingValueKind.Number, GroundingStatus.Grounded, "ev_1")], decoded!.Spans);
    }
}
