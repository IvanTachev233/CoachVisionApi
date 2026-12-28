using System.Text.Json.Nodes;
using CoachVision.Api.Tests.Contract;
using CoachVision.TestSupport;

namespace CoachVision.Api.Tests;

/// <summary>
/// <c>POST /v1/jobs</c> through the real pipeline and database. Every response is also checked
/// against the contract's schema for its status (<see cref="TestTenant"/>).
/// </summary>
[Collection(VisionDbCollection.Name)]
public sealed class CreateJobTests(VisionPostgresFixture fixture) : IDisposable
{
    private const string Key = "request-0001";

    private readonly JobsApi _api = new(fixture.RuntimeConnectionString);

    public void Dispose() => _api.Dispose();

    [Fact]
    public async Task A_single_upload_is_bound_to_the_declared_type_and_size_for_15_minutes()
    {
        var tenant = await _api.NewTenantAsync();

        var created = await tenant.CreateAsync();

        Assert.Equal(201, created.Status);
        Assert.Equal($"/v1/jobs/{created.Id}", created.Headers.Location?.OriginalString);
        Assert.Equal("awaiting_upload", (string?)created.Body["status"]);
        Assert.Equal("set_48213", (string?)created.Body["clientReference"]);
        Assert.Equal(450, (int?)created.Body["equipment"]!["plateDiameterMm"]);
        Assert.Null(created.Body["marksRemaining"]);
        var upload = created.Body["upload"]!;
        Assert.Equal("single", (string?)upload["mode"]);
        Assert.Equal("video/mp4", (string?)upload["headers"]!["Content-Type"]);
        AssertExpiresIn(TimeSpan.FromMinutes(15), upload);

        var call = Assert.Single(_api.Media.Calls);
        Assert.Equal(
            ("upload", $"tenant/{tenant.Id}/subject/sub_7f3c9a12/job/{created.Id}/original", "video/mp4", 18_874_368L),
            (call.Kind, call.ObjectName, call.ContentType, call.SizeBytes));
        Assert.Equal((DateTimeOffset)upload["expiresAt"]!, call.ExpiresAt);
    }

    [Fact]
    public async Task A_resumable_upload_gets_a_session_for_24_hours()
    {
        var tenant = await _api.NewTenantAsync();

        var created = await tenant.CreateAsync(TestTenant.Request("resumable"));

        Assert.Equal(201, created.Status);
        var upload = created.Body["upload"]!;
        Assert.Equal("resumable", (string?)upload["mode"]);
        Assert.Equal(262_144, (int?)upload["chunkMultipleBytes"]);
        AssertExpiresIn(TimeSpan.FromHours(24), upload);
        var call = Assert.Single(_api.Media.Calls);
        Assert.Equal(("session", "video/mp4", 18_874_368L), (call.Kind, call.ContentType, call.SizeBytes));
    }

