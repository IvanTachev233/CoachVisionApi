using System.Security.Cryptography;
using System.Text.Json;
using CoachVision.Api.Jobs;
using CoachVision.Api.Media;
using CoachVision.Api.Security;
using CoachVision.Data;
using CoachVision.Data.Entities;
using CoachVision.Data.Jobs;
using CoachVision.Data.Security;
using CoachVision.Data.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace CoachVision.Api.Endpoints;

/// <summary>`POST /v1/jobs` and `GET /v1/jobs/{jobId}` (contract: `createJob`, `getJob`).</summary>
public sealed class JobsEndpoint(VisionDbContext db, IMediaStore media, TimeProvider time, ILogger<JobsEndpoint> logger)
{
    /// <summary>How long a single upload's URL works. It has to be started by then.</summary>
    private static readonly TimeSpan SingleUploadLifetime = TimeSpan.FromMinutes(15);

    /// <summary>How long a resumable session is offered; Cloud Storage keeps one longer than this.</summary>
    private static readonly TimeSpan ResumableUploadLifetime = TimeSpan.FromHours(24);

    private static readonly TimeSpan IdempotencyKeyLifetime = TimeSpan.FromHours(24);

    public static void Map(IEndpointRouteBuilder v1)
    {
        v1.MapPost("/jobs", (HttpContext context, JobsEndpoint endpoint, CancellationToken cancellationToken) => endpoint.CreateAsync(context, cancellationToken));
        v1.MapGet("/jobs/{jobId}", (HttpContext context, JobsEndpoint endpoint, string jobId, CancellationToken cancellationToken) => endpoint.GetAsync(context, jobId, cancellationToken));
    }

    /// <summary>
    /// In three steps, so that no transaction is open during a call to Google: find or insert the
    /// job, get its upload URL, record the URL's expiry (and the session) on the job.
    /// </summary>
    private async Task<IResult> CreateAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var key = context.Request.Headers["Idempotency-Key"] is { Count: > 0 } values ? values.ToString() : null;
        if (key is not null && !VisionIdentifier.IsValid(key, minLength: 8))
        {
            await VisionProblem.WriteInvalidRequestAsync(context, "Idempotency-Key: must be 8 to 128 letters, digits, \".\", \"_\", \":\" or \"-\".", cancellationToken);
            return Results.Empty;
        }

        var (request, errors, error) = await CreateJobRequest.ReadAsync(context.Request, cancellationToken);
        if (request is null)
        {
            await (errors.Count > 0
                ? VisionProblem.WriteInvalidFieldsAsync(context, errors, cancellationToken)
                : VisionProblem.WriteInvalidRequestAsync(context, error, cancellationToken));
            return Results.Empty;
        }

        if (request.ContentType is not ("video/mp4" or "video/quicktime"))
        {
            await VisionProblem.WriteUnsupportedVideoAsync(context, cancellationToken);
            return Results.Empty;
        }

        var tenantId = TenantId(context);
        var job = await FindOrInsertAsync(context, tenantId, key, request, cancellationToken);
        if (job is null)
        {
            return Results.Empty;
        }

        object? upload = null;
        if (job.Status == "awaiting_upload")
        {
            try
            {
                (job, upload) = await IssueUploadAsync(tenantId, job, cancellationToken);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogError(exception, "No upload URL could be made for job {JobId}.", job.Id);
                if (key is null)
                {
                    // Nobody knows this job's id. With a key, a retry finds the job and tries again.
                    await using var transaction = await db.BeginTenantScopeAsync(tenantId, cancellationToken);
                    await db.Jobs.Where(j => j.Id == job.Id).ExecuteDeleteAsync(cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                }

                await VisionProblem.WriteServiceUnavailableAsync(context, cancellationToken);
                return Results.Empty;
            }
        }

        if (upload is null)
        {
            // A repeated request whose job no longer waits for a video: the job as it is now.
            return await ReadAsync(context, tenantId, job.Id, cancellationToken);
        }

        context.Response.Headers.Location = $"/v1/jobs/{job.Id}";
        var response = await JobResponse.CreateAsync(job, results: null, media, Now(), cancellationToken);
        return (response with { Upload = upload }).ToResult(StatusCodes.Status201Created);
    }

    private Task<IResult> GetAsync(HttpContext context, string jobId, CancellationToken cancellationToken) =>
        ReadAsync(context, TenantId(context), jobId, cancellationToken);

    /// <summary>The job for this request, new or from an earlier one with its key; null once refused.</summary>
    private async Task<Job?> FindOrInsertAsync(HttpContext context, Guid tenantId, string? key, CreateJobRequest request, CancellationToken cancellationToken)
    {
        var now = Now().UtcDateTime;
        var hash = request.Hash();

        await using var transaction = await db.BeginTenantScopeAsync(tenantId, cancellationToken);
        await JobStore.LockCreationAsync(db, tenantId, cancellationToken);
        await JobStore.ExpireOverdueUploadsAsync(db, now, cancellationToken);
        await JobStore.FailStalledAsync(db, now, cancellationToken);

        if (key is not null)
        {
            // Forgotten after 24 hours, which frees the key for a new job.
            var forgottenSince = now - IdempotencyKeyLifetime;
            await db.Jobs
                .Where(j => j.IdempotencyKey == key && j.CreatedAtUtc <= forgottenSince)
                .ExecuteUpdateAsync(set => set.SetProperty(j => j.IdempotencyKey, (string?)null), cancellationToken);

            var earlier = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.IdempotencyKey == key, cancellationToken);
            if (earlier is not null)
            {
                await transaction.CommitAsync(cancellationToken);
                if (CryptographicOperations.FixedTimeEquals(earlier.RequestHash, hash))
                {
                    return earlier;
                }

                await VisionProblem.WriteIdempotencyConflictAsync(context, cancellationToken);
                return null;
            }
        }

