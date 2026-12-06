namespace Cortex.Contained.Agent.Host.Llm.Providers.Anthropic;

/// <summary>Cache control hint for Anthropic prompt caching.</summary>
internal sealed class AnthropicCacheControl
{
    public string Type { get; set; } = "ephemeral";

    /// <summary><c>1h</c> for the 1-hour cache; null (omitted on the wire) for the default 5 minutes.</summary>
    public string? Ttl { get; set; }  // snake_case → ttl

    /// <summary>A breakpoint with <paramref name="ttl"/> when it is the 1-hour value, else the default.</summary>
    public static AnthropicCacheControl For(string? ttl) => new()
    {
        Ttl = string.Equals(ttl, Cortex.Contained.Contracts.Llm.LlmCompletionRequest.OneHourCacheTtl, StringComparison.Ordinal)
            ? Cortex.Contained.Contracts.Llm.LlmCompletionRequest.OneHourCacheTtl
            : null,
    };
}