    [Theory]
    [InlineData("""not json""", null)]
    [InlineData("""[]""", null)]
    [InlineData("""{"lift":"squat","lift":"other","features":["velocity"],"subjectId":"s","trainingAllowed":true,"video":{"contentType":"video/mp4","sizeBytes":1}}""", null)]
    [InlineData("""{"features":["velocity"],"subjectId":"s","trainingAllowed":true,"video":{"contentType":"video/mp4","sizeBytes":1}}""", "/lift")]
    [InlineData("""{"lift":"curl","features":["velocity"],"subjectId":"s","trainingAllowed":true,"video":{"contentType":"video/mp4","sizeBytes":1}}""", "/lift")]
    [InlineData("""{"lift":"squat","features":[],"subjectId":"s","trainingAllowed":true,"video":{"contentType":"video/mp4","sizeBytes":1}}""", "/features")]
    [InlineData("""{"lift":"squat","features":["velocity","tempo"],"subjectId":"s","trainingAllowed":true,"video":{"contentType":"video/mp4","sizeBytes":1}}""", "/features/1")]
    [InlineData("""{"lift":"squat","features":["velocity","velocity"],"subjectId":"s","trainingAllowed":true,"video":{"contentType":"video/mp4","sizeBytes":1}}""", "/features/1")]
    [InlineData("""{"lift":"squat","features":["velocity"],"subjectId":"a@b","trainingAllowed":true,"video":{"contentType":"video/mp4","sizeBytes":1}}""", "/subjectId")]
    [InlineData("""{"lift":"squat","features":["velocity"],"subjectId":"","trainingAllowed":true,"video":{"contentType":"video/mp4","sizeBytes":1}}""", "/subjectId")]
    [InlineData("""{"lift":"squat","features":["velocity"],"subjectId":"s","video":{"contentType":"video/mp4","sizeBytes":1}}""", "/trainingAllowed")]
    [InlineData("""{"lift":"squat","features":["velocity"],"subjectId":"s","trainingAllowed":"yes","video":{"contentType":"video/mp4","sizeBytes":1}}""", "/trainingAllowed")]
    [InlineData("""{"lift":"squat","features":["velocity"],"subjectId":"s","trainingAllowed":true}""", "/video")]
    [InlineData("""{"lift":"squat","features":["velocity"],"subjectId":"s","trainingAllowed":true,"video":{"sizeBytes":1}}""", "/video/contentType")]
    [InlineData("""{"lift":"squat","features":["velocity"],"subjectId":"s","trainingAllowed":true,"video":{"contentType":"video/mp4","sizeBytes":0}}""", "/video/sizeBytes")]
    [InlineData("""{"lift":"squat","features":["velocity"],"subjectId":"s","trainingAllowed":true,"video":{"contentType":"video/mp4","sizeBytes":1.5}}""", "/video/sizeBytes")]
    [InlineData("""{"lift":"squat","features":["velocity"],"subjectId":"s","trainingAllowed":true,"video":{"contentType":"video/mp4","sizeBytes":1,"uploadMode":"ftp"}}""", "/video/uploadMode")]
    [InlineData("""{"lift":"squat","features":["velocity"],"subjectId":"s","trainingAllowed":true,"video":{"contentType":"video/mp4","sizeBytes":1,"name":"me.mp4"}}""", "/video/name")]
    [InlineData("""{"lift":"squat","features":["velocity"],"subjectId":"s","trainingAllowed":true,"equipment":{"plateDiameterMm":199},"video":{"contentType":"video/mp4","sizeBytes":1}}""", "/equipment/plateDiameterMm")]
    [InlineData("""{"lift":"squat","features":["velocity"],"subjectId":"s","trainingAllowed":true,"clientReference":"a b","video":{"contentType":"video/mp4","sizeBytes":1}}""", "/clientReference")]
    [InlineData("""{"lift":"squat","features":["velocity"],"subjectId":"s","trainingAllowed":true,"email":"x","video":{"contentType":"video/mp4","sizeBytes":1}}""", "/email")]
    public async Task A_malformed_request_is_400_and_names_the_field(string body, string? pointer)
    {
        var tenant = await _api.NewTenantAsync();

        var refused = await tenant.PostAsync(body);

        Assert.Equal((400, "invalid_request"), (refused.Status, refused.Code));
        Assert.Equal(pointer, (string?)refused.Body["errors"]?[0]?["pointer"]);
        Assert.Equal(0, await tenant.CountJobsAsync());
        if (pointer is not null)
        {
            // The contract refuses it too: the endpoint is no stricter here than its description.
            Assert.NotEmpty(VisionContract.Validate("CreateJobRequest", JsonNode.Parse(body)));
        }
    }

    [Fact]
    public async Task A_subject_ending_in_a_line_break_is_400()
    {
        // A pattern ending in $ lets one through in .NET.
        var tenant = await _api.NewTenantAsync();
        var request = TestTenant.Request();
        request["subjectId"] = "sub_1\n";

        Assert.Equal(400, (await tenant.CreateAsync(request)).Status);
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    public async Task A_subject_that_is_a_path_step_is_400(string subjectId)
    {
        // It is part of the video's path, and HTTP clients rewrite such a URL before sending it.
        var tenant = await _api.NewTenantAsync();
        var request = TestTenant.Request();
        request["subjectId"] = subjectId;

        Assert.Equal(400, (await tenant.CreateAsync(request)).Status);
    }

    [Fact]
    public async Task A_type_Vision_doesnt_read_is_422()
    {
        var tenant = await _api.NewTenantAsync();
        var request = TestTenant.Request();
        request["video"]!["contentType"] = "video/webm";

        var refused = await tenant.CreateAsync(request);

        Assert.Equal((422, "unsupported_video"), (refused.Status, refused.Code));
    }

    [Theory]
    [InlineData(209_715_200)]
    [InlineData(1_000)]
    public async Task A_video_at_the_tenants_limit_is_accepted_and_one_byte_more_is_413(long limit)
    {
        var tenant = await _api.NewTenantAsync(l => l.MaxClipSizeBytes = limit);
        var request = TestTenant.Request();
        request["video"]!["sizeBytes"] = limit;
        Assert.Equal(201, (await tenant.CreateAsync(request)).Status);

        request["video"]!["sizeBytes"] = limit + 1;
        var refused = await tenant.CreateAsync(request);

        Assert.Equal((413, "video_too_large"), (refused.Status, refused.Code));
        Assert.Equal(1, await tenant.CountJobsAsync());
    }

    [Fact]
    public async Task Simultaneous_requests_never_pass_the_concurrent_jobs_limit()
    {
        var tenant = await _api.NewTenantAsync(l => l.ConcurrentJobsLimit = 2);

        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => tenant.CreateAsync()));

