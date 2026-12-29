using System.Text.Json;
using System.Text.Json.Serialization;
using CoachVision.Analysis;
using CoachVision.Api.Jobs;
using CoachVision.Api.Media;
using CoachVision.Api.Security;
using CoachVision.Api.Webhooks;
using CoachVision.Data;
using CoachVision.Data.Entities;
using CoachVision.Data.Jobs;
using CoachVision.Data.Security;
using CoachVision.Data.Tenancy;

namespace CoachVision.Api.Endpoints;

/// <summary>
/// The video worker's three calls per upload (<c>contracts/internal/worker-api/v1.json</c>). The
/// upload's object name says which job it is; each call answers with where that job stands, so
/// any of them can be repeated, in any order, without a second result.
/// </summary>
public sealed class WorkerEndpoint(VisionDbContext db, WebhookSender webhooks, TimeProvider time, ILogger<WorkerEndpoint> logger)
{
    private static readonly JsonSerializerOptions AnswerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Strict, so that a worker and an API that no longer understand each other show it at once.</summary>
    private static readonly JsonSerializerOptions RequestOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    public static void Map(IEndpointRouteBuilder app)
    {
        // Not counted by the rate limiter: it puts every caller without a tenant's key together, at 20 a minute.
        var worker = app.MapGroup("/internal/worker").RequireAuthorization(ServiceAuthentication.WorkerPolicyName).DisableRateLimiting();
        Map<ArrivedCall>(worker, "/arrived", (endpoint, call, cancellationToken) => endpoint.ArrivedAsync(call, cancellationToken));
        Map<ProcessingCall>(worker, "/processing", (endpoint, call, cancellationToken) => endpoint.ProcessingAsync(call, cancellationToken));
        Map<OutcomeCall>(worker, "/outcome", (endpoint, call, cancellationToken) => endpoint.OutcomeAsync(call, cancellationToken));
    }

    private static void Map<TCall>(RouteGroupBuilder worker, string path, Func<WorkerEndpoint, TCall, CancellationToken, Task<Instruction>> handle)
        where TCall : IWorkerCall =>
        worker.MapPost(path, async (HttpContext context, WorkerEndpoint endpoint, CancellationToken cancellationToken) =>
        {
            TCall? call;
            try
            {
                call = await JsonSerializer.DeserializeAsync<TCall>(context.Request.Body, RequestOptions, cancellationToken);
            }
            catch (JsonException exception)
            {
                endpoint.LogRefused(path, exception.Message);
                return Results.BadRequest();
            }

            if (call is null || !call.IsValid())
            {
                endpoint.LogRefused(path, "a value is missing or out of range");
                return Results.BadRequest();
            }

            return Results.Json(await handle(endpoint, call, cancellationToken), AnswerOptions);
        });

    private async Task<Instruction> ArrivedAsync(ArrivedCall call, CancellationToken cancellationToken) =>
        await ChangeAsync(call.Object, (job, _, now) => JobStore.SetQueuedAsync(db, job.Id, now, cancellationToken), cancellationToken);

    private async Task<Instruction> ProcessingAsync(ProcessingCall call, CancellationToken cancellationToken) =>
        await ChangeAsync(
            call.Object,
            (job, limits, now) => ClipLength.Check(TimeSpan.FromSeconds(call.Video.DurationS), limits.MaxClipLengthSeconds).Failure is { } tooLong
                ? JobStore.SetFailedAsync(db, job.Id, new JobFailure(tooLong.Reason, tooLong.Retryable, tooLong.Detail), now, cancellationToken)
                : JobStore.SetProcessingAsync(db, job.Id, JsonSerializer.Serialize(call.Video, AnswerOptions), now, cancellationToken),
            cancellationToken);

