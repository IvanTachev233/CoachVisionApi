using System.Text.Json;

namespace CoachVision.Data.Jobs;

/// <summary>Why a job failed: the contract's <c>Failure</c>, kept on the job as JSON.</summary>
public sealed record JobFailure(string Reason, bool Retryable, string Detail)
{
    public static readonly JobFailure UploadExpired = new("upload_expired", true, "No video was uploaded before the upload URL expired.");

    public static readonly JobFailure VideoUnreadable = new("video_unreadable", false, "The file isn't an MP4 or QuickTime video that can be read, its picture is larger than 4096 pixels on one side, or it holds more frames than its length allows.");

    public static readonly JobFailure ProcessingError = new("processing_error", true, "The video couldn't be processed. Create a new job to send it again.");

    public string ToJson() => JsonSerializer.Serialize(this, JsonSerializerOptions.Web);
}
