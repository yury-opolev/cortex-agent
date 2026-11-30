namespace Cortex.Contained.Agent.Host.Agent.Context;

/// <summary>One rendered section of the snapshot.</summary>
/// <param name="Name">Projection name, rendered as the section label.</param>
/// <param name="Body">Whole lines; may end with <c>(+N more)</c>.</param>
/// <param name="OmittedItems">Lines that did not fit.</param>
public sealed record StateSection(string Name, string Body, int OmittedItems);

/// <summary>The sections of one build, in render order.</summary>
/// <param name="AsOf">The instant described (rendered as <c>as_of</c>).</param>
/// <param name="Sections">Sections in ascending projection order.</param>
/// <param name="OmittedSections">Whole sections dropped to respect <c>MaxChars</c>.</param>
/// <param name="FailedProjections">Projections that threw and were left out.</param>
public sealed record StateSnapshot(DateTimeOffset AsOf, IReadOnlyList<StateSection> Sections, int OmittedSections, int FailedProjections);
