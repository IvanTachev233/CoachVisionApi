using CoachVision.Data.Entities;
using CoachVision.Data.Webhooks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;

namespace CoachVision.Data.Jobs;

/// <summary>
/// What a job needs from the database. Every method runs in the caller's transaction, under the
/// tenant's own scope (<c>Tenancy.TenantScope</c>). A job ends (<c>completed</c> or <c>failed</c>)
/// only through a method here, which writes the job's webhook event in the same transaction.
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
    /// Fails the tenant's jobs whose video never came, and returns how many. Done when a job is
    /// created or read, which frees the place such a job holds in the tenant's concurrent-jobs
    /// limit, and by the timer, so that a tenant who doesn't ask is told as well.
    /// </summary>
    public static Task<int> ExpireOverdueUploadsAsync(VisionDbContext db, DateTime nowUtc, CancellationToken cancellationToken)
    {
        var overdueSince = nowUtc - UploadGrace;
        return FailAsync(
            db,
            db.Jobs.Where(j => j.Status == "awaiting_upload" && j.UploadExpiresAtUtc < overdueSince),
            JobFailure.UploadExpired,
            nowUtc,
            cancellationToken);
    }

    /// <summary>
    /// How long a job whose video arrived may go without any change. The queue has given up by then:
    /// 5 tries of up to 10 minutes each, up to 10 minutes apart. (draft, Ivan to confirm)
    /// </summary>
    public static readonly TimeSpan StalledAfter = TimeSpan.FromHours(3);

    /// <summary>
    /// Fails the tenant's jobs the worker has gone silent on. It reports a failure itself; this is
    /// for when it couldn't, because it was killed on its last try for one. Done when
    /// <see cref="ExpireOverdueUploadsAsync"/> is, and returns how many as well.
    /// </summary>
    public static Task<int> FailStalledAsync(VisionDbContext db, DateTime nowUtc, CancellationToken cancellationToken)
    {
        var stalledSince = nowUtc - StalledAfter;
        return FailAsync(
            db,
            db.Jobs.Where(j => (j.Status == "queued" || j.Status == "processing") && j.UpdatedAtUtc < stalledSince),
            JobFailure.ProcessingError,
            nowUtc,
            cancellationToken);
    }

    /// <summary>
    /// The upload is there: a waiting job is queued. Any other job stays as it is, so a message that
    /// comes again changes nothing.
    /// </summary>
    public static Task SetQueuedAsync(VisionDbContext db, string jobId, DateTime nowUtc, CancellationToken cancellationToken) =>
        db.Jobs
            .Where(j => j.Id == jobId && j.Status == "awaiting_upload")
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(j => j.Status, "queued")
                    .SetProperty(j => j.UpdatedAtUtc, nowUtc)
                    .SetProperty(j => j.UploadSessionUrl, (string?)null),
                cancellationToken);

    /// <summary>The video was read and is being worked on. Nothing changes for a job that is over.</summary>
    public static Task SetProcessingAsync(VisionDbContext db, string jobId, string videoInfoJson, DateTime nowUtc, CancellationToken cancellationToken) =>
        Unfinished(db, jobId)
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(j => j.Status, "processing")
                    .SetProperty(j => j.VideoInfoJson, videoInfoJson)
                    .SetProperty(j => j.UpdatedAtUtc, nowUtc),
                cancellationToken);

    /// <summary>
    /// Completes the job; false when it was over already, and then nothing changes. Of outcomes sent
    /// at the same time one gets true: the others wait here for its transaction. The caller adds the
    /// results and the usage in that transaction.
    /// </summary>
    public static Task<bool> SetCompletedAsync(VisionDbContext db, string jobId, string renditionJson, string? plateJson, DateTime nowUtc, CancellationToken cancellationToken) =>
        EndAsync(
            db,
            Unfinished(db, jobId),
            jobId,
            set => set
                .SetProperty(j => j.Status, "completed")
                .SetProperty(j => j.RenditionJson, renditionJson)
                .SetProperty(j => j.PlateJson, plateJson),
            nowUtc,
            cancellationToken);

    /// <summary>Fails the job, unless it is over already.</summary>
    public static Task SetFailedAsync(VisionDbContext db, string jobId, JobFailure failure, DateTime nowUtc, CancellationToken cancellationToken) =>
        FailAsync(db, Unfinished(db, jobId), failure, nowUtc, cancellationToken);

    /// <summary>The job, if its video arrived and it isn't over.</summary>
    private static IQueryable<Job> Unfinished(VisionDbContext db, string jobId) =>
        db.Jobs.Where(j => j.Id == jobId && (j.Status == "queued" || j.Status == "processing"));

    private static async Task<int> FailAsync(VisionDbContext db, IQueryable<Job> jobs, JobFailure failure, DateTime nowUtc, CancellationToken cancellationToken)
    {
        var json = failure.ToJson();
        var failed = 0;
        // In one order, so that two requests doing this at once can't each wait for the other.
        foreach (var jobId in await jobs.OrderBy(j => j.Id).Select(j => j.Id).ToListAsync(cancellationToken))
        {
            var ended = await EndAsync(
                db,
                jobs,
                jobId,
                set => set
                    .SetProperty(j => j.Status, "failed")
                    .SetProperty(j => j.FailureJson, json)
                    .SetProperty(j => j.UploadSessionUrl, (string?)null),
                nowUtc,
                cancellationToken);
            failed += ended ? 1 : 0;
        }

        return failed;
    }

    /// <summary>
    /// Ends the job if it is still one of <paramref name="jobs"/>, and writes its event; false, and
    /// no event, when it isn't. Of requests that end one job at the same time, the others wait here
    /// for the first one's transaction, look again and get false.
    /// </summary>
    private static async Task<bool> EndAsync(
        VisionDbContext db,
        IQueryable<Job> jobs,
        string jobId,
        Action<UpdateSettersBuilder<Job>> change,
        DateTime nowUtc,
        CancellationToken cancellationToken)
    {
        var changed = await jobs.Where(j => j.Id == jobId).ExecuteUpdateAsync(
            set =>
            {
                change(set);
                set.SetProperty(j => j.UpdatedAtUtc, nowUtc).SetProperty(j => j.CompletedAtUtc, nowUtc);
            },
            cancellationToken);
        if (changed != 1)
        {
            return false;
        }

        await WebhookOutbox.AddAsync(db, jobId, nowUtc, cancellationToken);
        return true;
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
