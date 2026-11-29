using System.Text.Json;
using System.Text.Json.Nodes;

namespace Cortex.Contained.Agent.Host.Events.Grounding;

/// <summary>
/// The <c>delivery_attempted.grounding</c> payload (spec §5): version, text hash, counts and spans of offsets, kinds,
/// statuses and evidence ids — numbers, enums and ids only.
/// </summary>
public static class GroundingSpanCodec
{
    /// <summary>Payload version.</summary>
    public const int Version = 1;

    /// <summary>The payload of <paramref name="result"/>.</summary>
    public static JsonObject Encode(GroundingResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var spans = new JsonArray();
        foreach (var span in result.Spans)
        {
            var node = new JsonObject { ["s"] = span.Start, ["l"] = span.Length, ["k"] = KindCode(span.Kind), ["st"] = StatusCode(span.Status) };
            if (span.EvidenceId is not null)
            {
                node["ev"] = span.EvidenceId;
            }

            spans.Add(node);
        }

        return new JsonObject
        {
            ["v"] = Version,
            ["textSha"] = result.TextSha,
            ["partial"] = result.Partial,
            ["counts"] = new JsonObject
            {
                ["grounded"] = result.Grounded,
                ["owner"] = result.Owner,
                ["ungrounded"] = result.Ungrounded,
                ["unchecked"] = result.Unchecked,
                ["omitted"] = result.Omitted,
            },
            ["spans"] = spans,
        };
    }

    /// <summary>Compact JSON of <paramref name="result"/>, or null.</summary>
    public static string? Serialize(GroundingResult? result) => result is null ? null : Encode(result).ToJsonString();

    /// <summary>The payload object stored in <paramref name="json"/>, or null when absent or malformed.</summary>
    public static JsonObject? Parse(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The result stored in <paramref name="json"/>, or null.</summary>
    public static GroundingResult? Deserialize(string? json) => Decode(Parse(json));

    /// <summary>The result of a payload, or null when absent, malformed or of another version.</summary>
    public static GroundingResult? Decode(JsonNode? node)
    {
        if (node is not JsonObject payload || Int(payload["v"]) != Version || Str(payload["textSha"]) is not { } textSha)
        {
            return null;
        }

        var spans = new List<GroundingSpan>();
        foreach (var item in payload["spans"] as JsonArray ?? [])
        {
            if (item is JsonObject span && KindOf(Str(span["k"])) is { } kind && StatusOf(Str(span["st"])) is { } status)
            {
                spans.Add(new GroundingSpan(Int(span["s"]), Int(span["l"]), kind, status, Str(span["ev"])));
            }
        }

        var counts = payload["counts"] as JsonObject;
        return new GroundingResult
        {
            Spans = spans,
            TextSha = textSha,
            Partial = payload["partial"]?.GetValueKind() == JsonValueKind.True,
            Grounded = Int(counts?["grounded"]),
            Owner = Int(counts?["owner"]),
            Ungrounded = Int(counts?["ungrounded"]),
            Unchecked = Int(counts?["unchecked"]),
            Omitted = Int(counts?["omitted"]),
        };
    }

    /// <summary>Wire code of a kind.</summary>
    public static string KindCode(GroundingValueKind kind) => kind switch
    {
        GroundingValueKind.Duration => "duration",
        GroundingValueKind.ClockTime => "time",
        GroundingValueKind.CalendarDate => "date",
        GroundingValueKind.Quantity => "quantity",
        GroundingValueKind.Percent => "percent",
        GroundingValueKind.Number => "number",
        _ => "name",
    };

    /// <summary>Wire code of a status.</summary>
    public static string StatusCode(GroundingStatus status) => status switch
    {
        GroundingStatus.Grounded => "g",
        GroundingStatus.Owner => "o",
        GroundingStatus.Ungrounded => "u",
        _ => "x",
    };

    private static GroundingValueKind? KindOf(string? code) => code switch
    {
        "duration" => GroundingValueKind.Duration,
        "time" => GroundingValueKind.ClockTime,
        "date" => GroundingValueKind.CalendarDate,
        "quantity" => GroundingValueKind.Quantity,
        "percent" => GroundingValueKind.Percent,
        "number" => GroundingValueKind.Number,
        "name" => GroundingValueKind.Name,
        _ => null,
    };

    private static GroundingStatus? StatusOf(string? code) => code switch
    {
        "g" => GroundingStatus.Grounded,
        "o" => GroundingStatus.Owner,
        "u" => GroundingStatus.Ungrounded,
        "x" => GroundingStatus.Unchecked,
        _ => null,
    };

    private static int Int(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<int>(out var number) ? number : 0;

    private static string? Str(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
