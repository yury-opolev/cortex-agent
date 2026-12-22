namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>
/// The words of a turn that was spoken over while it was still waiting to be dispatched (held behind a discarded
/// generation): the sidecar ended that turn, so they go with the next one, or on their own when none comes.
/// </summary>
internal sealed class CarriedWords
{
    private readonly Lock gate = new();
    private DecidedTurn? waiting;
    private DecidedTurn? carried;

    /// <summary>The turn is held back.</summary>
    public void Wait(DecidedTurn turn)
    {
        lock (this.gate)
        {
            this.waiting = turn;
        }
    }

    /// <summary>The user spoke over turn <paramref name="turnId"/>: if it still waits, its words are carried.</summary>
    public void SpokenOver(string turnId)
    {
        lock (this.gate)
        {
            if (this.waiting?.Turn.TurnId == turnId)
            {
                this.carried = this.waiting;
                this.waiting = null;
            }
        }
    }

    /// <summary><paramref name="next"/> with the carried words and audio in front of its own.</summary>
    public DecidedTurn Merge(DecidedTurn next)
    {
        lock (this.gate)
        {
            // A released held turn must keep its words; the carried ones then go on their own.
            if (this.carried is not { } earlier || next.Held is not null)
            {
                return next;
            }

            this.carried = null;
            return next with
            {
                Turn = next.Turn with { Text = $"{earlier.Turn.Text} {next.Turn.Text}" },
                Pcm = [.. earlier.Pcm, .. next.Pcm],
                Gate = null,
            };
        }
    }

    /// <summary>The wait of turn <paramref name="turnId"/> ended: true when its words are carried and no later turn took them.</summary>
    public bool TryTake(string turnId)
    {
        lock (this.gate)
        {
            if (this.waiting?.Turn.TurnId == turnId)
            {
                this.waiting = null;
            }

            if (this.carried?.Turn.TurnId != turnId)
            {
                return false;
            }

            this.carried = null;
            return true;
        }
    }
}
