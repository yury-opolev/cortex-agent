using System.Text.Json;
using Cortex.Contained.Agent.Host.Memory;

namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>The curator's proposed change (unvalidated: <see cref="ProposalValidator"/> decides).</summary>
/// <param name="Rationale">Why (one line, at most 300 characters).</param>
/// <param name="Ops">The proposed ops.</param>
public sealed record CuratedChange(string Rationale, IReadOnlyList<LineOp> Ops);

/// <summary>Curator output → rationale and line ops (unknown ops are kept so the validator records them as shape errors).</summary>
public static class CuratorParser
{
    /// <summary>Longest rationale.</summary>
    public const int MaxRationaleChars = 300;

    /// <summary>The change of <paramref name="content"/>; empty on malformed output.</summary>
    public static CuratedChange Parse(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        try
        {
            using var document = JsonDocument.Parse(MemoryConsolidationService.StripToJson(content));
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new CuratedChange(string.Empty, []);
            }

            var rationale = (Text(document.RootElement, "rationale") ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (rationale.Length > MaxRationaleChars)
            {
                rationale = rationale[..MaxRationaleChars];
            }

            var ops = new List<LineOp>();
            if (document.RootElement.TryGetProperty("ops", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in items.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object)
                    {
                        ops.Add(ToOp(item));
                    }
                }
            }

            return new CuratedChange(rationale, ops);
        }
        catch (JsonException)
        {
            return new CuratedChange(string.Empty, []);
        }
    }

    private static LineOp ToOp(JsonElement item)
    {
        var op = (Text(item, "op") ?? string.Empty).Trim().ToLowerInvariant();
        int? line = item.TryGetProperty("line", out var number) && number.ValueKind == JsonValueKind.Number && number.TryGetInt32(out var value) ? value : null;
        return op switch
        {
            LineOpKinds.Add => new LineOp(op) { AfterHeading = Text(item, "afterHeading"), NewText = Text(item, "text") },
            LineOpKinds.Replace => new LineOp(op) { Line = line, OldText = Text(item, "oldText"), NewText = Text(item, "newText") },
            LineOpKinds.Remove => new LineOp(op) { Line = line, OldText = Text(item, "oldText") },
            _ => new LineOp(op),
        };
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
