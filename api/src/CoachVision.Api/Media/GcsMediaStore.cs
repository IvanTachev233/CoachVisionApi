using Google.Apis.Auth.OAuth2;
using Google.Cloud.Storage.V1;

namespace CoachVision.Api.Media;

/// <summary>
/// Cloud Storage. On Cloud Run the service has no key of its own: a URL is signed by the IAM API
/// as the service's runtime identity, which therefore needs the right to sign as itself
/// (<c>infra/envs</c>). The buckets are <c>Vision:UploadsBucket</c> and <c>Vision:ClipsBucket</c>.
/// </summary>
public sealed class GcsMediaStore(IConfiguration configuration) : IMediaStore
{
    // Google is normally well under a second; a caller shouldn't wait for one that hangs.
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private Clients? _clients;

    /// <summary>With clients made elsewhere, for tests.</summary>
    public GcsMediaStore(IConfiguration configuration, UrlSigner signer, StorageClient storage)
        : this(configuration) => _clients = new Clients(signer, storage);

    public async Task<SignedUpload> SignUploadAsync(string objectName, string contentType, long sizeBytes, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        // Signed, so Cloud Storage refuses an upload that changes or leaves out any of them:
        // the type, the exact size, and that the object doesn't exist yet (a URL that leaks
        // after the upload can't replace the video).
        var headers = new Dictionary<string, string>
        {
            ["x-goog-content-length-range"] = $"{sizeBytes},{sizeBytes}",
            ["x-goog-if-generation-match"] = "0",
        };
        var template = UrlSigner.RequestTemplate
            .FromBucket(Bucket("UploadsBucket"))
            .WithObjectName(objectName)
            .WithHttpMethod(HttpMethod.Put)
            .WithContentHeaders([KeyValuePair.Create<string, IEnumerable<string>>("Content-Type", [contentType])])
            .WithRequestHeaders(headers.Select(h => KeyValuePair.Create<string, IEnumerable<string>>(h.Key, [h.Value])));

        var url = await SignAsync(template, expiresAt, cancellationToken);
        return new SignedUpload(url, new Dictionary<string, string>(headers) { ["Content-Type"] = contentType });
    }

    public async Task<string> StartUploadSessionAsync(string objectName, string contentType, long sizeBytes, CancellationToken cancellationToken)
    {
        using var limited = Limited(cancellationToken);
        var clients = await ClientsAsync(limited.Token);
        var session = await clients.Storage.InitiateUploadSessionAsync(
            Bucket("UploadsBucket"),
            objectName,
            contentType,
            sizeBytes,
            new UploadObjectOptions { IfGenerationMatch = 0 },
            limited.Token);
        return session.AbsoluteUri;
    }

    public Task<string> SignPlaybackAsync(string objectName, DateTimeOffset expiresAt, CancellationToken cancellationToken) =>
        SignAsync(
            UrlSigner.RequestTemplate.FromBucket(Bucket("ClipsBucket")).WithObjectName(objectName).WithHttpMethod(HttpMethod.Get),
            expiresAt,
            cancellationToken);

    private async Task<string> SignAsync(UrlSigner.RequestTemplate template, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        using var limited = Limited(cancellationToken);
        var clients = await ClientsAsync(limited.Token);
        return await clients.Signer.SignAsync(template, UrlSigner.Options.FromExpiration(expiresAt), limited.Token);
    }

    /// <summary>Made on first use and kept. Not kept if it fails, so the next request tries again.</summary>
    private async Task<Clients> ClientsAsync(CancellationToken cancellationToken)
    {
        if (_clients is { } ready)
        {
            return ready;
        }

        var credential = await GoogleCredential.GetApplicationDefaultAsync(cancellationToken);
        var storage = await new StorageClientBuilder { GoogleCredential = credential }.BuildAsync(cancellationToken);
        return _clients = new Clients(UrlSigner.FromCredential(credential), storage);
    }

    private string Bucket(string name) =>
        configuration[$"Vision:{name}"] is { Length: > 0 } bucket ? bucket : throw new InvalidOperationException($"Vision:{name} is not set.");

    private static CancellationTokenSource Limited(CancellationToken cancellationToken)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        source.CancelAfter(Timeout);
        return source;
    }

    private sealed record Clients(UrlSigner Signer, StorageClient Storage);
}
