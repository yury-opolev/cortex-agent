namespace Cortex.Contained.Agent.Host.Agent;

/// <summary>
/// Lightweight record capturing a single message for the extraction buffer.
/// Completely separate from <see cref="Cortex.Contained.Contracts.Llm.LlmMessage"/>
/// to avoid leaking internal metadata to LLM APIs.
/// </summary>
public sealed record ExtractionEntry
{
    /// <summary>Message role: "user" or "assistant".</summary>
    public required string Role { get; init; }

    /// <summary>Text content of the message.</summary>
    public required string Content { get; init; }

    /// <summary>When the message was created.</summary>
    public required DateTimeOffset Timestamp { get; init; }

    /// <summary>
    /// Where the message is stored (<c>msg:&lt;rowId&gt;</c>), or null when it was not persisted. Becomes
    /// the source of the memories extracted from it.
    /// </summary>
    public string? SourceRef { get; init; }
}
