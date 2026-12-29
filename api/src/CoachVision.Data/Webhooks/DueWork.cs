using CoachVision.Data.Jobs;
using Microsoft.EntityFrameworkCore;

namespace CoachVision.Data.Webhooks;

/// <summary>
/// The timer's look across tenants: calls <c>tenants_with_due_work</c> (see the AddWebhooks
/// migration), which passes row security to return tenant ids and nothing else. The work itself is
/// then done in each tenant's own scope.
/// </summary>
public static class DueWork
{
    /// <summary>The tenants with an overdue upload, a stalled job or an event to send.</summary>
    public static async Task<IReadOnlyList<Guid>> TenantsAsync(VisionDbContext db, DateTime nowUtc, CancellationToken cancellationToken)
    {
        var (overdueSince, stalledSince) = (nowUtc - JobStore.UploadGrace, nowUtc - JobStore.StalledAfter);
        return await db.Database
            .SqlQuery<Guid>($"SELECT tenant_id FROM tenants_with_due_work({nowUtc}, {overdueSince}, {stalledSince})")
            .ToListAsync(cancellationToken);
    }
}
