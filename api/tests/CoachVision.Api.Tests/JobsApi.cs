using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using CoachVision.Api.Media;
using CoachVision.Api.Tests.Contract;
using CoachVision.Api.Webhooks;
using CoachVision.Data;
using CoachVision.Data.Entities;
using CoachVision.Data.Security;
using CoachVision.Data.Tenancy;
using CoachVision.Data.Webhooks;
using CoachVision.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace CoachVision.Api.Tests;

/// <summary>
/// The API with a real database, a fake Cloud Storage, a clock that can be moved and a stand-in for
/// every tenant's webhook address, plus what the job tests share.
/// </summary>
public sealed class JobsApi(string connectionString) : WebApplicationFactory<Program>
{
    public FakeMediaStore Media { get; } = new();

    public TestClock Clock { get; } = new();

    public WebhookReceiver Webhooks { get; } = new();

    public LogCapture Logs { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting($"ConnectionStrings:{VisionDbOptions.ConnectionStringName}", connectionString);
        builder.UseSetting("Vision:AcceptedKeyKind", "live");
        builder.UseSetting("Vision:WorkerAudience", WorkerCalls.Audience);
        builder.UseSetting("Vision:WorkerIdentity", WorkerCalls.Identity);
        builder.UseSetting("Vision:TimerIdentity", TimerCalls.Identity);
        builder.ConfigureTestServices(services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IMediaStore>(Media));
            services.Replace(ServiceDescriptor.Singleton<TimeProvider>(Clock));
            services.AddSingleton<ILoggerProvider>(Logs);
            services.AddHttpClient(WebhookSender.ClientName).ConfigurePrimaryHttpMessageHandler(() => Webhooks);
            WorkerCalls.TrustTestKey(services);
        });
    }

    public async Task<TestTenant> NewTenantAsync(Action<TenantLimits>? limits = null)
    {
        using var db = VisionPostgresFixture.CreateContext(connectionString);
        var tenant = await ApiKeyService.ProvisionTenantAsync(db, "tenant-" + Guid.NewGuid());
        var (_, key) = await ApiKeyService.IssueAsync(db, tenant.Id, ApiKeySecrets.LiveKind);
        if (limits is not null)
        {
            await using var transaction = await db.BeginTenantScopeAsync(tenant.Id);
            limits((await db.TenantLimits.FindAsync(tenant.Id))!);
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return new TestTenant(tenant.Id, client, connectionString);
    }
}

/// <summary>A response already checked against what the contract says that operation answers with that status.</summary>
public sealed record ApiResponse(int Status, JsonNode Body, HttpResponseHeaders Headers)
{
    public string? Code => (string?)Body["code"];

    public string Id => (string)Body["id"]!;
}

public sealed class TestTenant(Guid id, HttpClient client, string connectionString)
{
    public Guid Id => id;

    public static JsonObject Request(string uploadMode = "single") => new()
    {
        ["lift"] = "squat",
        ["features"] = new JsonArray("bar_path", "velocity"),
        ["subjectId"] = "sub_7f3c9a12",
        ["trainingAllowed"] = false,
        ["equipment"] = new JsonObject { ["plateDiameterMm"] = 450 },
        ["video"] = new JsonObject { ["contentType"] = "video/mp4", ["sizeBytes"] = 18_874_368, ["uploadMode"] = uploadMode },
        ["clientReference"] = "set_48213",
    };

    public Task<ApiResponse> CreateAsync(JsonNode? request = null, string? key = null) => PostAsync((request ?? Request()).ToJsonString(), key);

    public async Task<ApiResponse> PostAsync(string body, string? key = null)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/v1/jobs") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (key is not null)
        {
            message.Headers.TryAddWithoutValidation("Idempotency-Key", key);
        }

