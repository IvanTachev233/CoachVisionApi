using System.Globalization;
using System.Text.Json.Nodes;
using CoachVision.Api.Tests.Contract;
using CoachVision.Data.Entities;
using CoachVision.TestSupport;

namespace CoachVision.Api.Tests;

/// <summary><c>GET /v1/jobs/{jobId}</c>; each response is also checked against the contract's schema.</summary>
[Collection(VisionDbCollection.Name)]
public sealed class GetJobTests(VisionPostgresFixture fixture) : IDisposable
{
    private readonly JobsApi _api = new(fixture.RuntimeConnectionString);

    public void Dispose() => _api.Dispose();

    [Theory]
    [InlineData("CompletedJob")]
    [InlineData("UnanalysableJob")]
    [InlineData("MarkedJob")]
    [InlineData("BarTrackMismatchJob")]
    [InlineData("MarkedPlatesNotFoundJob")]
    [InlineData("FailedJob")]
    public async Task A_stored_job_reads_as_the_contracts_example(string example)
    {
        var tenant = await _api.NewTenantAsync();
        var expected = await StoreExampleAsync(tenant, example);

        var read = await tenant.GetAsync((string)expected["id"]!);

        Assert.Equal(200, read.Status);
        if (expected["playback"] is JsonObject playback)
        {
            var actual = read.Body["playback"]!;
            Assert.StartsWith(FakeMediaStore.Host, (string)actual["url"]!, StringComparison.Ordinal);
            Assert.InRange((DateTimeOffset)actual["expiresAt"]! - DateTimeOffset.UtcNow, TimeSpan.FromMinutes(14.5), TimeSpan.FromMinutes(15));
            playback["url"] = actual["url"]!.DeepClone();
            playback["expiresAt"] = actual["expiresAt"]!.DeepClone();
        }

        Assert.True(JsonNode.DeepEquals(expected, read.Body), $"Expected\n{expected.ToJsonString()}\ngot\n{read.Body.ToJsonString()}");
    }

    [Fact]
    public async Task A_new_job_reads_back_without_its_upload_url()
    {
        var tenant = await _api.NewTenantAsync();
        var created = await tenant.CreateAsync();

        var read = await tenant.GetAsync(created.Id);

        Assert.Equal(200, read.Status);
        var expected = created.Body.AsObject();
        expected.Remove("upload");
        Assert.True(JsonNode.DeepEquals(expected, read.Body));
    }

    [Theory]
    [InlineData("queued")]
    [InlineData("processing")]
    public async Task A_job_whose_video_arrived_has_its_marks_left(string status)
    {
        var tenant = await _api.NewTenantAsync();
        var created = await tenant.CreateAsync();
        await tenant.ChangeJobAsync(created.Id, j => j.Status = status);

        Assert.Equal(3, (int?)(await tenant.GetAsync(created.Id)).Body["marksRemaining"]);
    }

    [Fact]
    public async Task Every_read_signs_a_new_playback_url_for_the_jobs_own_video()
    {
        var tenant = await _api.NewTenantAsync();
        var job = await StoreExampleAsync(tenant, "CompletedJob");

        var first = await tenant.GetAsync((string)job["id"]!);
        var second = await tenant.GetAsync((string)job["id"]!);

        Assert.NotEqual((string?)first.Body["playback"]!["url"], (string?)second.Body["playback"]!["url"]);
        Assert.All(_api.Media.Calls, c => Assert.Equal(
            ("playback", $"tenant/{tenant.Id}/subject/{job["subjectId"]}/job/{job["id"]}/playback.mp4"),
            (c.Kind, c.ObjectName)));
    }

    [Fact]
    public async Task Another_tenants_job_an_unknown_one_and_a_malformed_id_look_the_same()
    {
        var owner = await _api.NewTenantAsync();
        var other = await _api.NewTenantAsync();
        var created = await owner.CreateAsync();

        var foreign = await other.GetAsync(created.Id);
        var unknown = await other.GetAsync("job_01JC8YX4D2F7H1K9M3P5Q8S0ZZ");
        var malformed = await other.GetAsync("nonsense");

        Assert.Equal((404, "not_found"), (foreign.Status, foreign.Code));
        Assert.True(JsonNode.DeepEquals(foreign.Body, unknown.Body));
        Assert.True(JsonNode.DeepEquals(foreign.Body, malformed.Body));
        Assert.Equal(200, (await owner.GetAsync(created.Id)).Status);
    }

