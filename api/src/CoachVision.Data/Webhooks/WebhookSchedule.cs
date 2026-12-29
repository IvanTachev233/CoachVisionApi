namespace CoachVision.Data.Webhooks;

/// <summary>When a delivery is tried. The contract sets only the 24 hours.</summary>
public static class WebhookSchedule
{
    /// <summary>The wait after the first failed try; it doubles after each further one.</summary>
    public static readonly TimeSpan FirstWait = TimeSpan.FromMinutes(5);

    public static readonly TimeSpan LongestWait = TimeSpan.FromHours(3);

    /// <summary>How long after its event a try may still start.</summary>
    public static readonly TimeSpan GiveUpAfter = TimeSpan.FromHours(24);

    /// <summary>
    /// How long a claimed event is left to whoever claimed it. It has to outlast one try (10 seconds,
    /// <c>WebhookSender.AttemptTimeout</c>) and the two short transactions around it.
    /// </summary>
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    /// <summary>The wait after the given number of tries.</summary>
    public static TimeSpan WaitAfter(int attempts)
    {
        // Compared as numbers: far out, the doubled wait is more than a TimeSpan holds.
        var minutes = FirstWait.TotalMinutes * Math.Pow(2, attempts - 1);
        return TimeSpan.FromMinutes(Math.Min(minutes, LongestWait.TotalMinutes));
    }
}