        Assert.Equal(2, responses.Count(r => r.Status == 201));
        Assert.All(responses.Where(r => r.Status != 201), r =>
        {
            Assert.Equal((429, "rate_limited"), (r.Status, r.Code));
            Assert.NotNull(r.Headers.RetryAfter);
        });
        Assert.Equal(2, await tenant.CountJobsAsync());
    }

    [Fact]
    public async Task An_upload_that_never_came_frees_its_place()
    {
        var tenant = await _api.NewTenantAsync(l => l.ConcurrentJobsLimit = 1);
        var first = await tenant.CreateAsync();
        Assert.Equal(429, (await tenant.CreateAsync()).Status);

        await tenant.ChangeJobAsync(first.Id, j => j.UploadExpiresAtUtc = DateTime.UtcNow.AddHours(-1));

        Assert.Equal(201, (await tenant.CreateAsync()).Status);
        Assert.Equal("failed", (await tenant.StoredJobAsync(first.Id)).Status);
    }

    [Fact]
    public async Task The_same_key_and_body_return_the_same_job_with_a_fresh_single_url()
    {
        var tenant = await _api.NewTenantAsync();
        var first = await tenant.CreateAsync(key: Key);
        await tenant.ChangeJobAsync(first.Id, j => j.UploadExpiresAtUtc = DateTime.UtcNow.AddMinutes(1));

        var second = await tenant.CreateAsync(key: Key);

        Assert.Equal((201, first.Id), (second.Status, second.Id));
        Assert.NotEqual((string?)first.Body["upload"]!["url"], (string?)second.Body["upload"]!["url"]);
        AssertExpiresIn(TimeSpan.FromMinutes(15), second.Body["upload"]!);
        Assert.Equal(1, await tenant.CountJobsAsync());
        // The job waits as long as its newest URL works.
        var stored = await tenant.StoredJobAsync(first.Id);
        Assert.Equal((DateTimeOffset)second.Body["upload"]!["expiresAt"]!, new DateTimeOffset(stored.UploadExpiresAtUtc!.Value));
    }

    [Fact]
    public async Task The_same_key_returns_the_same_session_for_a_resumable_upload()
    {
        var tenant = await _api.NewTenantAsync();
        var first = await tenant.CreateAsync(TestTenant.Request("resumable"), Key);

        var second = await tenant.CreateAsync(TestTenant.Request("resumable"), Key);

        Assert.Equal((201, first.Id), (second.Status, second.Id));
        Assert.True(JsonNode.DeepEquals(first.Body["upload"], second.Body["upload"]));
        Assert.Single(_api.Media.Calls);
    }

    [Fact]
    public async Task Property_order_and_spelled_out_defaults_dont_make_it_another_body()
    {
        var tenant = await _api.NewTenantAsync();
        var first = await tenant.PostAsync("""{"lift":"squat","features":["velocity"],"subjectId":"s","trainingAllowed":true,"video":{"contentType":"video/mp4","sizeBytes":1}}""", Key);

        var second = await tenant.PostAsync("""{"video":{"uploadMode":"single","sizeBytes":1,"contentType":"video/mp4"},"trainingAllowed":true,"subjectId":"s","features":["velocity"],"lift":"squat"}""", Key);

        Assert.Equal((201, first.Id), (second.Status, second.Id));
    }

    [Theory]
    [InlineData("resumable")]
    [InlineData("single")]
    public async Task Simultaneous_retries_make_one_job_and_agree_on_it(string mode)
    {
        var tenant = await _api.NewTenantAsync();

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => tenant.CreateAsync(TestTenant.Request(mode), Key)));

        Assert.All(responses, r => Assert.Equal((201, responses[0].Id), (r.Status, r.Id)));
        Assert.Equal(1, await tenant.CountJobsAsync());
        if (mode == "resumable")
        {
            Assert.Single(responses.Select(r => (string?)r.Body["upload"]!["url"]).Distinct());
        }
    }

    [Fact]
    public async Task The_same_key_with_another_body_is_409()
    {
        var tenant = await _api.NewTenantAsync();
        await tenant.CreateAsync(key: Key);
        var other = TestTenant.Request();
        other["trainingAllowed"] = true;

        var refused = await tenant.CreateAsync(other, Key);

        Assert.Equal((409, "idempotency_conflict"), (refused.Status, refused.Code));
        Assert.Equal(1, await tenant.CountJobsAsync());
    }

    [Fact]
    public async Task A_retry_is_not_refused_by_the_limit_its_own_job_reached()
    {
        var tenant = await _api.NewTenantAsync(l => l.ConcurrentJobsLimit = 1);
        var first = await tenant.CreateAsync(key: Key);

        var second = await tenant.CreateAsync(key: Key);

        Assert.Equal((201, first.Id), (second.Status, second.Id));
    }

    [Fact]
    public async Task A_retry_after_the_video_arrived_is_200_with_the_job_and_no_upload()
    {
        var tenant = await _api.NewTenantAsync();
        var first = await tenant.CreateAsync(key: Key);
        await tenant.ChangeJobAsync(first.Id, j => j.Status = "queued");

        var second = await tenant.CreateAsync(key: Key);

        Assert.Equal((200, first.Id, "queued"), (second.Status, second.Id, (string?)second.Body["status"]));
        Assert.Null(second.Body["upload"]);
    }

    [Fact]
    public async Task A_key_can_be_used_again_after_24_hours()
    {
        var tenant = await _api.NewTenantAsync();
        var first = await tenant.CreateAsync(key: Key);
        await tenant.ChangeJobAsync(first.Id, j => j.CreatedAtUtc = DateTime.UtcNow.AddHours(-25));

        var second = await tenant.CreateAsync(key: Key);

        Assert.Equal(201, second.Status);
        Assert.NotEqual(first.Id, second.Id);
    }

    [Fact]
    public async Task Two_tenants_can_use_the_same_key()
    {
        var a = await _api.NewTenantAsync();
        var b = await _api.NewTenantAsync();
        var first = await a.CreateAsync(key: Key);

        var second = await b.CreateAsync(key: Key);

        Assert.Equal(201, second.Status);
        Assert.NotEqual(first.Id, second.Id);
    }

    [Theory]
    [InlineData("short")]
    [InlineData("has a space in it")]
    public async Task A_malformed_key_is_400(string key)
    {
        var tenant = await _api.NewTenantAsync();

        Assert.Equal(400, (await tenant.CreateAsync(key: key)).Status);
    }

    [Theory]
    [InlineData("single")]
    [InlineData("resumable")]
    public async Task When_storage_fails_it_is_503_and_no_job_holds_a_place(string mode)
    {
        var tenant = await _api.NewTenantAsync();
        _api.Media.Fails = true;

        Assert.Equal(503, (await tenant.CreateAsync(TestTenant.Request(mode))).Status);

        Assert.Equal(0, await tenant.CountJobsAsync());
    }

    [Theory]
    [InlineData("single", 15)]
    [InlineData("resumable", 24 * 60)]
    public async Task A_retry_with_the_key_after_storage_failed_gets_its_upload(string mode, int minutes)
    {
        var tenant = await _api.NewTenantAsync();
        _api.Media.Fails = true;
        Assert.Equal(503, (await tenant.CreateAsync(TestTenant.Request(mode), Key)).Status);
        _api.Media.Fails = false;

        var retry = await tenant.CreateAsync(TestTenant.Request(mode), Key);

        Assert.Equal(201, retry.Status);
        AssertExpiresIn(TimeSpan.FromMinutes(minutes), retry.Body["upload"]!);
        Assert.Equal(1, await tenant.CountJobsAsync());
    }

    private static void AssertExpiresIn(TimeSpan expected, JsonNode upload) =>
        Assert.InRange((DateTimeOffset)upload["expiresAt"]! - DateTimeOffset.UtcNow, expected - TimeSpan.FromSeconds(30), expected);
}
