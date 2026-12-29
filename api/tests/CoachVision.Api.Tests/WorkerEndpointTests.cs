using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using CoachVision.Data.Entities;
using CoachVision.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

namespace CoachVision.Api.Tests;

/// <summary>
/// What the worker tells the API (<c>contracts/internal/worker-api</c>), and what the job then
/// reads as; every public read is also checked against the public contract.
/// </summary>
[Collection(VisionDbCollection.Name)]
public sealed class WorkerEndpointTests(VisionPostgresFixture fixture) : IDisposable
{
    private readonly JobsApi _api = new(fixture.RuntimeConnectionString);

    public void Dispose() => _api.Dispose();

    [Fact]
    public async Task An_upload_that_arrived_queues_its_job_and_says_where_the_files_go()
    {
        var (tenant, id, name) = await NewJobAsync("resumable");

        var answer = await _api.ArrivedAsync(name);

        var folder = name[..^"original".Length];
        Assert.True(
            JsonNode.DeepEquals(Example("instruction-analyse", id, folder), answer),
            answer.ToJsonString());
        var read = await tenant.GetAsync(id);
        Assert.Equal(("queued", 3), ((string?)read.Body["status"], (int?)read.Body["marksRemaining"]));
        Assert.Null((await tenant.StoredJobAsync(id)).UploadSessionUrl);
    }

    [Fact]
    public async Task A_queued_job_no_longer_expires_with_its_upload_url()
    {
        var (tenant, id, name) = await NewJobAsync();
        await _api.ArrivedAsync(name);
        await tenant.ChangeJobAsync(id, j => j.UploadExpiresAtUtc = DateTime.UtcNow.AddHours(-1));

        Assert.Equal("queued", (string?)(await tenant.GetAsync(id)).Body["status"]);
    }

    [Fact]
    public async Task An_upload_for_a_job_that_already_failed_is_to_be_discarded()
    {
        var (tenant, id, name) = await NewJobAsync();
        await tenant.ChangeJobAsync(id, j => j.UploadExpiresAtUtc = DateTime.UtcNow.AddHours(-1));
        Assert.Equal("failed", (string?)(await tenant.GetAsync(id)).Body["status"]);

        var answer = await _api.ArrivedAsync(name);

        Assert.True(JsonNode.DeepEquals(Example("instruction-discard", id, name[..^"original".Length]), answer), answer.ToJsonString());
        Assert.Equal("upload_expired", (string?)(await tenant.GetAsync(id)).Body["failure"]!["reason"]);
    }

    [Fact]
    public async Task An_object_that_is_not_a_jobs_own_upload_is_unknown()
    {
        var (_, id, name) = await NewJobAsync();
        var (other, _, _) = await NewJobAsync();
        var tenantId = name.Split('/')[1];

        string[] names =
        [
            "original",
            "tenant/nonsense/subject/sub_7f3c9a12/job/" + id + "/original",
            name.Replace(tenantId, other.Id.ToString()),
            name.Replace("sub_7f3c9a12", "sub_other"),
            name.Replace(id, "job_01JC8YX4D2F7H1K9M3P5Q8S0ZZ"),
            name.Replace("/original", "/playback.mp4"),
            name + "/original",
            name.ToUpperInvariant(),
        ];
        foreach (var wrong in names)
        {
            var answer = await _api.ArrivedAsync(wrong);
            Assert.True(JsonNode.DeepEquals(Example("instruction-unknown"), answer), $"{wrong}: {answer.ToJsonString()}");
        }
    }

    [Fact]
    public async Task A_job_whose_video_was_read_is_processing_and_shows_what_was_read()
    {
        var (tenant, id, name) = await NewJobAsync();
        await _api.ArrivedAsync(name);

        var answer = await _api.ProcessingAsync(name, 9.4);

        Assert.Equal("analyse", (string?)answer["action"]);
        var read = await tenant.GetAsync(id);
        Assert.Equal("processing", (string?)read.Body["status"]);
        Assert.True(JsonNode.DeepEquals(Example("processing")["video"], read.Body["video"]), read.Body.ToJsonString());
    }

