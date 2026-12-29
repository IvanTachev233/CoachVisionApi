using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using CoachVision.Api.Webhooks;
using Microsoft.Extensions.Logging;

namespace CoachVision.Api.Tests;

/// <summary>The time, until it is stopped or moved. Timers run on real time, <see cref="TimerSpeed"/> times as fast.</summary>
public sealed class TestClock : TimeProvider
{
    private DateTimeOffset? _stopped;
    private TimeSpan _ahead;

    public double TimerSpeed { get; set; } = 1;

    public override DateTimeOffset GetUtcNow() => (_stopped ?? base.GetUtcNow()) + _ahead;

    /// <summary>Stops at a whole second, so that times compare equal after a trip through the database.</summary>
    public void Stop() => _stopped = DateTimeOffset.FromUnixTimeSeconds(base.GetUtcNow().ToUnixTimeSeconds());

    public void Advance(TimeSpan by) => _ahead += by;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        base.CreateTimer(callback, state, dueTime > TimeSpan.Zero ? dueTime / TimerSpeed : dueTime, period);
}

/// <summary>One request a tenant's address got.</summary>
public sealed record ReceivedWebhook(string Host, string EventId, string Signature, string Body, string? ContentType, HttpMethod Method)
{
    public JsonNode Json => JsonNode.Parse(Body)!;

    public long SignedAt => long.Parse(Signature.Split(',')[0]["t=".Length..]);

    /// <summary>Checks the signature the way the contract tells a receiver to, without the API's own code.</summary>
    public void AssertSignedWith(params string[] secrets)
    {
        var expected = secrets.Select(secret => "v1=" + Convert.ToHexStringLower(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{SignedAt}.{Body}"))));
        Assert.Equal(expected, Signature.Split(',')[1..]);
    }
}

/// <summary>Stands in for every tenant's webhook address. Answers 204 unless told otherwise for a host.</summary>
public sealed class WebhookReceiver : HttpMessageHandler
{
    private readonly ConcurrentQueue<ReceivedWebhook> _received = new();

    public ConcurrentDictionary<string, Func<CancellationToken, Task<HttpResponseMessage>>> Answers { get; } = new();

    public IReadOnlyList<ReceivedWebhook> For(TestTenant tenant) => [.. _received.Where(r => r.Host == tenant.WebhookHost)];

    public void Answer(TestTenant tenant, HttpStatusCode status) =>
        Answers[tenant.WebhookHost] = _ => Task.FromResult(new HttpResponseMessage(status));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        _received.Enqueue(new ReceivedWebhook(
            request.RequestUri!.Host,
            request.Headers.GetValues("Vision-Event-Id").Single(),
            request.Headers.GetValues("Vision-Signature").Single(),
            await request.Content!.ReadAsStringAsync(cancellationToken),
            request.Content.Headers.ContentType?.ToString(),
            request.Method));
        return Answers.TryGetValue(request.RequestUri.Host, out var answer) ? await answer(cancellationToken) : new HttpResponseMessage(HttpStatusCode.NoContent);
    }
}

/// <summary>Keeps every log line of the API, its values and exceptions included.</summary>
public sealed class LogCapture : ILoggerProvider
{
    private readonly ConcurrentQueue<string> _lines = new();

    public string Text => string.Join('\n', _lines);

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose()
    {
    }

    private sealed class Logger(LogCapture capture, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            capture._lines.Enqueue($"{logLevel} {category}: {formatter(state, exception)} {exception}");
    }
}

/// <summary>Calls the API as Cloud Scheduler does.</summary>
public static class TimerCalls
{
    public const string Identity = "vision-timer@vision-test.iam.gserviceaccount.com";

    public static async Task<(HttpStatusCode Status, JsonNode? Body)> TimerPostAsync(this JobsApi api, string? token = null)
    {
        using var client = api.CreateClient();
        using var message = new HttpRequestMessage(HttpMethod.Post, "/internal/timer/tick");
        if (token != "")
        {
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token ?? WorkerCalls.Token(email: Identity));
        }

        using var response = await client.SendAsync(message, TestContext.Current.CancellationToken);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return (response.StatusCode, response.StatusCode == HttpStatusCode.OK ? JsonNode.Parse(text) : null);
    }

    /// <summary>A tick that has to work; returns its counts.</summary>
    public static async Task<JsonNode> TickAsync(this JobsApi api)
    {
        var (status, body) = await api.TimerPostAsync();
        Assert.Equal(HttpStatusCode.OK, status);
        return body!;
    }
}