    private async Task<Instruction> OutcomeAsync(OutcomeCall call, CancellationToken cancellationToken)
    {
        if (call.RawOutput is not { } rawOutput)
        {
            var failure = call.Failure == JobFailure.VideoUnreadable.Reason ? JobFailure.VideoUnreadable : JobFailure.ProcessingError;
            return await ChangeAsync(call.Object, (job, _, now) => JobStore.SetFailedAsync(db, job.Id, failure, now, cancellationToken), cancellationToken);
        }

        // The analysis only needs what the job was created with, which never changes.
        var before = await ChangeAsync(call.Object, (_, _, _) => Task.CompletedTask, cancellationToken);
        if (before is not { Action: "analyse", Source: { } source })
        {
            return before;
        }

        var analysis = JobCompletion.Analyse(source, rawOutput);
        return await ChangeAsync(call.Object, (job, _, now) => JobCompletion.SaveAsync(db, job, analysis, now, cancellationToken), cancellationToken);
    }

    /// <summary>
    /// Finds the job an upload belongs to, makes the change in the tenant's own scope, and says
    /// where the job then stands.
    /// </summary>
    private async Task<Instruction> ChangeAsync(string objectName, Func<Job, TenantLimits, DateTime, Task> change, CancellationToken cancellationToken)
    {
        if (!MediaObjects.TryReadOriginal(objectName, out var tenantId, out var jobId))
        {
            return Instruction.Unknown;
        }

        await using var transaction = await db.BeginTenantScopeAsync(tenantId, cancellationToken);
        var job = await JobStore.FindAsync(db, jobId, cancellationToken);
        if (job is null || MediaObjects.Original(job) != objectName)
        {
            return Instruction.Unknown;
        }

        var limits = await TenantLimitsLookup.GetOrDefaultAsync(db, tenantId, cancellationToken);
        await change(job, limits, time.GetUtcNow().UtcDateTime);
        var after = (await JobStore.FindAsync(db, jobId, cancellationToken))!;
        await transaction.CommitAsync(cancellationToken);

        if (after.Status != job.Status)
        {
            logger.LogInformation("Job {JobId} went from {Before} to {After}.", job.Id, job.Status, after.Status);

            if (after.Status is "completed" or "failed")
            {
                // Within this call, since Cloud Run gives no CPU after the answer.
                await webhooks.SendForJobAsync(tenantId, jobId, cancellationToken);
            }
        }

        return Instruction.For(after, limits);
    }

    private void LogRefused(string path, string why) => logger.LogWarning("The worker's call {Path} was refused: {Why}", path, why);

    private interface IWorkerCall
    {
        bool IsValid();
    }

    private sealed record ArrivedCall(string Object) : IWorkerCall
    {
        public bool IsValid() => true;
    }

    private sealed record ProcessingCall(string Object, VideoInfo Video) : IWorkerCall
    {
        // An hour is far past any tenant's limit; the bound only keeps the number one that can be stored.
        public bool IsValid() => Video is { DurationS: > 0 and < 1e6, FrameRate: > 0 and < 1e6, Width: > 0, Height: > 0 };
    }

    /// <summary>The contract's <c>VideoInfo</c>.</summary>
    private sealed record VideoInfo(double DurationS, double FrameRate, int Width, int Height);

    private sealed record OutcomeCall(string Object, RawOutputDocument? RawOutput = null, string? Failure = null) : IWorkerCall
    {
        public bool IsValid() => (RawOutput, Failure) switch
        {
            ({ SchemaVersion: "1.0", Frames.Count: > 0, Video: { Width: > 0, Height: > 0, DurationS: > 0 and < 1e6 } }, null) =>
                MediaObjects.TryReadOriginal(Object, out _, out var jobId) && RawOutput.JobId == jobId,
            (null, "video_unreadable" or "processing_error") => true,
            _ => false,
        };
    }

    /// <summary>What the worker does next.</summary>
    private sealed record Instruction(string Action, InstructionJob? Job = null)
    {
        public static readonly Instruction Unknown = new("unknown");

        [JsonIgnore]
        public Job? Source { get; private init; }

        public static Instruction For(Job job, TenantLimits limits) => new(
            job.Status switch
            {
                "completed" => "done",
                "failed" => "discard",
                _ => "analyse",
            },
            new InstructionJob(job.Id, job.Lift, MediaObjects.Rendition(job), MediaObjects.RawOutput(job), limits.MaxClipLengthSeconds))
        {
            Source = job,
        };
    }

    private sealed record InstructionJob(string Id, string Lift, string RenditionObject, string RawOutputObject, int MaxClipLengthSeconds);
}
