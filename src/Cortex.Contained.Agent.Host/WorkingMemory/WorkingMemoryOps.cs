using System.Text.Json;
using Cortex.Contained.Agent.Host.Memory;

namespace Cortex.Contained.Agent.Host.WorkingMemory;

/// <summary>An edit operation on one thread.</summary>
public enum WorkingMemoryOpKind
{
    /// <summary>Rewrite a thread's state (needs id, state, refs).</summary>
    Update,

    /// <summary>Start a thread (needs title, state, refs).</summary>
    Add,

    /// <summary>Remove a finished or irrelevant thread (needs id).</summary>
    Drop,

    /// <summary>Rename a thread (needs id, title).</summary>
    Retitle,
}

/// <summary>One parsed op; fields the op kind does not use are ignored.</summary>
/// <param name="Kind">The op.</param>
/// <param name="Id">Target thread id (update, drop, retitle).</param>
/// <param name="Title">New title (add, retitle).</param>
/// <param name="State">New state (update, add).</param>
/// <param name="Refs">Cited exchange refs (update, add).</param>
public sealed record WorkingMemoryOp(WorkingMemoryOpKind Kind, string? Id, string? Title, string? State, IReadOnlyList<string> Refs);

/// <summary>The parsed reflector output.</summary>
/// <param name="Ops">Ops in output order.</param>
/// <param name="Order">Optional relevance order (thread ids), or null.</param>
/// <param name="UnknownOps">Entries that were not an object with a known <c>op</c>.</param>
public sealed record WorkingMemoryEdit(IReadOnlyList<WorkingMemoryOp> Ops, IReadOnlyList<string>? Order, int UnknownOps);

/// <summary>Parses the <c>{"ops":[…],"order":[…]}</c> contract (fences and surrounding prose tolerated).</summary>
public static class WorkingMemoryOpParser
{
    /// <summary>The edit, or null when the output is not a JSON object with an <c>ops</c> array.</summary>
    public static WorkingMemoryEdit? Parse(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(MemoryConsolidationService.StripToJson(content));
        }
        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("ops", out var ops)
                || ops.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var parsed = new List<WorkingMemoryOp>();
            var unknown = 0;
            foreach (var element in ops.EnumerateArray())
            {
                var kind = element.ValueKind == JsonValueKind.Object ? KindOf(ReadText(element, "op")) : null;
                if (kind is null)
                {
                    unknown++;
                    continue;
                }

                parsed.Add(new WorkingMemoryOp(kind.Value, ReadText(element, "id"), ReadText(element, "title"), ReadText(element, "state"), ReadTexts(element, "refs") ?? []));
            }

            return new WorkingMemoryEdit(parsed, ReadTexts(root, "order"), unknown);
        }
    }

    private static WorkingMemoryOpKind? KindOf(string? op) =>
        string.Equals(op, "update", StringComparison.OrdinalIgnoreCase) ? WorkingMemoryOpKind.Update
        : string.Equals(op, "add", StringComparison.OrdinalIgnoreCase) ? WorkingMemoryOpKind.Add
        : string.Equals(op, "drop", StringComparison.OrdinalIgnoreCase) ? WorkingMemoryOpKind.Drop
        : string.Equals(op, "retitle", StringComparison.OrdinalIgnoreCase) ? WorkingMemoryOpKind.Retitle
        : null;

    private static string? ReadText(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static List<string>? ReadTexts(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        return [.. value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!)];
    }
}
