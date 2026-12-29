namespace CoachVision.Data.Entities;

/// <summary>
/// Where a tenant's webhooks go, and what signs them; at most one row per tenant.
///
/// The secrets are stored readable, unlike an API key: signing needs the secret itself, not a
/// hash of it. They protect events that carry only ids, and whoever can read this table can read
/// the results themselves. Never log one.
/// </summary>
public sealed class WebhookEndpoint
{
    public Guid TenantId { get; set; }

    public required string Url { get; set; }

    public required string Secret { get; set; }

    /// <summary>
    /// The secret that replaces <see cref="Secret"/>, while one is being replaced. Both sign until
    /// then, so the tenant can change over at any moment in between.
    /// </summary>
    public string? NextSecret { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    public DateTime UpdatedAtUtc { get; set; }
}
