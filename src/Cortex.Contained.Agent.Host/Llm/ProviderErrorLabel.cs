using System.Text.RegularExpressions;

namespace Cortex.Contained.Agent.Host.Llm;

/// <summary>Reduces a provider error message to a label that is safe to keep: the HTTP status, or a generic one.</summary>
internal static partial class ProviderErrorLabel
{
    /// <summary>"HTTP 529" when <paramref name="message"/> names an HTTP status, otherwise "transport error" (provider messages may carry body text, so the rest is dropped).</summary>
    public static string From(string? message) =>
        message is not null && HttpStatus().Match(message) is { Success: true } status ? "HTTP " + status.Groups[1].Value : "transport error";

    [GeneratedRegex(@"\bHTTP (\d{3})\b")]
    private static partial Regex HttpStatus();
}
