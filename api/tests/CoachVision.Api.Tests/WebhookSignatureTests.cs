using CoachVision.Api.Webhooks;

namespace CoachVision.Api.Tests;

/// <summary>
/// Fixed values, so that a change to the scheme can't pass by changing both sides. The hex was made
/// without this code: <c>printf '1762596942.%s' "$BODY" | openssl dgst -sha256 -hmac "$SECRET"</c>.
/// </summary>
public sealed class WebhookSignatureTests
{
    private const long SignedAt = 1762596942;
    private const string Secret = "whsec_example-secret-for-tests";
    private const string NextSecret = "whsec_example-secret-after-rotation";

    private const string Body =
        """{"id":"evt_01JC8ZK2Q7T4M9V3X6B0N5R8WD","type":"job.completed","createdAt":"2026-11-08T10:15:42Z","data":{"jobId":"job_01JC8YX4D2F7H1K9M3P5Q8S0TV","status":"completed","subjectId":"sub_7f3c9a12","clientReference":"set_48213"}}""";

    [Fact]
    public void The_signature_is_the_hmac_of_the_time_and_the_body()
    {
        Assert.Equal(
            "t=1762596942,v1=79a7117b006631c09211308e2f5644da24014fd4ce667155f162d6ed3c72a91c",
            WebhookSignature.Header(SignedAt, Body, Secret));
    }

    [Fact]
    public void During_a_rotation_both_secrets_sign()
    {
        var header = WebhookSignature.Header(SignedAt, Body, Secret, NextSecret);

        Assert.Equal(
            "t=1762596942,v1=79a7117b006631c09211308e2f5644da24014fd4ce667155f162d6ed3c72a91c,v1=804224a40bb7e0801926ebb7303e3cd99930f4310e026dad49071db7b85727e6",
            header);
        // The contract's pattern for the header (WebhookSignature).
        Assert.Matches("^t=[0-9]+(,v1=[0-9a-f]{64})+$", header);
    }
}
