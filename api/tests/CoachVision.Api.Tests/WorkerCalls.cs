using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CoachVision.Analysis;
using CoachVision.Analysis.Tests;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace CoachVision.Api.Tests;

/// <summary>Calls the API as the worker does: with an ID token like Google's, signed by a key of this test run.</summary>
public static class WorkerCalls
{
    public const string Audience = "https://vision-api.invalid";
    public const string Identity = "vision-worker-runtime@vision-test.iam.gserviceaccount.com";

    private static readonly RsaSecurityKey Key = new(RSA.Create(2048)) { KeyId = "test" };

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>Stands in for Google's published keys, which the API otherwise fetches.</summary>
    public static void TrustTestKey(IServiceCollection services) =>
        services.Configure<JwtBearerOptions>("VisionWorker", options =>
        {
            options.Configuration = new OpenIdConnectConfiguration { Issuer = "https://accounts.google.com" };
            options.Configuration.SigningKeys.Add(Key);
        });

    public static string Token(
        string audience = Audience,
        string? email = Identity,
        bool verified = true,
        string issuer = "https://accounts.google.com",
        SecurityKey? key = null,
        double expiresInMinutes = 60)
    {
        var claims = new Dictionary<string, object> { ["sub"] = "1", ["email_verified"] = verified };
        if (email is not null)
        {
            claims["email"] = email;
        }

        var expires = DateTime.UtcNow.AddMinutes(expiresInMinutes);
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            Claims = claims,
            IssuedAt = expires.AddHours(-1),
            NotBefore = expires.AddHours(-1),
            Expires = expires,
            SigningCredentials = new SigningCredentials(key ?? Key, SecurityAlgorithms.RsaSha256),
        });
    }

    public static async Task<(HttpStatusCode Status, JsonNode? Body)> WorkerPostAsync(this JobsApi api, string call, string body, string? token = null)
    {
        using var client = api.CreateClient();
        using var message = new HttpRequestMessage(HttpMethod.Post, $"/internal/worker/{call}") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (token != "")
        {
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token ?? Token());
        }

        using var response = await client.SendAsync(message, TestContext.Current.CancellationToken);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return (response.StatusCode, response.StatusCode == HttpStatusCode.OK ? JsonNode.Parse(text) : null);
    }

    /// <summary>A call that has to work; returns the instruction.</summary>
    public static async Task<JsonNode> WorkerAsync(this JobsApi api, string call, JsonObject body)
    {
        var (status, answer) = await api.WorkerPostAsync(call, body.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status);
        return answer!;
    }

    public static Task<JsonNode> ArrivedAsync(this JobsApi api, string objectName) =>
        api.WorkerAsync("arrived", new JsonObject { ["object"] = objectName });

    public static Task<JsonNode> ProcessingAsync(this JobsApi api, string objectName, double durationS = 5) =>
        api.WorkerAsync("processing", new JsonObject
        {
            ["object"] = objectName,
            ["video"] = new JsonObject { ["durationS"] = durationS, ["frameRate"] = 30, ["width"] = 2160, ["height"] = 3840 },
        });

    public static Task<JsonNode> AnalysedAsync(this JobsApi api, string objectName, RawOutputDocument rawOutput) =>
        api.WorkerAsync("outcome", new JsonObject { ["object"] = objectName, ["rawOutput"] = JsonSerializer.SerializeToNode(rawOutput, Json) });

    public static Task<JsonNode> FailedAsync(this JobsApi api, string objectName, string failure) =>
        api.WorkerAsync("outcome", new JsonObject { ["object"] = objectName, ["failure"] = failure });

    /// <summary>What a worker run on a squat clip of two reps gives, for this job.</summary>
    public static RawOutputDocument RawOutput(string jobId, bool plate = true, int frames = 300, int barReps = 2)
    {
        Func<double, double> shoulders = SyntheticClipBuilder.Reps(2, 2.5, 250);
        var bar = SyntheticClipBuilder.Reps(barReps, 2.5, 250);
        var made = SyntheticClipBuilder.Build(frames, shoulders, barYOf: t => bar(t) - SyntheticClipBuilder.BarAboveShoulders, includeBar: plate);
        return new RawOutputDocument { SchemaVersion = made.SchemaVersion, JobId = jobId, Worker = made.Worker, Video = made.Video, Frames = made.Frames };
    }
}
