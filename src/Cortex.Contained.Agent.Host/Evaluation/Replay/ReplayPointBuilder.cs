using System.Globalization;

namespace Cortex.Contained.Agent.Host.Evaluation.Replay;

/// <summary>Decision points: every owner message of a session, with the real reply, the next owner message and the recent context.</summary>
public static class ReplayPointBuilder
{
    /// <summary>Messages shown to the judges as the context the owner had.</summary>
    public const int RecentMessages = 12;

    public const int RecentMessageChars = 1500;

    /// <param name="conversation">The session's conversation including the history before it, oldest first.</param>
    public static IReadOnlyList<DecisionPoint> Build(ReplaySession session, IReadOnlyList<ReplayMessage> conversation, TimeSpan pause, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(conversation);
        var points = new List<DecisionPoint>();
        for (var i = 0; i < conversation.Count; i++)
        {
            var message = conversation[i];
            if (!message.IsOwner || message.Timestamp < session.From || message.Timestamp > session.To)
            {
                continue;
            }

            var previous = i > 0 ? conversation[i - 1] : null;
            var next = conversation.Skip(i + 1).FirstOrDefault(m => m.IsOwner);
            var replies = conversation.Skip(i + 1).TakeWhile(m => m.Role == "assistant").Select(m => m.Content).ToList();
            points.Add(new DecisionPoint(
                Id: string.Empty,
                session.Id,
                session.Type,
                session.ConversationId,
                session.ChannelId,
                message.Id,
                message.Timestamp,
                AfterPause: previous is null || message.Timestamp - previous.Timestamp >= pause,
                message.Content,
                next?.Content,
                replies.Count == 0 ? null : string.Join("\n\n", replies),
                Recent(conversation, i, zone)));
        }

        return points;
    }

    /// <summary>Time-ordered points with ids <c>p0000…</c>; over <paramref name="max"/>, evenly spaced ones are kept.</summary>
    public static IReadOnlyList<DecisionPoint> Number(IEnumerable<DecisionPoint> points, int max)
    {
        var ordered = points.OrderBy(p => p.At).ToList();
        if (ordered.Count > max)
        {
            ordered = [.. Enumerable.Range(0, max).Select(k => ordered[(int)((long)k * ordered.Count / max)])];
        }

        return [.. ordered.Select((p, k) => p with { Id = string.Create(CultureInfo.InvariantCulture, $"p{k:0000}") })];
    }

    internal static string Recent(IReadOnlyList<ReplayMessage> conversation, int index, TimeZoneInfo zone) =>
        string.Join("\n", conversation.Take(index).TakeLast(RecentMessages).Select(m =>
            string.Create(CultureInfo.InvariantCulture, $"{TimeZoneInfo.ConvertTime(m.Timestamp, zone):yyyy-MM-dd HH:mm} {Who(m)}: {Cap(m.Content)}")));

    private static string Who(ReplayMessage message) => message.IsOwner ? "OWNER" : message.Role == "user" ? "OTHER" : "EMMA";

    private static string Cap(string text) => text.Length <= RecentMessageChars ? text : string.Concat(text.AsSpan(0, RecentMessageChars), " …");
}
