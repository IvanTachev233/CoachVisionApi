using System.Text.Json;
using CoachVision.Analysis;
using CoachVision.Data;
using CoachVision.Data.Entities;
using CoachVision.Data.Jobs;
using CoachVision.Data.Metering;

namespace CoachVision.Api.Jobs;

/// <summary>Turns the worker's raw output into the job's results, once.</summary>
public static class JobCompletion
{
    /// <summary>The contract's default for <c>equipment.plateDiameterMm</c>.</summary>
    private const int StandardPlateDiameterMm = 450;

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>No database: worked out before the transaction, which then stays short.</summary>
    public static CompletedAnalysis Analyse(Job job, RawOutputDocument rawOutput)
    {
        // The worker analyses the rendition itself, so the raw output's size is the playback's.
        var (width, height) = (rawOutput.Video.Width, rawOutput.Video.Height);
        var results = AnalysisEngine.Analyze(rawOutput, new AnalysisRequest
        {
            Lift = ReadLift(job.Lift),
            Features = [.. job.Features.Select(ReadFeature)],
            PlateDiameterMm = ReadPlateDiameter(job.EquipmentJson),
            PlaybackWidth = width,
            PlaybackHeight = height,
        });

        var features = new List<FeatureResult>();
        Add("bar_path", results.BarPath, results.BarPath is BarPathAnalysed);
        Add("velocity", results.Velocity, results.Velocity is VelocityAnalysed);
        Add("rep_count", results.RepCount, results.RepCount is RepCountAnalysed);
        Add("verification_checks", results.VerificationChecks, results.VerificationChecks?.SquatDepth is SquatDepthAnalysed);

        return new CompletedAnalysis(
            features,
            JsonSerializer.Serialize(new { contentType = "video/mp4", width, height }),
            results.Plate is not { } plate ? null : JsonSerializer.Serialize(new
            {
                plateSource = "detected",
                plateAccepted = plate.Accepted,
                plateCircle = new { t = plate.T, centre = new { px = plate.Px, py = plate.Py }, radiusPx = plate.RadiusPx },
            }),
            (decimal)rawOutput.Video.DurationS);

        // T is the declared type, which is what puts `outcome` into the JSON.
        void Add<T>(string feature, T? result, bool analysed)
            where T : class
        {
            if (result is not null)
            {
                features.Add(new FeatureResult(feature, JsonSerializer.Serialize(result, Json), analysed));
            }
        }
    }

    /// <summary>
    /// Completes the job and writes its results and usage, all or nothing; in the caller's
    /// transaction. Does nothing when the job is over already.
    /// </summary>
    public static async Task SaveAsync(VisionDbContext db, Job job, CompletedAnalysis analysis, DateTime nowUtc, CancellationToken cancellationToken)
    {
        if (!await JobStore.SetCompletedAsync(db, job.Id, analysis.RenditionJson, analysis.PlateJson, nowUtc, cancellationToken))
        {
            return;
        }

        db.Results.AddRange(analysis.Features.Select(f => new JobResult
        {
            TenantId = job.TenantId,
            JobId = job.Id,
            Feature = f.Feature,
            PayloadJson = f.Json,
            CreatedAtUtc = nowUtc,
        }));
        await db.SaveChangesAsync(cancellationToken);

        await MeteringService.RecordUsageAsync(
            db,
            job.TenantId,
            job.Id,
            analysis.VideoSeconds,
            analysis.Features.ToDictionary(f => f.Feature, f => f.Analysed ? MeteringService.AnalysedOutcome : MeteringService.UnanalysableOutcome),
            isMarkedReanalysis: false,
            cancellationToken);
    }

    private static Lift ReadLift(string lift) => lift switch
    {
        "squat" => Lift.Squat,
        "bench_press" => Lift.BenchPress,
        "deadlift" => Lift.Deadlift,
        "overhead_press" => Lift.OverheadPress,
        _ => Lift.Other,
    };

    private static Feature ReadFeature(string feature) => feature switch
    {
        "bar_path" => Feature.BarPath,
        "velocity" => Feature.Velocity,
        "rep_count" => Feature.RepCount,
        "verification_checks" => Feature.VerificationChecks,
        _ => throw new InvalidOperationException($"\"{feature}\" is not a feature."),
    };

    private static int ReadPlateDiameter(string? equipmentJson)
    {
        if (equipmentJson is null)
        {
            return StandardPlateDiameterMm;
        }

        using var equipment = JsonDocument.Parse(equipmentJson);
        return equipment.RootElement.TryGetProperty("plateDiameterMm", out var diameter) ? diameter.GetInt32() : StandardPlateDiameterMm;
    }
}

public sealed record CompletedAnalysis(IReadOnlyList<FeatureResult> Features, string RenditionJson, string? PlateJson, decimal VideoSeconds);

public sealed record FeatureResult(string Feature, string Json, bool Analysed);
