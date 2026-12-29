using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;

namespace CoachVision.Api.Security;

/// <summary>
/// Lets in the video worker and nobody else: a Google-signed ID token, made for this API
/// (<c>Vision:WorkerAudience</c>, the API's own URL), of the worker's runtime identity
/// (<c>Vision:WorkerIdentity</c>). With either unset, nobody gets in. Google's keys are fetched on
/// the first such call, not at start.
/// </summary>
public static class WorkerAuthentication
{
    public const string SchemeName = "VisionWorker";
    public const string PolicyName = "VisionWorker";

    private const string Issuer = "https://accounts.google.com";

    public static IServiceCollection AddWorkerAuthentication(this IServiceCollection services)
    {
        services.AddAuthentication().AddJwtBearer(SchemeName, options =>
        {
            options.Authority = Issuer;
            options.MapInboundClaims = false;
        });
        // Read when first needed, so that a test host's settings count (as in Program.cs).
        services.AddOptions<JwtBearerOptions>(SchemeName).Configure<IConfiguration>((options, configuration) =>
            options.TokenValidationParameters.ValidAudience = configuration["Vision:WorkerAudience"] is { Length: > 0 } audience ? audience : null);

        services.AddOptions<AuthorizationOptions>().Configure<IConfiguration>((options, configuration) => options.AddPolicy(PolicyName, policy => policy
            .AddAuthenticationSchemes(SchemeName)
            .RequireAuthenticatedUser()
            .RequireAssertion(context =>
                configuration["Vision:WorkerIdentity"] is { Length: > 0 } identity
                && context.User.HasClaim("email", identity)
                && context.User.FindFirst("email_verified")?.Value is "true" or "True")));
        services.AddAuthorization();
        return services;
    }
}
