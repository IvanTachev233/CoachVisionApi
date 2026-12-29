using System.Net;
using System.Text.Json.Nodes;
using CoachVision.Api.Tests.Contract;
using CoachVision.Api.Webhooks;
using CoachVision.Data.Webhooks;
using CoachVision.TestSupport;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CoachVision.Api.Tests;

/// <summary>
/// The webhooks a tenant gets when a job ends, and the timer that ends the jobs nobody asks about.
/// The database is shared with the other tests, whose jobs and events the timer handles as well, so
/// each test looks only at its own tenants.
/// </summary>
[Collection(VisionDbCollection.Name)]
public sealed class WebhookTests : IDisposable
{
    private readonly VisionPostgresFixture _fixture;
    private readonly JobsApi _api;

    public WebhookTests(VisionPostgresFixture fixture)
    {
        _fixture = fixture;
        _api = new JobsApi(fixture.RuntimeConnectionString);
        _api.Clock.Stop();
    }

    public void Dispose() => _api.Dispose();

    [Fact]
    public async Task A_completed_job_is_told_at_once_in_the_contracts_words()
    {
        var (tenant, secret) = await NewTenantAsync();
        var (id, name) = await ProcessingJobAsync(tenant);

        await _api.AnalysedAsync(name, WorkerCalls.RawOutput(id));

        var sent = Assert.Single(_api.Webhooks.For(tenant));
        Assert.Equal((HttpMethod.Post, "application/json"), (sent.Method, sent.ContentType?.Split(';')[0]));
        sent.AssertSignedWith(secret);
        Assert.Equal(_api.Clock.GetUtcNow().ToUnixTimeSeconds(), sent.SignedAt);
        VisionContract.AssertValid("EventId", sent.EventId);
        VisionContract.AssertValid("JobEvent", sent.Json);
        // Equal, so nothing beyond the ids is sent.
        AssertJson(
            new JsonObject
            {
                ["id"] = sent.EventId,
                ["type"] = "job.completed",
                ["createdAt"] = (await tenant.GetAsync(id)).Body["completedAt"]!.DeepClone(),
                ["data"] = new JsonObject { ["jobId"] = id, ["status"] = "completed", ["subjectId"] = "sub_7f3c9a12", ["clientReference"] = "set_48213" },
            },
            sent.Json);
        var stored = Assert.Single(await tenant.DeliveriesAsync());
        Assert.Equal((sent.EventId, id, 1, 204), (stored.Id, stored.JobId, stored.Attempts, stored.LastStatus));
        Assert.NotNull(stored.DeliveredAtUtc);
        await _api.TickAsync();
        Assert.Single(_api.Webhooks.For(tenant));
    }

    [Theory]
    [InlineData("video_unreadable")]
    [InlineData("processing_error")]
    [InlineData("video_too_long")]
    public async Task A_job_the_worker_ends_as_failed_is_told_at_once(string reason)
    {
        var (tenant, secret) = await NewTenantAsync();
        var request = TestTenant.Request();
        request.Remove("clientReference");
        var (id, name) = await NewJobAsync(tenant, request);
        await _api.ArrivedAsync(name);

        await (reason == "video_too_long" ? _api.ProcessingAsync(name, 61) : _api.FailedAsync(name, reason));

        var sent = Assert.Single(_api.Webhooks.For(tenant));
        sent.AssertSignedWith(secret);
        AssertFailedEvent(id, sent, clientReference: null);
        Assert.Equal(reason, (string?)(await tenant.GetAsync(id)).Body["failure"]!["reason"]);
    }