        return await SendAsync(message, "/v1/jobs", "post");
    }

    public async Task<ApiResponse> GetAsync(string jobId)
    {
        using var message = new HttpRequestMessage(HttpMethod.Get, $"/v1/jobs/{jobId}");
        return await SendAsync(message, "/v1/jobs/{jobId}", "get");
    }

    /// <summary>Runs <paramref name="work"/> on the database as this tenant and saves.</summary>
    public async Task<T> InDatabaseAsync<T>(Func<VisionDbContext, Task<T>> work)
    {
        using var db = VisionPostgresFixture.CreateContext(connectionString);
        await using var transaction = await db.BeginTenantScopeAsync(id);
        var result = await work(db);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return result;
    }

    public Task<Job> ChangeJobAsync(string jobId, Action<Job> change) => InDatabaseAsync(async db =>
    {
        var job = await db.Jobs.SingleAsync(j => j.Id == jobId);
        change(job);
        return job;
    });

    public Task<Job> StoredJobAsync(string jobId) => ChangeJobAsync(jobId, _ => { });

    /// <summary>The host its webhooks go to: one per tenant, so that tests can tell them apart.</summary>
    public string WebhookHost => $"t{id:N}.invalid";

    /// <summary>Sets the tenant's webhook and returns its secret.</summary>
    public async Task<string> SetWebhookAsync()
    {
        using var db = VisionPostgresFixture.CreateContext(connectionString);
        return (await WebhookService.SetAsync(db, id, $"https://{WebhookHost}/vision?token=in-the-query", TestContext.Current.CancellationToken))!;
    }

    public async Task<T> WebhookAsync<T>(Func<VisionDbContext, Guid, Task<T>> change)
    {
        using var db = VisionPostgresFixture.CreateContext(connectionString);
        return await change(db, id);
    }

    public Task<List<WebhookDelivery>> DeliveriesAsync() =>
        InDatabaseAsync(db => db.WebhookDeliveries.AsNoTracking().OrderBy(d => d.CreatedAtUtc).ThenBy(d => d.Id).ToListAsync());

    public Task<int> CountJobsAsync() => InDatabaseAsync(db => db.Jobs.CountAsync());

    private async Task<ApiResponse> SendAsync(HttpRequestMessage message, string path, string method)
    {
        using var response = await client.SendAsync(message, TestContext.Current.CancellationToken);
        var status = (int)response.StatusCode;
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(text.Length > 0, $"{status} with no body from {method} {path}");
        var body = JsonNode.Parse(text)!;
        if (status == 503)
        {
            // Not in the contract: any service may answer it, so only its shape is checked.
            VisionContract.AssertValid("Problem", body);
        }
        else
        {
            var (mediaType, schema) = VisionContract.Response(path, method, status);
            Assert.Equal(mediaType, response.Content.Headers.ContentType?.MediaType);
            VisionContract.AssertValid(schema, body);
        }

        return new ApiResponse(status, body, response.Headers);
    }
}

/// <summary>Hands out made-up URLs, a different one each time, and records what they were for.</summary>
public sealed class FakeMediaStore : IMediaStore
{
    public const string Host = "https://storage.invalid/";

    private int _count;

    public ConcurrentQueue<(string Kind, string ObjectName, string? ContentType, long? SizeBytes, DateTimeOffset? ExpiresAt)> Calls { get; } = new();

    public bool Fails { get; set; }

    public async Task<SignedUpload> SignUploadAsync(string objectName, string contentType, long sizeBytes, DateTimeOffset expiresAt, CancellationToken cancellationToken) =>
        new(
            await NextAsync("upload", objectName, contentType, sizeBytes, expiresAt),
            new Dictionary<string, string> { ["Content-Type"] = contentType, ["x-goog-content-length-range"] = $"{sizeBytes},{sizeBytes}" });

    public Task<string> StartUploadSessionAsync(string objectName, string contentType, long sizeBytes, CancellationToken cancellationToken) =>
        NextAsync("session", objectName, contentType, sizeBytes, null);

    public Task<string> SignPlaybackAsync(string objectName, DateTimeOffset expiresAt, CancellationToken cancellationToken) =>
        NextAsync("playback", objectName, null, null, expiresAt);

    private async Task<string> NextAsync(string kind, string objectName, string? contentType, long? sizeBytes, DateTimeOffset? expiresAt)
    {
        // Long enough for simultaneous requests to overlap here, as real calls would.
        await Task.Delay(20);
        if (Fails)
        {
            throw new HttpRequestException("Cloud Storage is down (test).");
        }

        Calls.Enqueue((kind, objectName, contentType, sizeBytes, expiresAt));
        return $"{Host}{objectName}?{kind}={Interlocked.Increment(ref _count)}";
    }
}
