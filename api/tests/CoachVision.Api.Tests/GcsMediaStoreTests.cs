using System.Net;
using System.Security.Cryptography;
using System.Web;
using CoachVision.Api.Media;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Http;
using Google.Cloud.Storage.V1;
using Microsoft.Extensions.Configuration;

namespace CoachVision.Api.Tests;

/// <summary>
/// What is really signed and sent, with a key made for the test and no network. That Cloud
/// Storage then refuses what doesn't match is shown in staging.
/// </summary>
public sealed class GcsMediaStoreTests : IDisposable
{
    private const string ObjectName = "tenant/t/subject/a:b.c/job/job_1/original";

    private readonly RSA _key = RSA.Create(2048);
    private readonly CapturingHandler _handler = new();

    public void Dispose()
    {
        _key.Dispose();
        _handler.Dispose();
    }

    [Fact]
    public async Task An_upload_url_signs_the_type_the_exact_size_and_that_nothing_is_replaced()
    {
        var upload = await Store().SignUploadAsync(ObjectName, "video/mp4", 1_000, DateTimeOffset.UtcNow.AddMinutes(15), TestContext.Current.CancellationToken);

        var uri = new Uri(upload.Url);
        var query = HttpUtility.ParseQueryString(uri.Query);
        Assert.Equal("/the-uploads/" + ObjectName, Uri.UnescapeDataString(uri.AbsolutePath));
        Assert.Equal(["content-type", "host", "x-goog-content-length-range", "x-goog-if-generation-match"], query["X-Goog-SignedHeaders"]!.Split(';').Order());
        Assert.InRange(int.Parse(query["X-Goog-Expires"]!), 895, 900);
        Assert.Equal(
            new Dictionary<string, string> { ["Content-Type"] = "video/mp4", ["x-goog-content-length-range"] = "1000,1000", ["x-goog-if-generation-match"] = "0" },
            upload.Headers);
    }

    [Fact]
    public async Task A_playback_url_reads_the_clips_bucket()
    {
        var url = new Uri(await Store().SignPlaybackAsync(ObjectName, DateTimeOffset.UtcNow.AddMinutes(15), TestContext.Current.CancellationToken));

        Assert.Equal("/the-clips/" + ObjectName, Uri.UnescapeDataString(url.AbsolutePath));
        Assert.Equal("host", HttpUtility.ParseQueryString(url.Query)["X-Goog-SignedHeaders"]);
    }

    [Fact]
    public async Task A_session_is_started_with_the_type_the_exact_size_and_that_nothing_is_replaced()
    {
        var url = await Store().StartUploadSessionAsync(ObjectName, "video/quicktime", 1_000, TestContext.Current.CancellationToken);

        Assert.Equal(CapturingHandler.Session, url);
        var request = _handler.Request!;
        Assert.Equal("1000", request.Headers.GetValues("X-Upload-Content-Length").Single());
        Assert.Equal("video/quicktime", request.Headers.GetValues("X-Upload-Content-Type").Single());
        var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
        Assert.Equal(("resumable", "0"), (query["uploadType"], query["ifGenerationMatch"]));
        Assert.Contains("/b/the-uploads/o", request.RequestUri.AbsolutePath, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_its_bucket_configured_it_says_which_setting_is_missing()
    {
        var store = new GcsMediaStore(new ConfigurationBuilder().Build(), Signer(), Storage());

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => store.SignPlaybackAsync(ObjectName, DateTimeOffset.UtcNow.AddMinutes(1), TestContext.Current.CancellationToken));

        Assert.Contains("Vision:ClipsBucket", error.Message, StringComparison.Ordinal);
    }

    private GcsMediaStore Store() => new(
        new ConfigurationBuilder().AddInMemoryCollection([new("Vision:UploadsBucket", "the-uploads"), new("Vision:ClipsBucket", "the-clips")]).Build(),
        Signer(),
        Storage());

    private UrlSigner Signer() =>
        UrlSigner.FromCredential(new ServiceAccountCredential(new ServiceAccountCredential.Initializer("signer@test.invalid") { Key = _key }));

    private StorageClient Storage() =>
        new StorageClientBuilder { UnauthenticatedAccess = true, HttpClientFactory = new CapturingFactory(_handler) }.Build();

    private sealed class CapturingFactory(HttpMessageHandler handler) : HttpClientFactory
    {
        protected override HttpMessageHandler CreateHandler(CreateHttpClientArgs args) => handler;
    }

    /// <summary>Answers every request as Cloud Storage answers the start of a session.</summary>
    private sealed class CapturingHandler : HttpMessageHandler
    {
        public static readonly string Session = FakeMediaStore.Host + "session";

        public HttpRequestMessage? Request { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            var response = new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new StringContent("") };
            response.Headers.Location = new Uri(Session);
            return Task.FromResult(response);
        }
    }
}
