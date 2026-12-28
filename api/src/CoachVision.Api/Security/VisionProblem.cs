using System.Text.Json;
using System.Text.Json.Serialization;

namespace CoachVision.Api.Security;

/// <summary>
/// RFC 9457 problem bodies in the exact shape <c>contracts/openapi/vision-v1.yaml</c>'s
/// <c>Problem</c> schema and its named responses (<c>Unauthorized</c>, <c>VideoTooLarge</c>,
/// <c>TooManyRequests</c>) describe, written directly rather than through
/// <c>IProblemDetailsService</c> so every field (including the contract's own <c>code</c>
/// extension) is under this type's control. <c>detail</c> is a string the contract says is
/// absent when there's nothing to say, not null, so it's omitted rather than serialised as null.
/// </summary>
public static class VisionProblem
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static async Task WriteAsync(HttpContext context, int status, string type, string title, string code, string? detail = null, CancellationToken cancellationToken = default, IReadOnlyList<FieldError>? errors = null)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/problem+json";
        var body = new
        {
            type = $"https://vision-api.invalid/problems/{type}",
            title,
            status,
            code,
            detail,
            errors,
        };
        await context.Response.WriteAsync(JsonSerializer.Serialize(body, SerializerOptions), cancellationToken);
    }

    /// <summary>
    /// The one body every authentication failure gets: missing, malformed, unknown, revoked, or
    /// the wrong kind for this environment's key — the contract says never to distinguish which.
    /// </summary>
    public static Task WriteUnauthorizedAsync(HttpContext context, CancellationToken cancellationToken = default) =>
        WriteAsync(context, StatusCodes.Status401Unauthorized, "unauthorized", "Unauthorized", "unauthorized", cancellationToken: cancellationToken);

    public static Task WriteRateLimitedAsync(HttpContext context, int retryAfterSeconds, string? detail = null, CancellationToken cancellationToken = default)
    {
        context.Response.Headers.RetryAfter = retryAfterSeconds.ToString();
        return WriteAsync(context, StatusCodes.Status429TooManyRequests, "rate-limited", "Too many requests", "rate_limited", detail, cancellationToken);
    }

    /// <summary>The contract's one generic body for a malformed request body (`400`): unknown
    /// property, unknown enum value, a field combination the schema refuses, missing or absent
    /// body.</summary>
    public static Task WriteInvalidRequestAsync(HttpContext context, string? detail = null, CancellationToken cancellationToken = default) =>
        WriteAsync(context, StatusCodes.Status400BadRequest, "invalid-request", "Invalid request", "invalid_request", detail, cancellationToken);

    /// <summary>The same `400`, naming every field that is wrong; <c>detail</c> repeats the first.</summary>
    public static Task WriteInvalidFieldsAsync(HttpContext context, IReadOnlyList<FieldError> errors, CancellationToken cancellationToken = default) =>
        WriteAsync(context, StatusCodes.Status400BadRequest, "invalid-request", "Invalid request", "invalid_request", $"{errors[0].Pointer}: {errors[0].Detail}", cancellationToken, errors);

    /// <summary>The `Idempotency-Key` was already used with a different body (`409`).</summary>
    public static Task WriteIdempotencyConflictAsync(HttpContext context, CancellationToken cancellationToken = default) =>
        WriteAsync(context, StatusCodes.Status409Conflict, "idempotency-conflict", "Idempotency key reused", "idempotency_conflict", cancellationToken: cancellationToken);

    /// <summary>A media type Vision doesn't read (`422`).</summary>
    public static Task WriteUnsupportedVideoAsync(HttpContext context, CancellationToken cancellationToken = default) =>
        WriteAsync(context, StatusCodes.Status422UnprocessableEntity, "unsupported-video", "Unsupported video type", "unsupported_video", "Use video/mp4 or video/quicktime.", cancellationToken);

    /// <summary>The job exists (for this tenant) but isn't `completed`, so there is no result to
    /// label yet (`409`).</summary>
    public static Task WriteJobNotCompletedAsync(HttpContext context, CancellationToken cancellationToken = default) =>
        WriteAsync(context, StatusCodes.Status409Conflict, "job-not-completed", "Job not completed", "job_not_completed", cancellationToken: cancellationToken);

    /// <summary>No such job for this tenant: never existed, belongs to another tenant, or was
    /// deleted — the contract requires a client can't tell these apart (`404`).</summary>
    public static Task WriteNotFoundAsync(HttpContext context, CancellationToken cancellationToken = default) =>
        WriteAsync(context, StatusCodes.Status404NotFound, "not-found", "Not found", "not_found", cancellationToken: cancellationToken);

    public static Task WriteVideoTooLargeAsync(HttpContext context, long limitBytes, CancellationToken cancellationToken = default) =>
        WriteAsync(context, StatusCodes.Status413PayloadTooLarge, "video-too-large", "Video too large", "video_too_large", $"The limit is {limitBytes} bytes.", cancellationToken);

    /// <summary>
    /// The service can't authenticate anyone right now (for example, no database is configured):
    /// a different failure from a bad key, so it isn't reported as 401 — a tenant shouldn't read
    /// "your key is wrong" when the real problem is the service's own.
    /// </summary>
    public static Task WriteServiceUnavailableAsync(HttpContext context, CancellationToken cancellationToken = default) =>
        WriteAsync(context, StatusCodes.Status503ServiceUnavailable, "service-unavailable", "Service unavailable", "service_unavailable", cancellationToken: cancellationToken);
}

/// <summary>One invalid field of a request body (contract: <c>Problem.errors</c>).</summary>
/// <param name="Pointer">JSON Pointer to the field.</param>
/// <param name="Detail">What is wrong with it.</param>
public sealed record FieldError(string Pointer, string Detail);
