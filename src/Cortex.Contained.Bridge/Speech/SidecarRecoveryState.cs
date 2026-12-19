namespace Cortex.Contained.Bridge.Speech;

/// <summary>
/// Per-sidecar watchdog bookkeeping: fault streaks, restart history, cooldown with
/// exponential backoff and the hourly restart cap. All access is under one lock.
/// </summary>
internal sealed class SidecarRecoveryState
{
    private readonly object sync = new();
    private readonly Queue<DateTimeOffset> attempts = new();
    private int consecutiveFaults;
    private int consecutiveTimeouts;
    private int backoffLevel; // restarts since the last real success
    private DateTimeOffset? lastAttempt;
    private int recovering;

    public int ConsecutiveFaults
    {
        get
        {
            lock (this.sync)
            {
                return this.consecutiveFaults;
            }
        }
    }

    /// <summary>Counts a fault; true when the streak now warrants a restart.</summary>
    public bool RecordFault(bool isTimeout)
    {
        lock (this.sync)
        {
            this.consecutiveFaults++;
            this.consecutiveTimeouts = isTimeout ? this.consecutiveTimeouts + 1 : 0;
            return this.ThresholdMetLocked();
        }
    }

    /// <summary>A real success: clears the streak and the backoff.</summary>
    public void RecordSuccess()
    {
        lock (this.sync)
        {
            this.ClearStreakLocked();
            this.backoffLevel = 0;
        }
    }

    public bool ThresholdMet
    {
        get
        {
            lock (this.sync)
            {
                return this.ThresholdMetLocked();
            }
        }
    }

    public void ClearStreak()
    {
        lock (this.sync)
        {
            this.ClearStreakLocked();
        }
    }

    public bool TryBeginRecovery() => Interlocked.CompareExchange(ref this.recovering, 1, 0) == 0;

    public void EndRecovery() => Volatile.Write(ref this.recovering, 0);

    /// <summary>Why a restart is not allowed right now, or null when it is.</summary>
    public string? SuppressionReason(DateTimeOffset now)
    {
        lock (this.sync)
        {
            while (this.attempts.Count > 0 && now - this.attempts.Peek() >= SpeechSidecarFaultRecovery.RestartWindow)
            {
                this.attempts.Dequeue();
            }

            if (this.lastAttempt is { } last && now - last < this.CooldownLocked())
            {
                return $"cooldown ({(int)(now - last).TotalSeconds}s since last restart, {this.CooldownLocked().TotalMinutes:0}m required)";
            }

            return this.attempts.Count >= SpeechSidecarFaultRecovery.MaxRestartsPerWindow
                ? $"restart cap ({this.attempts.Count} in the last hour)"
                : null;
        }
    }

    /// <summary>Books a restart attempt and clears the streak (the new process starts clean).</summary>
    public void RecordAttempt(DateTimeOffset now)
    {
        lock (this.sync)
        {
            this.attempts.Enqueue(now);
            this.lastAttempt = now;
            this.backoffLevel++;
            this.ClearStreakLocked();
        }
    }

    private bool ThresholdMetLocked()
        => this.consecutiveFaults >= SpeechSidecarFaultRecovery.FaultThreshold
            || this.consecutiveTimeouts >= SpeechSidecarFaultRecovery.TimeoutThreshold;

    private void ClearStreakLocked()
    {
        this.consecutiveFaults = 0;
        this.consecutiveTimeouts = 0;
    }

    private TimeSpan CooldownLocked()
    {
        var factor = Math.Pow(2, Math.Max(0, this.backoffLevel - 1));
        var cooldown = TimeSpan.FromTicks((long)Math.Min(
            SpeechSidecarFaultRecovery.RestartCooldown.Ticks * factor,
            SpeechSidecarFaultRecovery.MaxCooldown.Ticks));
        return cooldown;
    }
}
