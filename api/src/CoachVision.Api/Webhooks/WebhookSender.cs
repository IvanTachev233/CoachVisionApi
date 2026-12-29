using System.Net.Http.Headers;
using CoachVision.Data;
using CoachVision.Data.Entities;
using CoachVision.Data.Tenancy;
using CoachVision.Data.Webhooks;
using Microsoft.EntityFrameworkCore;

namespace CoachVision.Api.Webhooks;

public enum SendResult
{
    /// <summary>There was no event to send.</summary>
    NothingDue,
    Delivered,

    /// <summary>To be tried again.</summary>
    Failed,

    /// <summary>The last try failed.</summary>
    GaveUp,

    /// <summary>Given up without a try: the event was too old.</summary>
    TooOld,
}

/// <summary>
/// Sends events from the outbox, one at a time: claims one in a short transaction, sends it with no
/// transaction open, records the result in a second one. At least once, as the contract promises: an
/// event whose result wasn't recorded is sent again when its claim runs out. Logs name the event and
/// never the address, a secret or a signature.
/// </summary>
public sealed class WebhookSender(IServiceScopeFactory scopes, IHttpClientFactory clients, TimeProvider time, ILogger<WebhookSender> logger)
{
    public const string ClientName = "webhooks";

    /// <summary>The contract's limit on one try, from connecting to the answer's status.</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(10);

    public static void Register(IServiceCollection services)
    {
        services.AddHttpClient(ClientName, client => client.Timeout = Timeout.InfiniteTimeSpan) // AttemptTimeout is applied in SendAsync.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
            // The factory's own request log would name the address.
            .RemoveAllLoggers();
        services.AddSingleton<WebhookSender>();
    }

    /// <summary>
    /// The first try for a job that just ended. Never throws: the job has ended whatever comes of
    /// this, and the timer tries again.
    /// </summary>
    public async Task SendForJobAsync(Guid tenantId, string jobId, CancellationToken cancellationToken)
    {
        try
        {
            await SendNextAsync(tenantId, jobId, cancellationToken);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "The event of job {JobId} is left to the timer.", jobId);
        }
    }

    /// <summary>
    /// One try for the tenant's event that has been due longest, or the given job's. Cancelling
    /// stops it only before an event is claimed: from there on the try has its own time limit, and
    /// its result is recorded even if the caller has gone.
    /// </summary>
    public async Task<SendResult> SendNextAsync(Guid tenantId, string? jobId, CancellationToken cancellationToken)
    {
        var (delivery, endpoint) = await InTenantAsync(
            tenantId,
            async db =>
            {
                var claimed = await WebhookOutbox.ClaimAsync(db, tenantId, jobId, UtcNow(), cancellationToken);
                return (claimed, claimed is null ? null : await db.WebhookEndpoints.AsNoTracking().SingleAsync(e => e.TenantId == tenantId, cancellationToken));
            },
            cancellationToken);
        if (delivery is null || endpoint is null)
        {
            return SendResult.NothingDue;
        }

        if (delivery.GaveUpAtUtc is not null)
        {
            LogGaveUp(delivery);
            return SendResult.TooOld;
        }

        var (status, error) = await SendAsync(delivery, endpoint);
        logger.LogInformation(
            "Try {Attempt} for event {EventId} of job {JobId}: {Result}.",
            delivery.Attempts,
            delivery.Id,
            delivery.JobId,
            status?.ToString() ?? error);

        if (status is >= 200 and < 300)
        {
            await InTenantAsync(
                tenantId,
                async db =>
                {
                    await WebhookOutbox.RecordDeliveredAsync(db, delivery, status.Value, UtcNow(), CancellationToken.None);
                    return true;
                },
                CancellationToken.None);
            return SendResult.Delivered;
        }

        if (!await InTenantAsync(tenantId, db => WebhookOutbox.RecordFailedAsync(db, delivery, status, error, UtcNow(), CancellationToken.None), CancellationToken.None))
        {
            return SendResult.Failed;
        }

        LogGaveUp(delivery);
        return SendResult.GaveUp;
    }

    /// <summary>The status answered, or what went wrong without one.</summary>
    private async Task<(int? Status, string? Error)> SendAsync(WebhookDelivery delivery, WebhookEndpoint endpoint)
    {
        // Signed for this try: a receiver refuses a time more than 5 minutes from its own.
        var signature = WebhookSignature.Header(
            time.GetUtcNow().ToUnixTimeSeconds(),
            delivery.Body,
            endpoint.NextSecret is { } next ? [endpoint.Secret, next] : [endpoint.Secret]);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint.Url)
        {
            Content = new StringContent(delivery.Body, new MediaTypeHeaderValue("application/json")),
        };
        request.Headers.Add("Vision-Signature", signature);
        request.Headers.Add("Vision-Event-Id", delivery.Id);

        using var limit = new CancellationTokenSource(AttemptTimeout, time);
        using var client = clients.CreateClient(ClientName);
        try
        {
            // The body isn't read: only the status counts.
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            return ((int)response.StatusCode, null);
        }
        catch (OperationCanceledException)
        {
            return (null, "timeout");
        }
        catch (HttpRequestException)
        {
            return (null, "connection");
        }
    }

    private async Task<T> InTenantAsync<T>(Guid tenantId, Func<VisionDbContext, Task<T>> work, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<VisionDbContext>();
        await using var transaction = await db.BeginTenantScopeAsync(tenantId, cancellationToken);
        var result = await work(db);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private DateTime UtcNow() => time.GetUtcNow().UtcDateTime;

    private void LogGaveUp(WebhookDelivery delivery) =>
        logger.LogWarning("Gave up on event {EventId} of job {JobId} after {Attempts} tries.", delivery.Id, delivery.JobId, delivery.Attempts);
}
