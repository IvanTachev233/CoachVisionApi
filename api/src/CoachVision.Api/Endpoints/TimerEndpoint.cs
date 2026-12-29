using CoachVision.Api.Security;
using CoachVision.Api.Webhooks;
using CoachVision.Data;
using CoachVision.Data.Jobs;
using CoachVision.Data.Tenancy;
using CoachVision.Data.Webhooks;

namespace CoachVision.Api.Endpoints;

/// <summary>
/// `POST /internal/timer/tick`, called by Cloud Scheduler (infra/modules/pipeline): ends the jobs
/// nobody asks about and sends the events that are due. What doesn't fit in one tick waits for the
/// next, and two at once are safe: a job ends once and an event is claimed by one sender.
/// </summary>
public sealed class TimerEndpoint(IServiceScopeFactory scopes, WebhookSender webhooks, TimeProvider time, ILogger<TimerEndpoint> logger)
{
    /// <summary>
    /// How long a tick starts new work. With one last try (10 seconds) it has to end before the
    /// scheduler's <c>attempt_deadline</c> (180 seconds), and that before Cloud Run's request
    /// timeout (300 seconds). (draft, Ivan to confirm)
    /// </summary>
    private static readonly TimeSpan WorkLimit = TimeSpan.FromMinutes(2);

    /// <summary>Tenants sent to at the same time.</summary>
    private const int ConcurrentTenants = 4;

    /// <summary>Tries per tenant and tick.</summary>
    private const int MaxTries = 100;

    /// <summary>Failures in a row after which a tenant's address counts as dead for this tick.</summary>
    private const int MaxFailuresInARow = 3;

    public static void Map(IEndpointRouteBuilder app) =>
        // Not counted by the rate limiter, as the worker's calls.
        app.MapPost("/internal/timer/tick", async (TimerEndpoint endpoint, CancellationToken cancellationToken) => Results.Json(await endpoint.TickAsync(cancellationToken)))
            .RequireAuthorization(ServiceAuthentication.TimerPolicyName)
            .DisableRateLimiting();

    private async Task<object> TickAsync(CancellationToken cancellationToken)
    {
        var until = time.GetUtcNow() + WorkLimit;
        var counts = new TickCounts();
        Guid[] tenants;
        await using (var scope = scopes.CreateAsyncScope())
        {
            tenants = [.. await DueWork.TenantsAsync(scope.ServiceProvider.GetRequiredService<VisionDbContext>(), UtcNow(), cancellationToken)];
        }

        // So that the same tenants don't come last in every tick that runs out of time.
        Random.Shared.Shuffle(tenants);

        // Every tenant's jobs first: that is quick, and no address can hold it up.
        foreach (var tenantId in tenants)
        {
            await ForTenantAsync(tenantId, () => EndJobsAsync(tenantId, counts, cancellationToken));
        }

        await Parallel.ForEachAsync(
            tenants,
            new ParallelOptions { MaxDegreeOfParallelism = ConcurrentTenants, CancellationToken = cancellationToken },
            async (tenantId, _) => await ForTenantAsync(tenantId, () => SendAsync(tenantId, until, counts, cancellationToken)));

        logger.LogInformation(
            "Timer: {UploadsExpired} uploads expired, {JobsStalled} jobs stalled; events: {Delivered} delivered, {Failed} failed, {GaveUp} given up.",
            counts.UploadsExpired,
            counts.JobsStalled,
            counts.Delivered,
            counts.Failed,
            counts.GaveUp);
        return new { counts.UploadsExpired, counts.JobsStalled, counts.Delivered, counts.Failed, counts.GaveUp };

        // One tenant's trouble is logged and left to the next tick; the others go on.
        async Task ForTenantAsync(Guid tenantId, Func<Task> work)
        {
            if (time.GetUtcNow() >= until)
            {
                return;
            }

            try
            {
                await work();
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogError(exception, "The timer's work for tenant {TenantId} failed.", tenantId);
            }
        }
    }

    private async Task EndJobsAsync(Guid tenantId, TickCounts counts, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<VisionDbContext>();
        await using var transaction = await db.BeginTenantScopeAsync(tenantId, cancellationToken);
        var expired = await JobStore.ExpireOverdueUploadsAsync(db, UtcNow(), cancellationToken);
        var stalled = await JobStore.FailStalledAsync(db, UtcNow(), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        counts.UploadsExpired += expired;
        counts.JobsStalled += stalled;
    }

    private async Task SendAsync(Guid tenantId, DateTimeOffset until, TickCounts counts, CancellationToken cancellationToken)
    {
        var failuresInARow = 0;
        for (var tries = 0; tries < MaxTries && failuresInARow < MaxFailuresInARow && time.GetUtcNow() < until; tries++)
        {
            switch (await webhooks.SendNextAsync(tenantId, jobId: null, cancellationToken))
            {
                case SendResult.NothingDue:
                    return;
                case SendResult.Delivered:
                    Interlocked.Increment(ref counts.Delivered);
                    failuresInARow = 0;
                    break;
                case SendResult.Failed:
                    Interlocked.Increment(ref counts.Failed);
                    failuresInARow++;
                    break;
                case SendResult.GaveUp:
                    Interlocked.Increment(ref counts.GaveUp);
                    failuresInARow++;
                    break;
                case SendResult.TooOld:
                    Interlocked.Increment(ref counts.GaveUp);
                    break;
            }
        }
    }

    private DateTime UtcNow() => time.GetUtcNow().UtcDateTime;

    /// <summary>Fields, for <see cref="Interlocked"/>.</summary>
    private sealed class TickCounts
    {
        public int UploadsExpired;
        public int JobsStalled;
        public int Delivered;
        public int Failed;
        public int GaveUp;
    }
}
