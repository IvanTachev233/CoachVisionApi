using CoachVision.Data.Entities;
using CoachVision.Data.Jobs;
using CoachVision.Data.Security;
using CoachVision.Data.Tenancy;
using CoachVision.Data.Webhooks;
using CoachVision.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace CoachVision.Data.Tests;

/// <summary>Every way <see cref="JobStore"/> ends a job writes that job's event in the same transaction, once.</summary>
[Collection(VisionDbCollection.Name)]
public sealed class JobEventsTests(VisionPostgresFixture fixture)
{
    private static readonly DateTime Now = new(2026, 12, 29, 12, 0, 0, DateTimeKind.Utc);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("completed")]
    [InlineData("failed")]
    [InlineData("expired")]
    [InlineData("stalled")]
    public async Task A_rollback_leaves_neither_the_ending_nor_its_event(string ending)
    {
        var tenantId = await NewTenantAsync();
        var jobId = await NewJobAsync(tenantId, ending == "expired" ? "awaiting_upload" : "processing", Now.AddDays(-1));

        foreach (var commit in new[] { false, true })
        {
            using (var db = VisionPostgresFixture.CreateContext(fixture.RuntimeConnectionString))
            {
                await using var transaction = await db.BeginTenantScopeAsync(tenantId, Cancel);
                await (ending switch
                {
                    "completed" => JobStore.SetCompletedAsync(db, jobId, "{}", null, Now, Cancel),
                    "failed" => JobStore.SetFailedAsync(db, jobId, JobFailure.ProcessingError, Now, Cancel),
                    "expired" => JobStore.ExpireOverdueUploadsAsync(db, Now, Cancel),
                    _ => (Task)JobStore.FailStalledAsync(db, Now, Cancel),
                });
                if (commit)
                {
                    await transaction.CommitAsync(Cancel);
                }
            }

            var (jobs, events) = await ReadAsync(tenantId);
            Assert.Equal(commit, jobs.Single().Status is "completed" or "failed");
            Assert.Equal(commit ? 1 : 0, events.Count);
        }
    }

    [Fact]
    public async Task Only_the_jobs_that_were_failed_get_an_event()
    {
        var tenantId = await NewTenantAsync();
        var overdue = new[] { await NewJobAsync(tenantId, "awaiting_upload", Now.AddDays(-1)), await NewJobAsync(tenantId, "awaiting_upload", Now.AddDays(-1)) };
        var stalled = new[] { await NewJobAsync(tenantId, "queued", Now.AddDays(-1)), await NewJobAsync(tenantId, "processing", Now.AddDays(-1)) };
        await NewJobAsync(tenantId, "awaiting_upload", Now);
        await NewJobAsync(tenantId, "processing", Now);
        await NewJobAsync(tenantId, "completed", Now.AddDays(-1));

        using (var db = VisionPostgresFixture.CreateContext(fixture.RuntimeConnectionString))
        {
            await using var transaction = await db.BeginTenantScopeAsync(tenantId, Cancel);
            await JobStore.ExpireOverdueUploadsAsync(db, Now, Cancel);
            await JobStore.FailStalledAsync(db, Now, Cancel);
            await transaction.CommitAsync(Cancel);
        }

        var (_, events) = await ReadAsync(tenantId);
        Assert.Equal([.. overdue.Concat(stalled).Order()], events.Select(e => e.JobId).Order());
        Assert.All(events, e => Assert.Equal(("job.failed", 0, Now, Now), (e.Type, e.Attempts, e.CreatedAtUtc, e.NextAttemptAtUtc)));
        Assert.Equal(4, events.Select(e => e.Id).Distinct().Count());
    }

    [Fact]
    public async Task Requests_that_fail_the_same_jobs_at_once_make_one_event_each()
    {
        var tenantId = await NewTenantAsync();
        for (var i = 0; i < 5; i++)
        {
            await NewJobAsync(tenantId, "awaiting_upload", Now.AddDays(-1));
        }

        await Task.WhenAll(Enumerable.Range(0, 6).Select(async _ =>
        {
            using var db = VisionPostgresFixture.CreateContext(fixture.RuntimeConnectionString);
            await using var transaction = await db.BeginTenantScopeAsync(tenantId, Cancel);
            await JobStore.ExpireOverdueUploadsAsync(db, Now, Cancel);
            await transaction.CommitAsync(Cancel);
        }));

        var (jobs, events) = await ReadAsync(tenantId);
        Assert.All(jobs, j => Assert.Equal("failed", j.Status));
        Assert.Equal(jobs.Select(j => j.Id).Order(), events.Select(e => e.JobId).Order());
    }

    [Fact]
    public async Task A_deleted_job_takes_its_event_along()
    {
        var tenantId = await NewTenantAsync();
        var jobId = await NewJobAsync(tenantId, "processing", Now);
        using var db = VisionPostgresFixture.CreateContext(fixture.RuntimeConnectionString);
        await using var transaction = await db.BeginTenantScopeAsync(tenantId, Cancel);
        await JobStore.SetFailedAsync(db, jobId, JobFailure.ProcessingError, Now, Cancel);
        Assert.Equal(1, await db.WebhookDeliveries.CountAsync(Cancel));

        await db.Jobs.Where(j => j.Id == jobId).ExecuteDeleteAsync(Cancel);

        Assert.Equal(0, await db.WebhookDeliveries.CountAsync(Cancel));
    }

    [Fact]
    public async Task Removing_the_webhook_waits_for_a_job_that_is_just_ending()
    {
        var tenantId = await NewTenantAsync();
        var jobId = await NewJobAsync(tenantId, "processing", Now);
        using var db = VisionPostgresFixture.CreateContext(fixture.RuntimeConnectionString);
        await using var transaction = await db.BeginTenantScopeAsync(tenantId, Cancel);
        await JobStore.SetFailedAsync(db, jobId, JobFailure.ProcessingError, Now, Cancel);

        using var other = VisionPostgresFixture.CreateContext(fixture.RuntimeConnectionString);
        var removal = WebhookService.RemoveAsync(other, tenantId, Cancel);
        Assert.NotSame(removal, await Task.WhenAny(removal, Task.Delay(TimeSpan.FromSeconds(1), Cancel)));
        await transaction.CommitAsync(Cancel);
        await removal;

        // Otherwise it would go to an address set later.
        var (_, events) = await ReadAsync(tenantId);
        Assert.Equal("removed", Assert.Single(events).LastError);
    }

    private async Task<Guid> NewTenantAsync()
    {
        using var db = VisionPostgresFixture.CreateContext(fixture.RuntimeConnectionString);
        var tenant = await ApiKeyService.ProvisionTenantAsync(db, "tenant-" + Guid.NewGuid(), cancellationToken: Cancel);
        await WebhookService.SetAsync(db, tenant.Id, "https://tenant.invalid/vision", Cancel);
        return tenant.Id;
    }

    private async Task<string> NewJobAsync(Guid tenantId, string status, DateTime at)
    {
        using var db = VisionPostgresFixture.CreateContext(fixture.RuntimeConnectionString);
        await using var transaction = await db.BeginTenantScopeAsync(tenantId, Cancel);
        var job = new Job
        {
            Id = JobIds.New(at),
            TenantId = tenantId,
            Status = status,
            SchemaVersion = "1.0",
            Lift = "squat",
            Features = ["velocity"],
            SubjectId = "sub_1",
            CreatedAtUtc = at,
            UpdatedAtUtc = at,
            UploadExpiresAtUtc = at,
        };
        db.Jobs.Add(job);
        await db.SaveChangesAsync(Cancel);
        await transaction.CommitAsync(Cancel);
        return job.Id;
    }

    private async Task<(List<Job> Jobs, List<WebhookDelivery> Events)> ReadAsync(Guid tenantId)
    {
        using var db = VisionPostgresFixture.CreateContext(fixture.RuntimeConnectionString);
        await using var transaction = await db.BeginTenantScopeAsync(tenantId, Cancel);
        return (await db.Jobs.ToListAsync(Cancel), await db.WebhookDeliveries.ToListAsync(Cancel));
    }
}