    [Theory]
    [InlineData("awaiting_upload", "read")]
    [InlineData("awaiting_upload", "create")]
    [InlineData("queued", "read")]
    [InlineData("processing", "create")]
    public async Task A_failure_found_when_the_tenant_calls_is_told_by_the_next_tick(string status, string call)
    {
        var (tenant, _) = await NewTenantAsync();
        var (id, _) = await NewJobAsync(tenant);
        await tenant.ChangeJobAsync(id, j => j.Status = status);
        _api.Clock.Advance(TimeSpan.FromHours(4));

        await (call == "read" ? tenant.GetAsync(id) : tenant.CreateAsync());

        Assert.Equal("failed", (await tenant.StoredJobAsync(id)).Status);
        Assert.Single(await tenant.DeliveriesAsync());
        Assert.Empty(_api.Webhooks.For(tenant));
        await _api.TickAsync();
        AssertFailedEvent(id, Assert.Single(_api.Webhooks.For(tenant)));
    }

    [Theory]
    [InlineData("awaiting_upload", "upload_expired")]
    [InlineData("queued", "processing_error")]
    [InlineData("processing", "processing_error")]
    public async Task The_timer_ends_a_job_nobody_asks_about_and_tells_it(string status, string reason)
    {
        var (tenant, secret) = await NewTenantAsync();
        var (id, _) = await NewJobAsync(tenant);
        await tenant.ChangeJobAsync(id, j => j.Status = status);
        await _api.TickAsync();
        Assert.Equal(status, (await tenant.StoredJobAsync(id)).Status);

        _api.Clock.Advance(TimeSpan.FromHours(4));
        await _api.TickAsync();

        var job = await tenant.StoredJobAsync(id);
        Assert.Equal(("failed", reason), (job.Status, (string?)JsonNode.Parse(job.FailureJson!)!["reason"]));
        var sent = Assert.Single(_api.Webhooks.For(tenant));
        sent.AssertSignedWith(secret);
        AssertFailedEvent(id, sent);
    }

    [Fact]
    public async Task A_tick_answers_with_what_it_did()
    {
        // Whatever other tests left behind.
        _api.Clock.Advance(TimeSpan.FromHours(4));
        await _api.TickAsync();
        var (overdue, _) = await NewTenantAsync();
        await NewJobAsync(overdue);
        var (stalled, _) = await NewTenantAsync();
        var (stalledId, _) = await NewJobAsync(stalled);
        await stalled.ChangeJobAsync(stalledId, j => j.Status = "queued");
        _api.Webhooks.Answer(stalled, HttpStatusCode.InternalServerError);
        _api.Clock.Advance(TimeSpan.FromHours(4));

        AssertJson(
            JsonNode.Parse("""{"uploadsExpired":1,"jobsStalled":1,"delivered":1,"failed":1,"gaveUp":0}""")!,
            await _api.TickAsync());
    }

    [Fact]
    public async Task Without_a_webhook_nothing_is_kept_or_sent()
    {
        var tenant = await _api.NewTenantAsync();
        var (id, name) = await ProcessingJobAsync(tenant);
        await _api.AnalysedAsync(name, WorkerCalls.RawOutput(id));
        var (overdue, _) = await NewJobAsync(tenant);
        _api.Clock.Advance(TimeSpan.FromHours(4));
        await _api.TickAsync();

        Assert.Equal(("completed", "failed"), ((await tenant.StoredJobAsync(id)).Status, (await tenant.StoredJobAsync(overdue)).Status));
        Assert.Empty(await tenant.DeliveriesAsync());
        Assert.Empty(_api.Webhooks.For(tenant));
    }

