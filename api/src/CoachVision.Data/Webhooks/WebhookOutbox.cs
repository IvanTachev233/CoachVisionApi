using System.Text.Json;
using System.Text.Json.Serialization;
using CoachVision.Data.Entities;
using CoachVision.Data.Jobs;
using Microsoft.EntityFrameworkCore;

namespace CoachVision.Data.Webhooks;

/// <summary>
/// The events waiting to be sent. Every method runs in the caller's transaction, under the tenant's
/// own scope (<c>Tenancy.TenantScope</c>).
/// </summary>
public static class WebhookOutbox
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>
    /// Writes the event of a job that just ended, unless its tenant has no webhook. Only
    /// <see cref="JobStore"/> calls this, for a job its own update changed.
    /// </summary>
    internal static async Task AddAsync(VisionDbContext db, string jobId, DateTime nowUtc, CancellationToken cancellationToken)
    {
        var job = await db.Jobs.AsNoTracking()
            .Where(j => j.Id == jobId)
            .Select(j => new { j.TenantId, j.Status, j.SubjectId, j.ClientReference, j.CompletedAtUtc })
            .SingleAsync(cancellationToken);
        // Locked, so that a removal waits for this event and gives it up too (WebhookService.RemoveAsync).
        var endpoint = await db.WebhookEndpoints
            .FromSql($"SELECT * FROM webhook_endpoints WHERE tenant_id = {job.TenantId} FOR KEY SHARE")
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        if (endpoint.Count == 0)
        {
            return;
        }

        var (id, type) = (JobIds.NewEvent(new DateTimeOffset(nowUtc)), "job." + job.Status);
        db.WebhookDeliveries.Add(new WebhookDelivery
        {
            Id = id,
            TenantId = job.TenantId,
            JobId = jobId,
            Type = type,
            // The contract's JobEvent. `reanalysis` is absent for a first analysis.
            Body = JsonSerializer.Serialize(
                new { id, type, createdAt = job.CompletedAtUtc, data = new { jobId, job.Status, job.SubjectId, job.ClientReference } },
                Json),
            CreatedAtUtc = nowUtc,
            NextAttemptAtUtc = nowUtc,
        });
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Takes the tenant's event that has been due longest (or the given job's), for one try; null
    /// when there is none. Once the caller commits, nobody else gets it until the lease ends, so a
    /// sender that dies leaves it to be sent again. An event too old for another try comes back
    /// given up, not to be sent.
    /// </summary>
    public static async Task<WebhookDelivery?> ClaimAsync(VisionDbContext db, Guid tenantId, string? jobId, DateTime nowUtc, CancellationToken cancellationToken)
    {
        // A list, because EF would wrap the query for a single row, lock and all.
        var due = await db.WebhookDeliveries
            .FromSql($"""
                SELECT d.* FROM webhook_deliveries d
                WHERE d.tenant_id = {tenantId}
                    AND d.delivered_at IS NULL AND d.gave_up_at IS NULL AND d.next_attempt_at <= {nowUtc}
                    AND ({jobId}::text IS NULL OR d.job_id = {jobId})
                    AND EXISTS (SELECT 1 FROM webhook_endpoints e WHERE e.tenant_id = d.tenant_id)
                ORDER BY d.next_attempt_at, d.id
                LIMIT 1
                FOR UPDATE OF d SKIP LOCKED
                """)
            .ToListAsync(cancellationToken);
        if (due is not [var delivery])
        {
            return null;
        }

        if (nowUtc > delivery.CreatedAtUtc + WebhookSchedule.GiveUpAfter)
        {
            delivery.GaveUpAtUtc = nowUtc;
        }
        else
        {
            delivery.Attempts++;
            delivery.NextAttemptAtUtc = nowUtc + WebhookSchedule.Lease;
        }

        await db.SaveChangesAsync(cancellationToken);
        return delivery;
    }

    /// <summary>The claimed event was delivered. True whatever happened to its row in the meantime.</summary>
    public static Task RecordDeliveredAsync(VisionDbContext db, WebhookDelivery claimed, int status, DateTime nowUtc, CancellationToken cancellationToken) =>
        db.WebhookDeliveries
            .Where(d => d.Id == claimed.Id && d.DeliveredAtUtc == null)
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(d => d.DeliveredAtUtc, nowUtc)
                    .SetProperty(d => d.GaveUpAtUtc, (DateTime?)null)
                    .SetProperty(d => d.LastStatus, status)
                    .SetProperty(d => d.LastError, (string?)null),
                cancellationToken);

    /// <summary>
    /// The claimed event wasn't delivered: plans the next try, or gives up when that would come too
    /// late (true). Changes nothing if the event was claimed again, delivered or given up meanwhile.
    /// </summary>
    public static async Task<bool> RecordFailedAsync(VisionDbContext db, WebhookDelivery claimed, int? status, string? error, DateTime nowUtc, CancellationToken cancellationToken)
    {
        var next = nowUtc + WebhookSchedule.WaitAfter(claimed.Attempts);
        DateTime? gaveUpAt = next > claimed.CreatedAtUtc + WebhookSchedule.GiveUpAfter ? nowUtc : null;
        var changed = await db.WebhookDeliveries
            .Where(d => d.Id == claimed.Id && d.Attempts == claimed.Attempts && d.DeliveredAtUtc == null && d.GaveUpAtUtc == null)
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(d => d.NextAttemptAtUtc, next)
                    .SetProperty(d => d.GaveUpAtUtc, gaveUpAt)
                    .SetProperty(d => d.LastStatus, status)
                    .SetProperty(d => d.LastError, error),
                cancellationToken);
        return changed == 1 && gaveUpAt is not null;
    }
}