    [Theory]
    [InlineData(20, "processing")]
    [InlineData(20.01, "failed")]
    public async Task A_video_longer_than_its_tenants_limit_fails(double durationS, string status)
    {
        var tenant = await _api.NewTenantAsync(l => l.MaxClipLengthSeconds = 20);
        var (id, name) = await CreateAsync(tenant);
        Assert.Equal(20, (int?)(await _api.ArrivedAsync(name))["job"]!["maxClipLengthSeconds"]);

        var answer = await _api.ProcessingAsync(name, durationS);

        Assert.Equal(status == "failed" ? "discard" : "analyse", (string?)answer["action"]);
        var read = await tenant.GetAsync(id);
        Assert.Equal(status, (string?)read.Body["status"]);
        if (status == "failed")
        {
            Assert.True(JsonNode.DeepEquals(
                JsonNode.Parse("""{"reason":"video_too_long","retryable":false,"detail":"The limit is 20 seconds."}"""),
                read.Body["failure"]));
        }
    }

    [Fact]
    public async Task An_analysed_video_completes_its_job_with_results_playback_plate_and_usage()
    {
        var (tenant, id, name) = await ProcessingJobAsync();

        var answer = await _api.AnalysedAsync(name, WorkerCalls.RawOutput(id));

        Assert.Equal("done", (string?)answer["action"]);
        var body = (await tenant.GetAsync(id)).Body;
        Assert.Equal("completed", (string?)body["status"]);
        Assert.NotNull(body["completedAt"]);
        Assert.Equal(["bar_path", "velocity"], body["results"]!.AsObject().Select(r => r.Key).Order());
        Assert.All(body["results"]!.AsObject(), r => Assert.Equal("analysed", (string?)r.Value!["outcome"]));
        Assert.Equal((1080, 1920, "video/mp4"), ((int?)body["playback"]!["width"], (int?)body["playback"]!["height"], (string?)body["playback"]!["contentType"]));
        Assert.Equal((2160, 3840), ((int?)body["video"]!["width"], (int?)body["video"]!["height"]));
        Assert.Equal(("detected", true, 3), ((string?)body["plateSource"], (bool?)body["plateAccepted"], (int?)body["marksRemaining"]));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"t":0,"centre":{"px":400,"py":570},"radiusPx":200}"""), body["plateCircle"]), body["plateCircle"]?.ToJsonString());
        Assert.Equal(
            [("bar_path", 10m), ("velocity", 10m)],
            (await UsageAsync(tenant, id)).Select(u => (u.Feature, u.VideoSeconds)));
    }

    [Fact]
    public async Task A_repeated_outcome_makes_no_second_result()
    {
        var (tenant, id, name) = await ProcessingJobAsync();
        await _api.AnalysedAsync(name, WorkerCalls.RawOutput(id));
        var before = await SnapshotAsync(tenant, id);

        // The same again, another reading of the same video, and a late failure.
        Assert.Equal("done", (string?)(await _api.AnalysedAsync(name, WorkerCalls.RawOutput(id)))["action"]);
        Assert.Equal("done", (string?)(await _api.AnalysedAsync(name, WorkerCalls.RawOutput(id, plate: false)))["action"]);
        Assert.Equal("done", (string?)(await _api.FailedAsync(name, "processing_error"))["action"]);
        Assert.Equal("done", (string?)(await _api.ArrivedAsync(name))["action"]);
        Assert.Equal("done", (string?)(await _api.ProcessingAsync(name, 500))["action"]);

        Assert.Equal(before, await SnapshotAsync(tenant, id));
    }

    [Fact]
    public async Task Outcomes_sent_at_the_same_time_make_one_result()
    {
        var (tenant, id, name) = await ProcessingJobAsync();

        var answers = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => _api.AnalysedAsync(name, WorkerCalls.RawOutput(id))));

        Assert.All(answers, a => Assert.Equal("done", (string?)a["action"]));
        Assert.Equal(2, await tenant.InDatabaseAsync(db => db.Results.CountAsync(r => r.JobId == id)));
        Assert.Equal(2, (await UsageAsync(tenant, id)).Count);
    }

    [Theory]
    [InlineData("video_unreadable", false)]
    [InlineData("processing_error", true)]
    public async Task A_video_with_no_result_fails_its_job_with_the_reason(string reason, bool retryable)
    {
        var (tenant, id, name) = await NewJobAsync();
        await _api.ArrivedAsync(name);

        Assert.Equal("discard", (string?)(await _api.FailedAsync(name, reason))["action"]);

        var body = (await tenant.GetAsync(id)).Body;
        Assert.Equal("failed", (string?)body["status"]);
        Assert.Equal((reason, retryable), ((string?)body["failure"]!["reason"], (bool?)body["failure"]!["retryable"]));
        Assert.NotNull(body["completedAt"]);
        Assert.Empty(await UsageAsync(tenant, id));
        Assert.Equal("discard", (string?)(await _api.AnalysedAsync(name, WorkerCalls.RawOutput(id)))["action"]);
        Assert.Equal("failed", (string?)(await tenant.GetAsync(id)).Body["status"]);
    }

    [Fact]
    public async Task A_plate_whose_reps_disagree_with_the_lifters_is_shown_and_not_accepted()
    {
        var (tenant, id, name) = await ProcessingJobAsync();
        await _api.AnalysedAsync(name, WorkerCalls.RawOutput(id, barReps: 1));

        var body = (await tenant.GetAsync(id)).Body;
        Assert.Equal("bar_track_mismatch", (string?)body["results"]!["velocity"]!["reason"]);
        Assert.Equal(("detected", false), ((string?)body["plateSource"], (bool?)body["plateAccepted"]));
        Assert.NotNull(body["plateCircle"]);
        Assert.Empty(await UsageAsync(tenant, id));
    }

    [Fact]
    public async Task Without_a_plate_the_reps_are_still_counted_and_only_they_are_billed()
    {
        var request = TestTenant.Request();
        request["features"] = new JsonArray("bar_path", "velocity", "rep_count", "verification_checks");
        request.Remove("equipment");
        var (tenant, id, name) = await ProcessingJobAsync(request);

        await _api.AnalysedAsync(name, WorkerCalls.RawOutput(id, plate: false));

        var body = (await tenant.GetAsync(id)).Body;
        Assert.Equal("plates_not_found", (string?)body["results"]!["bar_path"]!["reason"]);
        Assert.Equal(2, (int?)body["results"]!["rep_count"]!["count"]);
        Assert.Null(body["plateSource"]);
        Assert.Null(body["plateAccepted"]);
        Assert.Null(body["plateCircle"]);
        Assert.Equal(["rep_count", "verification_checks"], (await UsageAsync(tenant, id)).Select(u => u.Feature));
    }

    [Theory]
    [InlineData("deadlift", "velocity")]
    [InlineData("squat", "rep_count")]
    public async Task No_plate_is_shown_for_another_lift_or_when_neither_bar_feature_was_asked_for(string lift, string feature)
    {
        var request = TestTenant.Request();
        (request["lift"], request["features"]) = (lift, new JsonArray(feature));
        var (tenant, id, name) = await ProcessingJobAsync(request);

        await _api.AnalysedAsync(name, WorkerCalls.RawOutput(id));

        var body = (await tenant.GetAsync(id)).Body;
        Assert.Equal("completed", (string?)body["status"]);
        Assert.Null(body["plateSource"]);
        Assert.Equal([feature], body["results"]!.AsObject().Select(r => r.Key));
    }

    [Fact]
    public async Task The_raw_output_of_the_longest_and_fastest_video_fits()
    {
        var (_, id, name) = await ProcessingJobAsync();
        Assert.Equal("done", (string?)(await _api.AnalysedAsync(name, WorkerCalls.RawOutput(id, frames: 3660)))["action"]);
    }

    [Fact]
    public async Task A_call_that_makes_no_sense_is_refused_and_changes_nothing()
    {
        var (tenant, id, name) = await ProcessingJobAsync();
        var before = await SnapshotAsync(tenant, id);
        var rawOutput = JsonSerializer.Serialize(WorkerCalls.RawOutput(id, frames: 3), JsonSerializerOptions.Web);

        (string Call, string Body)[] calls =
        [
            ("arrived", "not json"),
            ("arrived", "{}"),
            ("arrived", """{"object":null}"""),
            ("processing", $$"""{"object":"{{name}}"}"""),
            ("processing", $$"""{"object":"{{name}}","video":{"durationS":0,"frameRate":30,"width":1080,"height":1920} }"""),
            ("processing", $$"""{"object":"{{name}}","video":{"durationS":5,"frameRate":30,"width":0,"height":1920} }"""),
            ("outcome", $$"""{"object":"{{name}}"}"""),
            ("outcome", $$"""{"object":"{{name}}","failure":"upload_expired"}"""),
            ("outcome", $$"""{"object":"{{name}}","rawOutput":{} }"""),
            ("outcome", $$"""{"object":"{{name}}","failure":"processing_error","rawOutput":{{rawOutput}} }"""),
            ("outcome", $$"""{"object":"{{name}}","rawOutput":{{rawOutput.Replace(id, "job_01JC8YX4D2F7H1K9M3P5Q8S0ZZ")}} }"""),
            ("outcome", $$"""{"object":"{{name}}","rawOutput":{{rawOutput.Replace("\"schemaVersion\":\"1.0\"", "\"schemaVersion\":\"2.0\"")}} }"""),
        ];
        foreach (var (call, body) in calls)
        {
            Assert.Equal((call, body, HttpStatusCode.BadRequest), (call, body, (await _api.WorkerPostAsync(call, body)).Status));
        }

        Assert.Equal(before, await SnapshotAsync(tenant, id));
    }

    [Fact]
    public async Task Only_the_workers_own_identity_is_let_in()
    {
        var (tenant, id, name) = await NewJobAsync();
        var body = new JsonObject { ["object"] = name }.ToJsonString();
        using var otherKey = RSA.Create(2048);

        (string Token, HttpStatusCode Status)[] calls =
        [
            ("", HttpStatusCode.Unauthorized),
            ("cv_live_nonsense", HttpStatusCode.Unauthorized),
            (WorkerCalls.Token(audience: "https://another-service.invalid"), HttpStatusCode.Unauthorized),
            (WorkerCalls.Token(issuer: "https://issuer.invalid"), HttpStatusCode.Unauthorized),
            (WorkerCalls.Token(expiresInMinutes: -10), HttpStatusCode.Unauthorized),
            (WorkerCalls.Token(key: new RsaSecurityKey(otherKey) { KeyId = "test" }), HttpStatusCode.Unauthorized),
            (WorkerCalls.Token(email: "someone-else@vision-test.iam.gserviceaccount.com"), HttpStatusCode.Forbidden),
            (WorkerCalls.Token(verified: false), HttpStatusCode.Forbidden),
            (WorkerCalls.Token(email: null), HttpStatusCode.Forbidden),
        ];
        foreach (var (call, index) in calls.Select((c, i) => (c, i)))
        {
            Assert.Equal((index, call.Status), (index, (await _api.WorkerPostAsync("arrived", body, call.Token)).Status));
        }

        Assert.Equal("awaiting_upload", (await tenant.StoredJobAsync(id)).Status);
    }

    [Theory]
    [InlineData("Vision:WorkerAudience", HttpStatusCode.Unauthorized)]
    [InlineData("Vision:WorkerIdentity", HttpStatusCode.Forbidden)]
    public async Task Nobody_is_let_in_while_a_setting_is_missing(string setting, HttpStatusCode expected)
    {
        await using var api = _api.WithWebHostBuilder(builder => builder.UseSetting(setting, ""));
        using var client = api.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", WorkerCalls.Token());

        using var response = await client.PostAsync("/internal/worker/arrived", new StringContent("""{"object":"x"}"""), TestContext.Current.CancellationToken);

        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task The_workers_token_opens_nothing_in_the_public_api()
    {
        using var client = _api.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", WorkerCalls.Token());
        using var response = await client.GetAsync("/v1/jobs/job_01JC8YX4D2F7H1K9M3P5Q8S0ZZ", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task The_worker_is_not_held_back_by_the_limit_for_callers_without_a_key()
    {
        for (var i = 0; i < 40; i++)
        {
            await _api.ArrivedAsync("tenant/none");
        }
    }

    [Theory]
    [InlineData("queued", 4, "failed")]
    [InlineData("processing", 4, "failed")]
    [InlineData("queued", 2, "queued")]
    [InlineData("processing", 2, "processing")]
    public async Task A_job_nothing_has_happened_to_for_hours_fails_and_can_be_sent_again(string status, int hours, string expected)
    {
        var tenant = await _api.NewTenantAsync(l => l.ConcurrentJobsLimit = 1);
        var (id, _) = await CreateAsync(tenant);
        await tenant.ChangeJobAsync(id, j => (j.Status, j.UpdatedAtUtc) = (status, DateTime.UtcNow.AddHours(-hours)));

        // It gives its place back to the next job as well.
        Assert.Equal(expected == "failed" ? 201 : 429, (await tenant.CreateAsync()).Status);
        var body = (await tenant.GetAsync(id)).Body;
        Assert.Equal(expected, (string?)body["status"]);
        if (expected == "failed")
        {
            Assert.Equal(("processing_error", true), ((string?)body["failure"]!["reason"], (bool?)body["failure"]!["retryable"]));
        }
    }

    private static JsonNode Example(string name, string? id = null, string? folder = null)
    {
        var text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "worker-api", name + ".json"));
        var exampleFolder = "tenant/0f8fad5b-d9cb-469f-a165-70867728950e/subject/sub_7f3c9a12/job/job_01JC8YX4D2F7H1K9M3P5Q8S0TV/";
        if (id is not null)
        {
            text = text.Replace(exampleFolder, folder).Replace("job_01JC8YX4D2F7H1K9M3P5Q8S0TV", id);
        }

        return JsonNode.Parse(text)!;
    }

    private static async Task<(string Id, string ObjectName)> CreateAsync(TestTenant tenant, JsonObject? request = null)
    {
        var created = await tenant.CreateAsync(request);
        Assert.Equal(201, created.Status);
        return (created.Id, $"tenant/{tenant.Id}/subject/sub_7f3c9a12/job/{created.Id}/original");
    }

    private async Task<(TestTenant Tenant, string Id, string ObjectName)> NewJobAsync(string uploadMode = "single")
    {
        var tenant = await _api.NewTenantAsync();
        var (id, name) = await CreateAsync(tenant, TestTenant.Request(uploadMode));
        return (tenant, id, name);
    }

    private async Task<(TestTenant Tenant, string Id, string ObjectName)> ProcessingJobAsync(JsonObject? request = null)
    {
        var tenant = await _api.NewTenantAsync();
        var (id, name) = await CreateAsync(tenant, request);
        await _api.ArrivedAsync(name);
        await _api.ProcessingAsync(name);
        return (tenant, id, name);
    }

    private static Task<List<UsageRecord>> UsageAsync(TestTenant tenant, string jobId) =>
        tenant.InDatabaseAsync(db => db.Usage.AsNoTracking().Where(u => u.JobId == jobId).OrderBy(u => u.Feature).ToListAsync());

    /// <summary>Everything stored for a job, to compare before and after.</summary>
    private static async Task<string> SnapshotAsync(TestTenant tenant, string jobId) => JsonSerializer.Serialize(new
    {
        Job = await tenant.StoredJobAsync(jobId),
        Results = await tenant.InDatabaseAsync(db => db.Results.AsNoTracking().Where(r => r.JobId == jobId).OrderBy(r => r.Feature).ToListAsync()),
        Usage = await UsageAsync(tenant, jobId),
    });
}
