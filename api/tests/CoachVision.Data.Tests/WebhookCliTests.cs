using CoachVision.Data.Entities;
using CoachVision.Data.Security;
using CoachVision.Data.Tenancy;
using CoachVision.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace CoachVision.Data.Tests;

/// <summary>The operator's webhook commands, run as the run-time role; what they store and what they print.</summary>
[Collection(VisionDbCollection.Name)]
public sealed class WebhookCliTests(VisionPostgresFixture fixture)
{
    private const string Url = "https://tenant.invalid/webhooks/vision?token=in-the-query";
    private const string SecretPattern = "^whsec_[A-Za-z0-9_-]{43}$";

    [Fact]
    public async Task Setting_a_webhook_prints_its_new_secret_once()
    {
        var tenantId = await NewTenantAsync();

        var (code, output, _) = await RunAsync("set-webhook", tenantId, Url);

        Assert.Equal(0, code);
        var secret = PrintedSecret(output);
        Assert.Matches(SecretPattern, secret);
        var stored = await StoredAsync(tenantId);
        Assert.Equal((Url, secret, null), (stored!.Url, stored.Secret, stored.NextSecret));

        // Another address keeps the secret, and doesn't show it again.
        (code, output, _) = await RunAsync("set-webhook", tenantId, "https://other.invalid/");
        Assert.Equal(0, code);
        Assert.DoesNotContain("whsec_", output, StringComparison.Ordinal);
        stored = await StoredAsync(tenantId);
        Assert.Equal(("https://other.invalid/", secret), (stored!.Url, stored.Secret));
    }

    [Theory]
    [InlineData("http://tenant.invalid/")]
    [InlineData("https://user:password@tenant.invalid/")]
    [InlineData("https://tenant.invalid/#part")]
    [InlineData("https://tenant.invalid/#")]
    [InlineData("/webhooks")]
    [InlineData("tenant.invalid")]
    [InlineData("")]
    public async Task Only_a_plain_https_address_is_accepted(string url)
    {
        var tenantId = await NewTenantAsync();

        var (code, output, error) = await RunAsync("set-webhook", tenantId, url);

        Assert.Equal((1, ""), (code, output));
        Assert.Contains("https", error, StringComparison.Ordinal);
        Assert.Null(await StoredAsync(tenantId));
    }

    [Fact]
    public async Task A_secret_is_added_beside_the_old_one_and_then_takes_its_place()
    {
        var tenantId = await NewTenantAsync();
        var first = PrintedSecret((await RunAsync("set-webhook", tenantId, Url)).Output);

        var (code, output, _) = await RunAsync("rotate-webhook-secret", tenantId);
        Assert.Equal(0, code);
        var second = PrintedSecret(output);
        Assert.Matches(SecretPattern, second);
        Assert.NotEqual(first, second);
        var stored = await StoredAsync(tenantId);
        Assert.Equal((first, second), (stored!.Secret, stored.NextSecret));

        // A second rotation would drop a secret the tenant may already use.
        (code, output, _) = await RunAsync("rotate-webhook-secret", tenantId);
        Assert.Equal((1, ""), (code, output));
        Assert.Equal(second, (await StoredAsync(tenantId))!.NextSecret);

        (code, output, _) = await RunAsync("retire-webhook-secret", tenantId);
        Assert.Equal(0, code);
        Assert.DoesNotContain("whsec_", output, StringComparison.Ordinal);
        stored = await StoredAsync(tenantId);
        Assert.Equal((second, null), (stored!.Secret, stored.NextSecret));

        // The only secret stays.
        Assert.Equal(1, (await RunAsync("retire-webhook-secret", tenantId)).Code);
        Assert.Equal(second, (await StoredAsync(tenantId))!.Secret);
    }

    [Fact]
    public async Task A_removed_webhook_is_gone()
    {
        var tenantId = await NewTenantAsync();
        await RunAsync("set-webhook", tenantId, Url);

        Assert.Equal(0, (await RunAsync("remove-webhook", tenantId)).Code);

        Assert.Null(await StoredAsync(tenantId));
        Assert.Equal(1, (await RunAsync("remove-webhook", tenantId)).Code);
    }

    [Fact]
    public async Task Without_such_a_tenant_or_webhook_a_command_says_so()
    {
        var (code, _, error) = await RunAsync("set-webhook", Guid.NewGuid(), Url);
        Assert.Equal(1, code);
        Assert.Contains("No such tenant", error, StringComparison.Ordinal);

        var tenantId = await NewTenantAsync();
        foreach (var command in new[] { "rotate-webhook-secret", "retire-webhook-secret", "remove-webhook" })
        {
            (code, _, error) = await RunAsync(command, tenantId);
            Assert.Equal((command, 1), (command, code));
            Assert.Contains("no webhook", error, StringComparison.Ordinal);
        }
    }

    private static string PrintedSecret(string output) =>
        Assert.Single(output.Split('\n'), l => l.StartsWith("secret=", StringComparison.Ordinal))["secret=".Length..].Trim();

    private async Task<(int Code, string Output, string Error)> RunAsync(string command, Guid tenantId, params string[] rest)
    {
        var (output, error) = (Console.Out, Console.Error);
        using var newOutput = new StringWriter();
        using var newError = new StringWriter();
        Console.SetOut(newOutput);
        Console.SetError(newError);
        try
        {
            var code = await Cli.RunAsync([command, tenantId.ToString(), .. rest], fixture.RuntimeConnectionString);
            return (code, newOutput.ToString(), newError.ToString());
        }
        finally
        {
            Console.SetOut(output);
            Console.SetError(error);
        }
    }

    private async Task<Guid> NewTenantAsync()
    {
        using var db = VisionPostgresFixture.CreateContext(fixture.RuntimeConnectionString);
        return (await ApiKeyService.ProvisionTenantAsync(db, "tenant-" + Guid.NewGuid(), cancellationToken: TestContext.Current.CancellationToken)).Id;
    }

    private async Task<WebhookEndpoint?> StoredAsync(Guid tenantId)
    {
        using var db = VisionPostgresFixture.CreateContext(fixture.RuntimeConnectionString);
        await using var transaction = await db.BeginTenantScopeAsync(tenantId, TestContext.Current.CancellationToken);
        return await db.WebhookEndpoints.AsNoTracking().SingleOrDefaultAsync(TestContext.Current.CancellationToken);
    }
}
