using CoachVision.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace CoachVision.Data.Jobs;

/// <summary>
/// What creating and reading a job needs from the database. Every method runs in the caller's
/// transaction, under the tenant's own scope (<c>Tenancy.TenantScope</c>).
/// </summary>
public static class JobStore
{
    /// <summary>
    /// How long after its upload URL expired a job still waits. An upload that finished in time
    /// reaches the worker through a queue, and one started in time may finish a little late;
    /// neither should find its job already failed.
    /// </summary>
    public static readonly TimeSpan UploadGrace = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Makes this tenant's other job creations wait until the transaction ends, so that a limit
    /// checked here still holds when the job is inserted, and two requests with one idempotency
    /// key can't both insert.
    /// </summary>
    public static Task LockCreationAsync(VisionDbContext db, Guid tenantId, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({"jobs:" + tenantId}, 0))", cancellationToken);

    /// <summary>
    /// Fails the tenant's jobs whose video never came. Done when a job is created or read rather
    /// than on a timer, so nothing has to run while nobody asks; it frees the place such a job
    /// holds in the tenant's concurrent-jobs limit.
    /// </summary>
    public static Task ExpireOverdueUploadsAsync(VisionDbContext db, DateTime nowUtc, CancellationToken cancellationToken)
    {
        var overdueSince = nowUtc - UploadGrace;
        return db.Jobs
            .Where(j => j.Status == "awaiting_upload" && j.UploadExpiresAtUtc < overdueSince)
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(j => j.Status, "failed")
                    .SetProperty(j => j.FailureJson, """{"reason":"upload_expired","retryable":true,"detail":"No video was uploaded before the upload URL expired."}""")
                    .SetProperty(j => j.UpdatedAtUtc, nowUtc)
                    .SetProperty(j => j.CompletedAtUtc, nowUtc)
                    .SetProperty(j => j.UploadSessionUrl, (string?)null),
                cancellationToken);
    }

    /// <summary>
    /// Records the upload just handed out. False when there is nothing to record it on: the video
    /// arrived meanwhile, or another request already gave this job its session.
    /// </summary>
    public static async Task<bool> SetUploadAsync(VisionDbContext db, string jobId, string? sessionUrl, DateTime expiresAtUtc, CancellationToken cancellationToken) =>
        await db.Jobs
            .Where(j => j.Id == jobId && j.Status == "awaiting_upload" && j.UploadSessionUrl == null)
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(j => j.UploadSessionUrl, sessionUrl)
                    .SetProperty(j => j.UploadExpiresAtUtc, expiresAtUtc),
                cancellationToken) == 1;

    public static Task<Job?> FindAsync(VisionDbContext db, string jobId, CancellationToken cancellationToken) =>
        db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == jobId, cancellationToken);
}
