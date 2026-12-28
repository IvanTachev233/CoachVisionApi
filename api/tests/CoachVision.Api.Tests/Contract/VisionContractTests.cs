using System.Text.Json.Nodes;

namespace CoachVision.Api.Tests.Contract;

/// <summary>The checker itself: it accepts the contract's own examples and refuses broken ones.</summary>
public sealed class VisionContractTests
{
    [Theory]
    [InlineData("CreatedJob", "CreatedJob")]
    [InlineData("CreatedJob", "CreatedJobResumable")]
    [InlineData("Job", "CompletedJob")]
    [InlineData("Job", "UnanalysableJob")]
    [InlineData("Job", "MarkedJob")]
    [InlineData("Job", "BarTrackMismatchJob")]
    [InlineData("Job", "MarkedPlatesNotFoundJob")]
    [InlineData("Job", "FailedJob")]
    public void The_contracts_own_examples_are_valid(string schema, string example) =>
        VisionContract.AssertValid(schema, VisionContract.Example(example));

    [Fact]
    public void A_missing_field_a_wrong_type_and_an_unknown_status_are_each_found()
    {
        var job = VisionContract.Example("CompletedJob").AsObject();
        job.Remove("lift");
        job["trainingAllowed"] = "no";
        job["status"] = "done";

        var errors = VisionContract.Validate("Job", job);

        Assert.Equal(3, errors.Count);
        Assert.Contains(errors, e => e.StartsWith("/lift:", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("/trainingAllowed:", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("/status:", StringComparison.Ordinal));
    }

    [Fact]
    public void An_upload_that_mixes_both_shapes_is_refused()
    {
        var job = VisionContract.Example("CreatedJobResumable").AsObject();
        job["upload"]!.AsObject().Remove("chunkMultipleBytes");

        Assert.NotEmpty(VisionContract.Validate("CreatedJob", job));
    }

    [Fact]
    public void An_unknown_property_in_a_request_is_refused()
    {
        var request = JsonNode.Parse("""{"lift":"squat","features":["velocity"],"subjectId":"s","trainingAllowed":true,"video":{"contentType":"video/mp4","sizeBytes":1},"extra":1}""");

        Assert.Equal(["/extra: is not allowed"], VisionContract.Validate("CreateJobRequest", request));
    }
}
