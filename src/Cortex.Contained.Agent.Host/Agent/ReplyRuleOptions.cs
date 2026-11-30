namespace Cortex.Contained.Agent.Host.Agent;

/// <summary>Reply rule settings, bound from <c>Agent:ReplyRule</c> (spec C2).</summary>
public sealed class ReplyRuleOptions
{
    /// <summary>Configuration section.</summary>
    public const string SectionName = "Agent:ReplyRule";

    /// <summary>Directed turns carry a reply obligation (a <c>reply_outcome</c> is recorded).</summary>
    public bool Enabled { get; set; } = true;
}
