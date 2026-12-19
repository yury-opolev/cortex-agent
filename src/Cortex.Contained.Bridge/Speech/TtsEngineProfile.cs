namespace Cortex.Contained.Bridge.Speech;

/// <summary>
/// The uni-voices engines this deployment serves, read from the same
/// <c>UNIVOICES_ENGINES</c> variable the sidecar uses. Unset or blank is the
/// supported English + Russian profile; Danish needs an explicit opt-in.
/// </summary>
internal sealed class TtsEngineProfile
{
    public const string EnvironmentVariable = "UNIVOICES_ENGINES";

    private static readonly string[] DefaultEngines = ["kokoro", "silero-v5-russian"];

    private readonly HashSet<string> engines;

    private TtsEngineProfile(IEnumerable<string> engines) =>
        this.engines = new HashSet<string>(engines, StringComparer.OrdinalIgnoreCase);

    public static TtsEngineProfile Default { get; } = new(DefaultEngines);

    public static TtsEngineProfile Parse(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? Default
            : new(value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));

    public static TtsEngineProfile FromEnvironment() =>
        Parse(Environment.GetEnvironmentVariable(EnvironmentVariable));

    public bool Contains(string engine) => this.engines.Contains(engine);
}
