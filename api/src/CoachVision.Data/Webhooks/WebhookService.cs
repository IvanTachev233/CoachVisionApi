using System.Buffers.Text;
using System.Security.Cryptography;
using CoachVision.Data.Entities;
using CoachVision.Data.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace CoachVision.Data.Webhooks;

/// <summary>
/// Sets a tenant's webhook and replaces its secret, for the operator tool. Each method opens its
/// own tenant scope. A secret is returned by the method that made it and by no other: the caller
/// shows it once and never logs it.
/// </summary>
public static class WebhookService
{
    /// <summary>Sets the address. Returns the new secret, or null when the tenant had a webhook and so a secret already.</summary>
    public static async Task<string?> SetAsync(VisionDbContext db, Guid tenantId, string url, CancellationToken cancellationToken = default)
    {
        // An empty fragment ("https://host/#") only shows in the text.
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || address.Scheme != Uri.UriSchemeHttps || address.UserInfo != "" || url.Contains('#', StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The address must be an absolute https URL without a user name, password or fragment.");
        }

        var now = DateTime.UtcNow;
        await using var transaction = await db.BeginTenantScopeAsync(tenantId, cancellationToken);
        if (!await db.Tenants.AnyAsync(t => t.Id == tenantId, cancellationToken))
        {
            throw new InvalidOperationException($"No such tenant {tenantId}.");
        }

        string? secret = null;
        var changed = await db.WebhookEndpoints
            .Where(e => e.TenantId == tenantId)
            .ExecuteUpdateAsync(set => set.SetProperty(e => e.Url, address.AbsoluteUri).SetProperty(e => e.UpdatedAtUtc, now), cancellationToken);
        if (changed == 0)
        {
            secret = NewSecret();
            db.WebhookEndpoints.Add(new WebhookEndpoint { TenantId = tenantId, Url = address.AbsoluteUri, Secret = secret, CreatedAtUtc = now, UpdatedAtUtc = now });
            await db.SaveChangesAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return secret;
    }

    /// <summary>Adds the secret that will replace the current one, and returns it. Both sign from now on.</summary>
    public static async Task<string> RotateSecretAsync(VisionDbContext db, Guid tenantId, CancellationToken cancellationToken = default)
    {
        var secret = NewSecret();
        await ChangeAsync(
            db,
            tenantId,
            endpoints => endpoints
                .Where(e => e.NextSecret == null)
                .ExecuteUpdateAsync(set => set.SetProperty(e => e.NextSecret, secret).SetProperty(e => e.UpdatedAtUtc, DateTime.UtcNow), cancellationToken),
            "already has a second secret; retire the old one first.",
            cancellationToken);
        return secret;
    }

    /// <summary>Drops the old secret; the one added by <see cref="RotateSecretAsync"/> signs alone.</summary>
    public static Task RetireSecretAsync(VisionDbContext db, Guid tenantId, CancellationToken cancellationToken = default) =>
        ChangeAsync(
            db,
            tenantId,
            endpoints => endpoints
                .Where(e => e.NextSecret != null)
                .ExecuteUpdateAsync(
                    set => set
                        .SetProperty(e => e.Secret, e => e.NextSecret!)
                        .SetProperty(e => e.NextSecret, (string?)null)
                        .SetProperty(e => e.UpdatedAtUtc, DateTime.UtcNow),
                    cancellationToken),
            "has only one secret; rotate it first.",
            cancellationToken);

    /// <summary>
    /// Removes the webhook with its secrets, and gives up the events still waiting, so that they
    /// aren't sent to an address set later.
    /// </summary>
    public static Task RemoveAsync(VisionDbContext db, Guid tenantId, CancellationToken cancellationToken = default) =>
        ChangeAsync(
            db,
            tenantId,
            async endpoints =>
            {
                // First, because it waits for the jobs that are just ending, whose events go too.
                var removed = await endpoints.ExecuteDeleteAsync(cancellationToken);
                await db.WebhookDeliveries
                    .Where(d => d.TenantId == tenantId && d.DeliveredAtUtc == null && d.GaveUpAtUtc == null)
                    .ExecuteUpdateAsync(set => set.SetProperty(d => d.GaveUpAtUtc, DateTime.UtcNow).SetProperty(d => d.LastError, "removed"), cancellationToken);
                return removed;
            },
            "has no webhook.",
            cancellationToken);

    /// <summary>Makes the change in the tenant's scope, or says why there was nothing to change.</summary>
    private static async Task ChangeAsync(
        VisionDbContext db,
        Guid tenantId,
        Func<IQueryable<WebhookEndpoint>, Task<int>> change,
        string otherwise,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.BeginTenantScopeAsync(tenantId, cancellationToken);
        var endpoints = db.WebhookEndpoints.Where(e => e.TenantId == tenantId);
        if (await change(endpoints) != 1)
        {
            var exists = await endpoints.AnyAsync(cancellationToken);
            throw new InvalidOperationException($"Tenant {tenantId} {(exists ? otherwise : "has no webhook.")}");
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static string NewSecret() => "whsec_" + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
}
