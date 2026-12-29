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

    /// <summary>What the worker found in every frame, in the output bucket.</summary>
    public static string RawOutput(Job job) => Folder(job) + "raw-output.json";

    /// <summary>
    /// The tenant and job an upload's name speaks of. Only read, not checked: the caller finds the
    /// job and compares the name with that job's own <see cref="Original"/>.
    /// </summary>
    public static bool TryReadOriginal(string objectName, out Guid tenantId, out string jobId)
    {
        (tenantId, jobId) = (Guid.Empty, "");
        if (objectName.Split('/') is not ["tenant", var tenant, "subject", _, "job", var job, "original"] || !Guid.TryParse(tenant, out tenantId))
        {
            return false;
        }

        jobId = job;
        return true;
    }

    private static string Folder(Job job) => $"tenant/{job.TenantId}/subject/{job.SubjectId}/job/{job.Id}/";
}