    [Fact]
    public async Task Repeated_and_simultaneous_outcomes_make_one_event()
    {
        var (tenant, _) = await NewTenantAsync();
        var (id, name) = await ProcessingJobAsync(tenant);

        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => _api.AnalysedAsync(name, WorkerCalls.RawOutput(id))));
        await _api.FailedAsync(name, "processing_error");
        await _api.ProcessingAsync(name, 500);

        Assert.Single(await tenant.DeliveriesAsync());
        Assert.Single(_api.Webhooks.For(tenant));
    }

    [Theory]
    [InlineData("500", 500, null)]
    [InlineData("400", 400, null)]
    [InlineData("302", 302, null)]
    [InlineData("connection", null, "connection")]
    [InlineData("timeout", null, "timeout")]
    public async Task A_failed_delivery_doesnt_change_the_workers_answer_and_is_sent_again(string answer, int? status, string? error)
    {
        var (tenant, secret) = await NewTenantAsync();
        var (id, name) = await ProcessingJobAsync(tenant);
        _api.Clock.TimerSpeed = 50;
        _api.Webhooks.Answers[tenant.WebhookHost] = answer switch
        {
            "connection" => _ => throw new HttpRequestException(HttpRequestError.ConnectionError, "refused (test)"),
            "timeout" => async cancellationToken =>
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                throw new InvalidOperationException();
            }
            ,
            _ => _ => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status!.Value) { Headers = { Location = new Uri("https://elsewhere.invalid/") } }),
        };

        Assert.Equal("done", (string?)(await _api.AnalysedAsync(name, WorkerCalls.RawOutput(id)))["action"]);

        var stored = Assert.Single(await tenant.DeliveriesAsync());
        Assert.Equal((1, status, error, null, null), (stored.Attempts, stored.LastStatus, stored.LastError, stored.DeliveredAtUtc, stored.GaveUpAtUtc));
        _api.Webhooks.Answer(tenant, HttpStatusCode.OK);
        _api.Clock.Advance(TimeSpan.FromMinutes(5));
        await _api.TickAsync();

        // The same event, signed again: a receiver refuses a time more than 5 minutes old.
        var sent = _api.Webhooks.For(tenant);
        Assert.Equal(2, sent.Count);
        Assert.Equal((sent[0].EventId, sent[0].Body, sent[0].SignedAt + 300), (sent[1].EventId, sent[1].Body, sent[1].SignedAt));
        sent[1].AssertSignedWith(secret);
        stored = Assert.Single(await tenant.DeliveriesAsync());
        Assert.Equal((2, 200, null), (stored.Attempts, stored.LastStatus, stored.LastError));
        Assert.NotNull(stored.DeliveredAtUtc);
    }

    [Fact]
    public async Task Tries_grow_apart_and_stop_within_24_hours()
    {
        var (tenant, _) = await NewTenantAsync();
        _api.Webhooks.Answer(tenant, HttpStatusCode.ServiceUnavailable);
        var (id, name) = await ProcessingJobAsync(tenant);
        await _api.AnalysedAsync(name, WorkerCalls.RawOutput(id));
        var start = _api.Clock.GetUtcNow().ToUnixTimeSeconds();

        for (var minutes = 0; minutes < 30 * 60; minutes += 5)
        {
            _api.Clock.Advance(TimeSpan.FromMinutes(5));
            await _api.TickAsync();
        }

        Assert.Equal(
            [0, 5, 15, 35, 75, 155, 315, 495, 675, 855, 1035, 1215, 1395],
            _api.Webhooks.For(tenant).Select(s => (s.SignedAt - start) / 60));
        var stored = Assert.Single(await tenant.DeliveriesAsync());
        Assert.Equal((13, 503, null), (stored.Attempts, stored.LastStatus, stored.DeliveredAtUtc));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(start + (1395 * 60)).UtcDateTime, stored.GaveUpAtUtc);
        Assert.Contains($"Warning CoachVision.Api.Webhooks.WebhookSender: Gave up on event {stored.Id}", _api.Logs.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_event_older_than_24_hours_is_given_up_unsent()
    {
        var (tenant, _) = await NewTenantAsync();
        _api.Webhooks.Answer(tenant, HttpStatusCode.ServiceUnavailable);
        var (id, name) = await ProcessingJobAsync(tenant);
        await _api.AnalysedAsync(name, WorkerCalls.RawOutput(id));

        _api.Clock.Advance(TimeSpan.FromHours(24) + TimeSpan.FromSeconds(1));
        await _api.TickAsync();

        Assert.Single(_api.Webhooks.For(tenant));
        Assert.NotNull(Assert.Single(await tenant.DeliveriesAsync()).GaveUpAtUtc);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task One_dead_address_doesnt_hold_up_another_tenant(bool hangs)
    {
        var (dead, _) = await NewTenantAsync();
        var (alive, _) = await NewTenantAsync();
        _api.Clock.TimerSpeed = 50;
        _api.Webhooks.Answers[dead.WebhookHost] = async cancellationToken =>
        {
            await Task.Delay(hangs ? Timeout.Infinite : 1, cancellationToken);
            throw new HttpRequestException(HttpRequestError.ConnectionError, "refused (test)");
        };
        for (var i = 0; i < 5; i++)
        {
            await NewJobAsync(dead);
        }

        await NewJobAsync(alive);
        _api.Clock.Advance(TimeSpan.FromHours(1));
        await _api.TickAsync();

        Assert.Single(_api.Webhooks.For(alive));
        // A few tries show the address is dead; the rest of its events wait for the next tick.
        Assert.Equal(3, _api.Webhooks.For(dead).Count);
        Assert.Equal(5, (await dead.DeliveriesAsync()).Count(d => d.DeliveredAtUtc is null && d.GaveUpAtUtc is null));
    }

    [Fact]
    public async Task Last_tries_that_fail_count_towards_a_dead_address()
    {
        var (dead, _) = await NewTenantAsync();
        _api.Webhooks.Answer(dead, HttpStatusCode.BadGateway);
        for (var i = 0; i < 5; i++)
        {
            await NewJobAsync(dead);
        }

        _api.Clock.Advance(TimeSpan.FromHours(1));
        await _api.TickAsync();
        // So late in the 24 hours that no try can follow this one.
        await dead.InDatabaseAsync(async db =>
        {
            foreach (var delivery in await db.WebhookDeliveries.ToListAsync())
            {
                (delivery.Attempts, delivery.NextAttemptAtUtc) = (12, delivery.CreatedAtUtc.AddHours(23));
            }

            return true;
        });
        _api.Clock.Advance(TimeSpan.FromHours(23));
        await _api.TickAsync();

        Assert.Equal(6, _api.Webhooks.For(dead).Count);
        Assert.Equal(3, (await dead.DeliveriesAsync()).Count(d => d.GaveUpAtUtc is not null));
    }

    [Fact]
    public async Task Ticks_at_the_same_time_send_each_event_once()
    {
        var (tenant, _) = await NewTenantAsync();
        _api.Webhooks.Answers[tenant.WebhookHost] = async cancellationToken =>
        {
            await Task.Delay(50, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        };
        for (var i = 0; i < 5; i++)
        {
            await NewJobAsync(tenant);
        }

        _api.Clock.Advance(TimeSpan.FromHours(1));
        await Task.WhenAll(_api.TickAsync(), _api.TickAsync(), _api.TickAsync());

        var sent = _api.Webhooks.For(tenant);
        Assert.Equal((5, 5), (sent.Count, sent.Select(s => s.EventId).Distinct().Count()));
        Assert.All(await tenant.DeliveriesAsync(), d => Assert.Equal((1, true), (d.Attempts, d.DeliveredAtUtc is not null)));
    }

    [Fact]
    public async Task During_a_send_no_transaction_is_open_and_nobody_else_sends_it()
    {
        var (tenant, _) = await NewTenantAsync();
        var (id, name) = await ProcessingJobAsync(tenant);
        long? locks = null;
        _api.Webhooks.Answers[tenant.WebhookHost] = async cancellationToken =>
        {
            // A transaction keeps a lock on every table it touched until it ends.
            await using var connection = await _fixture.OpenMigratorConnectionAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT count(*) FROM pg_locks WHERE relation IN ('jobs'::regclass, 'webhook_endpoints'::regclass, 'webhook_deliveries'::regclass)";
            locks = (long)(await command.ExecuteScalarAsync(cancellationToken))!;
            await _api.TickAsync();
            return new HttpResponseMessage(HttpStatusCode.OK);
        };

        await _api.AnalysedAsync(name, WorkerCalls.RawOutput(id));

        Assert.Equal(0, locks);
        Assert.Single(_api.Webhooks.For(tenant));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task A_send_whose_caller_has_gone_is_finished_and_recorded(HttpStatusCode status)
    {
        var (tenant, _) = await NewTenantAsync();
        var (id, _) = await NewJobAsync(tenant);
        _api.Clock.Advance(TimeSpan.FromHours(1));
        await tenant.GetAsync(id);
        using var caller = new CancellationTokenSource();
        _api.Webhooks.Answers[tenant.WebhookHost] = async cancellationToken =>
        {
            await caller.CancelAsync();
            await Task.Delay(50, cancellationToken);
            return new HttpResponseMessage(status);
        };

        var sender = _api.Services.GetRequiredService<WebhookSender>();
        var result = await sender.SendNextAsync(tenant.Id, jobId: null, caller.Token);

        Assert.Equal(status == HttpStatusCode.OK ? SendResult.Delivered : SendResult.Failed, result);
        var stored = Assert.Single(await tenant.DeliveriesAsync());
        Assert.Equal((1, (int)status, status == HttpStatusCode.OK), (stored.Attempts, stored.LastStatus, stored.DeliveredAtUtc is not null));
        // One that is gone before the claim takes nothing.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sender.SendNextAsync(tenant.Id, jobId: null, caller.Token));
        Assert.Equal(1, Assert.Single(await tenant.DeliveriesAsync()).Attempts);
    }

    [Fact]
    public void A_claim_outlasts_a_try()
    {
        Assert.True(WebhookSchedule.Lease >= 2 * WebhookSender.AttemptTimeout + TimeSpan.FromMinutes(1));
    }

    [Theory]
    [InlineData(1, 5)]
    [InlineData(6, 160)]
    [InlineData(7, 180)]
    [InlineData(33, 180)]
    [InlineData(int.MaxValue, 180)]
    public void The_wait_grows_to_three_hours_and_stays_there(int attempts, int minutes)
    {
        Assert.Equal(TimeSpan.FromMinutes(minutes), WebhookSchedule.WaitAfter(attempts));
    }

    [Fact]
    public async Task An_event_whose_sender_died_is_sent_again()
    {
        var (tenant, _) = await NewTenantAsync();
        var (id, _) = await NewJobAsync(tenant);
        _api.Clock.Advance(TimeSpan.FromHours(1));
        await tenant.GetAsync(id);
        // What a sender leaves that took the event and was killed before it could record a result.
        var claimed = await tenant.InDatabaseAsync(db => WebhookOutbox.ClaimAsync(db, tenant.Id, jobId: null, _api.Clock.GetUtcNow().UtcDateTime, TestContext.Current.CancellationToken));
        Assert.NotNull(claimed);

        await _api.TickAsync();
        Assert.Empty(_api.Webhooks.For(tenant));
        _api.Clock.Advance(TimeSpan.FromMinutes(5));
        await _api.TickAsync();

        Assert.Single(_api.Webhooks.For(tenant));
    }

    [Fact]
    public async Task A_tick_stops_when_its_time_is_up_and_the_next_goes_on()
    {
        var (tenant, _) = await NewTenantAsync();
        for (var i = 0; i < 3; i++)
        {
            await NewJobAsync(tenant);
        }

        _api.Clock.Advance(TimeSpan.FromHours(1));
        _api.Webhooks.Answers[tenant.WebhookHost] = _ =>
        {
            _api.Clock.Advance(TimeSpan.FromMinutes(3));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        };

        await _api.TickAsync();
        Assert.Single(_api.Webhooks.For(tenant));

        _api.Webhooks.Answer(tenant, HttpStatusCode.OK);
        await _api.TickAsync();
        Assert.Equal(3, _api.Webhooks.For(tenant).Select(s => s.EventId).Distinct().Count());
    }

    [Fact]
    public async Task A_secret_is_rotated_without_a_gap()
    {
        var (tenant, first) = await NewTenantAsync();
        var second = await tenant.WebhookAsync((db, id) => WebhookService.RotateSecretAsync(db, id));
        (await FailedJobEventAsync(tenant)).AssertSignedWith(first, second);

        await tenant.WebhookAsync(async (db, id) =>
        {
            await WebhookService.RetireSecretAsync(db, id);
            return true;
        });

        (await FailedJobEventAsync(tenant)).AssertSignedWith(second);
    }

    [Fact]
    public async Task Nothing_more_is_sent_once_the_webhook_is_removed()
    {
        var (tenant, _) = await NewTenantAsync();
        _api.Webhooks.Answer(tenant, HttpStatusCode.InternalServerError);
        await FailedJobEventAsync(tenant);

        await tenant.WebhookAsync(async (db, id) =>
        {
            await WebhookService.RemoveAsync(db, id);
            return true;
        });
        var (other, name) = await NewJobAsync(tenant);
        await _api.ArrivedAsync(name);
        await _api.FailedAsync(name, "processing_error");
        _api.Clock.Advance(TimeSpan.FromMinutes(10));
        await _api.TickAsync();

        Assert.Single(_api.Webhooks.For(tenant));
        // Told apart from one given up after 24 hours, which keeps its last try's status or error.
        var stored = Assert.Single(await tenant.DeliveriesAsync());
        Assert.NotEqual(other, stored.JobId);
        Assert.Equal((true, "removed"), (stored.GaveUpAtUtc is not null, stored.LastError));
    }

    [Fact]
    public async Task The_logs_name_the_event_and_no_secret_signature_or_query()
    {
        var (tenant, secret) = await NewTenantAsync();
        _api.Webhooks.Answer(tenant, HttpStatusCode.InternalServerError);
        var failed = await FailedJobEventAsync(tenant);
        _api.Webhooks.Answers[tenant.WebhookHost] = _ => throw new HttpRequestException(HttpRequestError.ConnectionError, "refused (test)");
        _api.Clock.Advance(TimeSpan.FromMinutes(5));
        await _api.TickAsync();
        _api.Webhooks.Answer(tenant, HttpStatusCode.OK);
        _api.Clock.Advance(TimeSpan.FromMinutes(10));
        await _api.TickAsync();

        var sent = _api.Webhooks.For(tenant);
        Assert.Equal(3, sent.Count);
        var lines = _api.Logs.Text.Split('\n').Where(l => l.Contains(failed.EventId, StringComparison.Ordinal)).ToList();
        Assert.Equal(3, lines.Count);
        Assert.All(lines, l => Assert.Contains((string)failed.Json["data"]!["jobId"]!, l, StringComparison.Ordinal));
        Assert.Contains("500", lines[0], StringComparison.Ordinal);
        Assert.DoesNotContain(secret, _api.Logs.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("in-the-query", _api.Logs.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(tenant.WebhookHost, _api.Logs.Text, StringComparison.Ordinal);
        Assert.All(sent, s => Assert.DoesNotContain(s.Signature.Split("v1=")[1], _api.Logs.Text, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Redirects_are_not_followed_and_cookies_not_kept()
    {
        await using var api = new WebApplicationFactory<Program>();
        var handler = api.Services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(WebhookSender.ClientName);
        while (handler is DelegatingHandler { InnerHandler: { } inner })
        {
            handler = inner;
        }

        var sockets = Assert.IsType<SocketsHttpHandler>(handler);
        Assert.Equal((false, false), (sockets.AllowAutoRedirect, sockets.UseCookies));
    }

    [Fact]
    public async Task Only_the_timers_own_identity_may_tick_and_it_may_do_nothing_else()
    {
        (string Token, HttpStatusCode Status)[] calls =
        [
            ("", HttpStatusCode.Unauthorized),
            (WorkerCalls.Token(email: TimerCalls.Identity, audience: "https://another-service.invalid"), HttpStatusCode.Unauthorized),
            (WorkerCalls.Token(email: TimerCalls.Identity, issuer: "https://issuer.invalid"), HttpStatusCode.Unauthorized),
            (WorkerCalls.Token(email: TimerCalls.Identity, expiresInMinutes: -10), HttpStatusCode.Unauthorized),
            (WorkerCalls.Token(email: TimerCalls.Identity, verified: false), HttpStatusCode.Forbidden),
            (WorkerCalls.Token(email: null), HttpStatusCode.Forbidden),
            (WorkerCalls.Token(), HttpStatusCode.Forbidden),
            (WorkerCalls.Token(email: TimerCalls.Identity), HttpStatusCode.OK),
        ];
        foreach (var (call, index) in calls.Select((c, i) => (c, i)))
        {
            Assert.Equal((index, call.Status), (index, (await _api.TimerPostAsync(call.Token)).Status));
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await _api.WorkerPostAsync("arrived", """{"object":"x"}""", WorkerCalls.Token(email: TimerCalls.Identity))).Status);
    }

    [Theory]
    [InlineData("Vision:WorkerAudience", HttpStatusCode.Unauthorized)]
    [InlineData("Vision:TimerIdentity", HttpStatusCode.Forbidden)]
    public async Task Nobody_may_tick_while_a_setting_is_missing(string setting, HttpStatusCode expected)
    {
        await using var api = _api.WithWebHostBuilder(builder => builder.UseSetting(setting, ""));
        using var client = api.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", WorkerCalls.Token(email: TimerCalls.Identity));

        using var response = await client.PostAsync("/internal/timer/tick", content: null, TestContext.Current.CancellationToken);

        Assert.Equal(expected, response.StatusCode);
    }

    private static void AssertJson(JsonNode expected, JsonNode actual) =>
        Assert.True(JsonNode.DeepEquals(expected, actual), $"Expected {expected.ToJsonString()}\nActual   {actual.ToJsonString()}");

    private static void AssertFailedEvent(string jobId, ReceivedWebhook sent, string? clientReference = "set_48213")
    {
        VisionContract.AssertValid("JobEvent", sent.Json);
        var data = new JsonObject { ["jobId"] = jobId, ["status"] = "failed", ["subjectId"] = "sub_7f3c9a12" };
        if (clientReference is not null)
        {
            data["clientReference"] = clientReference;
        }

        AssertJson(
            new JsonObject { ["id"] = sent.EventId, ["type"] = "job.failed", ["createdAt"] = sent.Json["createdAt"]!.DeepClone(), ["data"] = data },
            sent.Json);
    }

    private async Task<(TestTenant Tenant, string Secret)> NewTenantAsync()
    {
        var tenant = await _api.NewTenantAsync();
        return (tenant, await tenant.SetWebhookAsync());
    }

    private static async Task<(string Id, string ObjectName)> NewJobAsync(TestTenant tenant, JsonObject? request = null)
    {
        var created = await tenant.CreateAsync(request);
        Assert.Equal(201, created.Status);
        return (created.Id, $"tenant/{tenant.Id}/subject/sub_7f3c9a12/job/{created.Id}/original");
    }

    private async Task<(string Id, string ObjectName)> ProcessingJobAsync(TestTenant tenant)
    {
        var (id, name) = await NewJobAsync(tenant);
        await _api.ArrivedAsync(name);
        await _api.ProcessingAsync(name);
        return (id, name);
    }

    /// <summary>Fails a new job through the worker; returns the event that was sent at once.</summary>
    private async Task<ReceivedWebhook> FailedJobEventAsync(TestTenant tenant)
    {
        var (_, name) = await NewJobAsync(tenant);
        await _api.ArrivedAsync(name);
        await _api.FailedAsync(name, "processing_error");
        return _api.Webhooks.For(tenant)[^1];
    }
}
