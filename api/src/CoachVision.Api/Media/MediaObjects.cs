using CoachVision.Data.Entities;

namespace CoachVision.Api.Media;

/// <summary>
/// Where a job's files are in the media buckets. The path starts with the tenant and the subject,
/// so deleting either is deleting a prefix (<c>infra/modules/pipeline</c>).
/// </summary>
public static class MediaObjects
{
    /// <summary>The upload, in the uploads bucket.</summary>
    public static string Original(Job job) => Folder(job) + "original";

    /// <summary>The compressed copy the worker makes, in the clips bucket.</summary>
    public static string Rendition(Job job) => Folder(job) + "playback.mp4";

    private static string Folder(Job job) => $"tenant/{job.TenantId}/subject/{job.SubjectId}/job/{job.Id}/";
}
