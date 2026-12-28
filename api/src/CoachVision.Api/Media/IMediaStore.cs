namespace CoachVision.Api.Media;

/// <summary>
/// The links to a job's files that Vision hands out. Every URL here works for anyone who has it
/// until it expires, so none is ever logged.
/// </summary>
public interface IMediaStore
{
    /// <summary>A signed URL for one <c>PUT</c> of exactly this type and size.</summary>
    Task<SignedUpload> SignUploadAsync(string objectName, string contentType, long sizeBytes, DateTimeOffset expiresAt, CancellationToken cancellationToken);

    /// <summary>
    /// Starts an upload session bound to this type and size, which can continue after a lost
    /// connection, and returns its URL.
    /// </summary>
    Task<string> StartUploadSessionAsync(string objectName, string contentType, long sizeBytes, CancellationToken cancellationToken);

    /// <summary>A signed <c>GET</c> URL for a job's stored video.</summary>
    Task<string> SignPlaybackAsync(string objectName, DateTimeOffset expiresAt, CancellationToken cancellationToken);
}

/// <param name="Url">The signed URL.</param>
/// <param name="Headers">Headers the upload must send exactly as given: they are part of the signature.</param>
public sealed record SignedUpload(string Url, IReadOnlyDictionary<string, string> Headers);
