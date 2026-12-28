using CoachVision.Data.Jobs;

namespace CoachVision.Data.Tests;

public sealed class JobIdsTests
{
    [Fact]
    public void An_id_has_the_contracts_shape_and_starts_with_its_time()
    {
        // The ULID specification's own example time and its encoding.
        var id = JobIds.New(DateTimeOffset.FromUnixTimeMilliseconds(1469918176385));

        Assert.Matches("^job_[0-9A-HJKMNP-TV-Z]{26}$", id);
        Assert.StartsWith("job_01ARYZ6S41", id, StringComparison.Ordinal);
    }

    [Fact]
    public void Ids_made_in_the_same_millisecond_differ()
    {
        var now = DateTimeOffset.UtcNow;

        Assert.Equal(1_000, Enumerable.Range(0, 1_000).Select(_ => JobIds.New(now)).Distinct().Count());
    }
}
