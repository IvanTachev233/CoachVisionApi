using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using CoachVision.Api.Media;
using CoachVision.Data;
using CoachVision.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace CoachVision.Api.Jobs;

/// <summary>The contract's <c>Job</c>, and <c>CreatedJob</c> when <see cref="Upload"/> is set.</summary>
public sealed record JobResponse
{
    /// <summary>How long a playback URL works; every read makes a new one.</summary>
    public static readonly TimeSpan PlaybackLifetime = TimeSpan.FromMinutes(15);

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public required string Id { get; init; }

    public required string Status { get; init; }

    public required string SchemaVersion { get; init; }

    public required string Lift { get; init; }

    public required string[] Features { get; init; }

    public required string SubjectId { get; init; }

    public required bool TrainingAllowed { get; init; }

    public JsonNode? Equipment { get; init; }

    public string? ClientReference { get; init; }

    public required DateTime CreatedAt { get; init; }

    public required DateTime UpdatedAt { get; init; }

    public DateTime? CompletedAt { get; init; }

    public JsonNode? Video { get; init; }

    public JsonObject? Results { get; init; }

    public JsonObject? Playback { get; init; }

    public JsonNode? Failure { get; init; }

    public JsonNode? PlateSource { get; init; }

    public JsonNode? PlateAccepted { get; init; }

    public JsonNode? PlateCircle { get; init; }

    public int? MarksRemaining { get; init; }

    public object? Upload { get; init; }

    public IResult ToResult(int status) =>
        Microsoft.AspNetCore.Http.Results.Json(this, SerializerOptions, "application/json", status);

    /// <summary>The results of a completed job; read in the same transaction as the job itself.</summary>
    public static async Task<JsonObject?> LoadResultsAsync(VisionDbContext db, Job job, CancellationToken cancellationToken)
    {
        if (job.Status != "completed")
        {
            return null;
        }

        var results = await db.Results.AsNoTracking().Where(r => r.JobId == job.Id).ToListAsync(cancellationToken);
        return new JsonObject(results.Select(r => KeyValuePair.Create(r.Feature, JsonNode.Parse(r.PayloadJson))));
    }

    /// <summary>Signs a playback URL when the job has a video to watch, so this may call Google.</summary>
    public static async Task<JobResponse> CreateAsync(Job job, JsonObject? results, IMediaStore media, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var completed = job.Status == "completed";
        JsonObject? playback = null;
        if (completed && job.RenditionJson is not null)
        {
            var expiresAt = now + PlaybackLifetime;
            playback = JsonNode.Parse(job.RenditionJson)!.AsObject();
            playback["url"] = await media.SignPlaybackAsync(MediaObjects.Rendition(job), expiresAt, cancellationToken);
            playback["expiresAt"] = JsonValue.Create(expiresAt.UtcDateTime);
        }

        var plate = completed && job.PlateJson is not null ? JsonNode.Parse(job.PlateJson)!.AsObject() : null;
        return new JobResponse
        {
            Id = job.Id,
            Status = job.Status,
            SchemaVersion = job.SchemaVersion,
            Lift = job.Lift,
            Features = job.Features,
            SubjectId = job.SubjectId,
            TrainingAllowed = job.TrainingAllowed,
            Equipment = Parse(job.EquipmentJson),
            ClientReference = job.ClientReference,
            CreatedAt = job.CreatedAtUtc,
            UpdatedAt = job.UpdatedAtUtc,
            CompletedAt = job.CompletedAtUtc,
            Video = Parse(job.VideoInfoJson),
            Results = results,
            Playback = playback,
            Failure = Parse(job.FailureJson),
            PlateSource = plate?["plateSource"],
            PlateAccepted = plate?["plateAccepted"],
            PlateCircle = plate?["plateCircle"],
            MarksRemaining = job.Status is "queued" or "processing" or "completed" ? Job.MaxMarks - job.MarksUsed : null,
        };
    }

    private static JsonNode? Parse(string? json) => json is null ? null : JsonNode.Parse(json);
}

/// <summary>The contract's <c>SingleUpload</c>.</summary>
public sealed record SingleUpload(string Url, IReadOnlyDictionary<string, string> Headers, DateTime ExpiresAt)
{
    public string Mode => "single";

    public string Method => "PUT";
}

/// <summary>The contract's <c>ResumableUpload</c>.</summary>
public sealed record ResumableUpload(string Url, DateTime ExpiresAt)
{
    public string Mode => "resumable";

    public string Method => "PUT";

    /// <summary>Cloud Storage's own rule: 256 KiB.</summary>
    public int ChunkMultipleBytes => 256 * 1024;
}