        var admission = await JobAdmission.CheckAsync(db, tenantId, request.SizeBytes, cancellationToken);
        if (admission.Outcome != JobAdmissionOutcome.Admitted)
        {
            await transaction.CommitAsync(cancellationToken);
            await (admission.Outcome == JobAdmissionOutcome.ClipTooLarge
                ? VisionProblem.WriteVideoTooLargeAsync(context, admission.LimitBytes!.Value, cancellationToken)
                : VisionProblem.WriteRateLimitedAsync(context, admission.RetryAfterSeconds!.Value, cancellationToken: cancellationToken));
            return null;
        }

        var job = new Job
        {
            Id = JobIds.New(time.GetUtcNow()),
            TenantId = tenantId,
            Status = "awaiting_upload",
            SchemaVersion = "1.0",
            Lift = request.Lift,
            Features = request.Features,
            SubjectId = request.SubjectId,
            TrainingAllowed = request.TrainingAllowed,
            ClientReference = request.ClientReference,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            EquipmentJson = request.PlateDiameterMm is { } diameter ? JsonSerializer.Serialize(new { plateDiameterMm = diameter }) : null,
            UploadContentType = request.ContentType,
            UploadSizeBytes = request.SizeBytes,
            UploadMode = request.UploadMode,
            // Also for a session until it exists, so that a request that dies here doesn't hold
            // one of the tenant's places for a day.
            UploadExpiresAtUtc = now + SingleUploadLifetime,
            IdempotencyKey = key,
            RequestHash = hash,
        };
        db.Jobs.Add(job);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return job;
    }

    /// <summary>The job and its upload, or no upload when the video arrived in the meantime.</summary>
    private async Task<(Job Job, object? Upload)> IssueUploadAsync(Guid tenantId, Job job, CancellationToken cancellationToken)
    {
        if (job.UploadSessionUrl is { } session)
        {
            return (job, new ResumableUpload(session, job.UploadExpiresAtUtc!.Value));
        }

        var name = MediaObjects.Original(job);
        var resumable = job.UploadMode == "resumable";
        var expiresAt = Now() + (resumable ? ResumableUploadLifetime : SingleUploadLifetime);
        SignedUpload? signed = null;
        string? newSession = null;
        if (resumable)
        {
            newSession = await media.StartUploadSessionAsync(name, job.UploadContentType!, job.UploadSizeBytes!.Value, cancellationToken);
        }
        else
        {
            signed = await media.SignUploadAsync(name, job.UploadContentType!, job.UploadSizeBytes!.Value, expiresAt, cancellationToken);
        }

        await using var transaction = await db.BeginTenantScopeAsync(tenantId, cancellationToken);
        var recorded = await JobStore.SetUploadAsync(db, job.Id, newSession, expiresAt.UtcDateTime, cancellationToken);
        var current = recorded ? job : await JobStore.FindAsync(db, job.Id, cancellationToken) ?? job;
        await transaction.CommitAsync(cancellationToken);

        if (recorded)
        {
            return (job, resumable ? new ResumableUpload(newSession!, expiresAt.UtcDateTime) : new SingleUpload(signed!.Url, signed.Headers, expiresAt.UtcDateTime));
        }

        // A simultaneous retry was first: both answer with its session, and this one is never used.
        return current is { Status: "awaiting_upload", UploadSessionUrl: { } first }
            ? (current, new ResumableUpload(first, current.UploadExpiresAtUtc!.Value))
            : (current, null);
    }

    private async Task<IResult> ReadAsync(HttpContext context, Guid tenantId, string jobId, CancellationToken cancellationToken)
    {
        var now = Now();
        Job? job;
        System.Text.Json.Nodes.JsonObject? results = null;
        await using (var transaction = await db.BeginTenantScopeAsync(tenantId, cancellationToken))
        {
            await JobStore.ExpireOverdueUploadsAsync(db, now.UtcDateTime, cancellationToken);
            await JobStore.FailStalledAsync(db, now.UtcDateTime, cancellationToken);

            // Row security shows only the tenant's own jobs, so another tenant's job, an unknown
            // one and a malformed id are the same to this query, and to the client.
            job = await JobStore.FindAsync(db, jobId, cancellationToken);
            if (job is not null)
            {
                results = await JobResponse.LoadResultsAsync(db, job, cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }

        if (job is null)
        {
            await VisionProblem.WriteNotFoundAsync(context, cancellationToken);
            return Results.Empty;
        }

        try
        {
            return (await JobResponse.CreateAsync(job, results, media, now, cancellationToken)).ToResult(StatusCodes.Status200OK);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(exception, "No playback URL could be signed for job {JobId}.", job.Id);
            await VisionProblem.WriteServiceUnavailableAsync(context, cancellationToken);
            return Results.Empty;
        }
    }

    private static Guid TenantId(HttpContext context) => Guid.Parse(context.User.FindFirst(VisionClaimTypes.TenantId)!.Value);

    /// <summary>Whole seconds, which is what a signed URL's expiry is counted in.</summary>
    private DateTimeOffset Now() => DateTimeOffset.FromUnixTimeSeconds(time.GetUtcNow().ToUnixTimeSeconds());
}
