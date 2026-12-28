namespace CoachVision.Data.Entities;

/// <summary>
/// An analysis job, shaped after <c>contracts/openapi/vision-v1.yaml</c>'s <c>Job</c>. Equipment,
/// video info and failure are kept as JSON: they are read and written whole, never queried by
/// field, so a typed table would only add migrations for fields nothing here needs yet.
/// </summary>
public sealed class Job
{
    /// <summary>"job_" followed by a 26-character ULID, matching the OpenAPI <c>JobId</c> pattern.</summary>
    public required string Id { get; set; }

    public Guid TenantId { get; set; }

    public required string Status { get; set; }

    public required string SchemaVersion { get; set; }

    public required string Lift { get; set; }

    public required string[] Features { get; set; }

    public required string SubjectId { get; set; }

    public bool TrainingAllowed { get; set; }

    public string? ClientReference { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    public DateTime UpdatedAtUtc { get; set; }

    public DateTime? CompletedAtUtc { get; set; }

    /// <summary>JSON for <c>Equipment</c> (for example <c>plateDiameterMm</c>), when given.</summary>
    public string? EquipmentJson { get; set; }

    /// <summary>JSON for <c>VideoInfo</c>, present from <c>processing</c> on.</summary>
    public string? VideoInfoJson { get; set; }

    /// <summary>JSON for <c>Failure</c>, present only on a <c>failed</c> job.</summary>
    public string? FailureJson { get; set; }

    /// <summary>The video's declared media type; the upload is bound to it.</summary>
    public string? UploadContentType { get; set; }

    /// <summary>The video's declared size in bytes; the upload is bound to it.</summary>
    public long? UploadSizeBytes { get; set; }

    /// <summary>"single" or "resumable".</summary>
    public string? UploadMode { get; set; }

    /// <summary>
    /// The resumable session's URL, kept so that a repeated request gets the same session and its
    /// progress. Anyone who has it can upload until it expires: never log it.
    /// </summary>
    public string? UploadSessionUrl { get; set; }

    /// <summary>When the upload URL stops working; past it, an unfinished upload fails the job.</summary>
    public DateTime? UploadExpiresAtUtc { get; set; }

    /// <summary>The <c>Idempotency-Key</c> the job was created with; unique per tenant.</summary>
    public string? IdempotencyKey { get; set; }

    /// <summary>SHA-256 of the request the job was created from, to tell a retry from a reused key.</summary>
    public byte[]? RequestHash { get; set; }

    /// <summary>JSON for the stored video (<c>contentType</c>, <c>width</c>, <c>height</c>), present once it exists.</summary>
    public string? RenditionJson { get; set; }

    /// <summary>JSON for <c>plateSource</c>, <c>plateAccepted</c> and <c>plateCircle</c>, which the contract returns together.</summary>
    public string? PlateJson { get; set; }

    /// <summary>Marked analyses accepted so far, of <see cref="MaxMarks"/>.</summary>
    public int MarksUsed { get; set; }

    /// <summary>The contract's limit on marked analyses per job.</summary>
    public const int MaxMarks = 3;
}
