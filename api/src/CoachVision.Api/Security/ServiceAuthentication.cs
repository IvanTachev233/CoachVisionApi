using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;

namespace CoachVision.Api.Security;

/// <summary>
/// Lets in Vision's own callers, each to its own endpoints and nobody else: a Google-signed ID token,
/// made for this API (<c>Vision:WorkerAudience</c>, the API's own URL), of the video worker's runtime
/// identity (<c>Vision:WorkerIdentity</c>) or the timer's (<c>Vision:TimerIdentity</c>). With the
/// audience or an identity unset, nobody gets in there. Google's keys are fetched on the first such
/// call, not at start.
/// </summary>
public static class ServiceAuthentication
{
    public const string SchemeName = "VisionWorker";
    public const string WorkerPolicyName = "VisionWorker";
    public const string TimerPolicyName = "VisionTimer";

    private const string Issuer = "https://accounts.google.com";

    public static IServiceCollection AddServiceAuthentication(this IServiceCollection services)
    {
        services.AddAuthentication().AddJwtBearer(SchemeName, options =>
        {
            options.Authority = Issuer;
            options.MapInboundClaims = false;
        });
        // Read when first needed, so that a test host's settings count (as in Program.cs).
        services.AddOptions<JwtBearerOptions>(SchemeName).Configure<IConfiguration>((options, configuration) =>
            options.TokenValidationParameters.ValidAudience = configuration["Vision:WorkerAudience"] is { Length: > 0 } audience ? audience : null);

        services.AddOptions<AuthorizationOptions>().Configure<IConfiguration>((options, configuration) =>
        {
            AddPolicy(WorkerPolicyName, "Vision:WorkerIdentity");
            AddPolicy(TimerPolicyName, "Vision:TimerIdentity");

            void AddPolicy(string name, string setting) => options.AddPolicy(name, policy => policy
                .AddAuthenticationSchemes(SchemeName)
                .RequireAuthenticatedUser()
                .RequireAssertion(context =>
                    configuration[setting] is { Length: > 0 } identity
                    && context.User.HasClaim("email", identity)
                    && context.User.FindFirst("email_verified")?.Value is "true" or "True"));
        });
        services.AddAuthorization();
        return services;
    }
}
