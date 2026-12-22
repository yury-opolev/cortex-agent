namespace Cortex.Contained.Bridge.Speech;

/// <summary>Where the compose runner gets the secret cortex-dialog authenticates with (DPAPI-held).</summary>
public sealed record DialogKeyProvider(Func<string> GetKey);
