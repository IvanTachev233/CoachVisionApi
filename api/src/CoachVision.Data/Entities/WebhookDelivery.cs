namespace CoachVision.Data.Entities;

/// <summary>
/// One webhook event and how far its delivery got. Written in the transaction that ends the job,
/// so there is an event for every job that ended and for no other.
/// </summary>
public sealed class WebhookDelivery
{
    /// <summary>The event's id, "evt_" and a ULID; the same on every try.</summary>
    public required string Id { get; set; }

    public Guid TenantId { get; set; }

    public required string JobId { get; set; }

    /// <summary>"job.completed" or "job.failed".</summary>
    public required string Type { get; set; }

    /// <summary>The body exactly as sent: text, not jsonb, so that every try sends the same bytes.</summary>
    public required string Body { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    /// <summary>Tries started, whether or not their result was recorded.</summary>
    public int Attempts { get; set; }

    public DateTime NextAttemptAtUtc { get; set; }

    public DateTime? DeliveredAtUtc { get; set; }

    public DateTime? GaveUpAtUtc { get; set; }

    /// <summary>The HTTP status the last try got, if it got one.</summary>
    public int? LastStatus { get; set; }

    /// <summary>
    /// "timeout" or "connection" when the last try got no status; "removed" when the event was given
    /// up because the tenant's webhook was.
    /// </summary>
    public string? LastError { get; set; }
}