    [Fact]
    public async Task An_upload_that_never_came_reads_as_failed_and_its_session_url_is_dropped()
    {
        var tenant = await _api.NewTenantAsync();
        var created = await tenant.CreateAsync(TestTenant.Request("resumable"));
        await tenant.ChangeJobAsync(created.Id, j => j.UploadExpiresAtUtc = DateTime.UtcNow.AddHours(-1));

        var read = await tenant.GetAsync(created.Id);

        Assert.Equal("failed", (string?)read.Body["status"]);
        Assert.Equal("upload_expired", (string?)read.Body["failure"]!["reason"]);
        Assert.True((bool?)read.Body["failure"]!["retryable"]);
        Assert.NotNull(read.Body["completedAt"]);
        Assert.Null((await tenant.StoredJobAsync(created.Id)).UploadSessionUrl);
    }

    [Fact]
    public async Task An_upload_that_only_just_expired_may_still_be_on_its_way_through_the_queue()
    {
        var tenant = await _api.NewTenantAsync();
        var created = await tenant.CreateAsync();
        await tenant.ChangeJobAsync(created.Id, j => j.UploadExpiresAtUtc = DateTime.UtcNow.AddMinutes(-1));

        Assert.Equal("awaiting_upload", (string?)(await tenant.GetAsync(created.Id)).Body["status"]);
    }

    [Fact]
    public async Task A_job_whose_video_arrived_never_expires()
    {
        var tenant = await _api.NewTenantAsync();
        var created = await tenant.CreateAsync();
        await tenant.ChangeJobAsync(created.Id, j => (j.Status, j.UploadExpiresAtUtc) = ("processing", DateTime.UtcNow.AddHours(-1)));

        Assert.Equal("processing", (string?)(await tenant.GetAsync(created.Id)).Body["status"]);
    }

    [Fact]
    public async Task A_completed_job_is_503_when_its_video_cant_be_signed()
    {
        var tenant = await _api.NewTenantAsync();
        var job = await StoreExampleAsync(tenant, "CompletedJob");
        _api.Media.Fails = true;

        Assert.Equal(503, (await tenant.GetAsync((string)job["id"]!)).Status);
    }

    /// <summary>Writes the rows one of the contract's example jobs is stored as, under an id of its own.</summary>
    private static async Task<JsonObject> StoreExampleAsync(TestTenant tenant, string example)
    {
        var json = VisionContract.Example(example).AsObject();
        json["id"] = "job_" + Convert.ToHexString(Guid.NewGuid().ToByteArray())[..26];
        await tenant.InDatabaseAsync(async db =>
        {
            db.Jobs.Add(new Job
            {
                Id = (string)json["id"]!,
                TenantId = tenant.Id,
                Status = (string)json["status"]!,
                SchemaVersion = (string)json["schemaVersion"]!,
                Lift = (string)json["lift"]!,
                Features = [.. json["features"]!.AsArray().Select(f => (string)f!)],
                SubjectId = (string)json["subjectId"]!,
                TrainingAllowed = (bool)json["trainingAllowed"]!,
                ClientReference = (string?)json["clientReference"],
                CreatedAtUtc = Time(json["createdAt"])!.Value,
                UpdatedAtUtc = Time(json["updatedAt"])!.Value,
                CompletedAtUtc = Time(json["completedAt"]),
                EquipmentJson = json["equipment"]?.ToJsonString(),
                VideoInfoJson = json["video"]?.ToJsonString(),
                FailureJson = json["failure"]?.ToJsonString(),
                RenditionJson = json["playback"] is { } playback ? Pick(playback, "contentType", "width", "height") : null,
                PlateJson = json["plateSource"] is null ? null : Pick(json, "plateSource", "plateAccepted", "plateCircle"),
                MarksUsed = json["marksRemaining"] is { } left ? Job.MaxMarks - (int)left : 0,
            });
            await db.SaveChangesAsync();
            foreach (var (feature, result) in json["results"]?.AsObject() ?? [])
            {
                db.Results.Add(new JobResult
                {
                    TenantId = tenant.Id,
                    JobId = (string)json["id"]!,
                    Feature = feature,
                    PayloadJson = result!.ToJsonString(),
                    CreatedAtUtc = DateTime.UtcNow,
                });
            }

            return 0;
        });
        return json;
    }

    private static string Pick(JsonNode from, params string[] names) =>
        new JsonObject(names.Select(n => KeyValuePair.Create(n, from[n]?.DeepClone()))).ToJsonString();

    private static DateTime? Time(JsonNode? value) =>
        value is null ? null : DateTime.Parse((string)value!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);
}
