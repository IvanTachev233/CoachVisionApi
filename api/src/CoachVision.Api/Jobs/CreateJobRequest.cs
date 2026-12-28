using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using CoachVision.Api.Security;

namespace CoachVision.Api.Jobs;

/// <summary>
/// The contract's <c>CreateJobRequest</c>, defaults filled in. Parsed by hand, as in
/// <c>LabelsEndpoint</c>, so that every violation comes back as the contract's 400 with the
/// field's JSON pointer.
/// </summary>
public sealed record CreateJobRequest(
    string Lift,
    string[] Features,
    string SubjectId,
    bool TrainingAllowed,
    int? PlateDiameterMm,
    string ContentType,
    long SizeBytes,
    string UploadMode,
    string? ClientReference)
{
    private static readonly string[] Lifts = ["squat", "bench_press", "deadlift", "overhead_press", "other"];
    private static readonly string[] KnownFeatures = ["bar_path", "velocity", "rep_count", "verification_checks"];
    private static readonly string[] UploadModes = ["single", "resumable"];

    private static readonly string[] RequestProperties = ["lift", "features", "subjectId", "trainingAllowed", "equipment", "video", "clientReference"];
    private static readonly string[] VideoProperties = ["contentType", "sizeBytes", "uploadMode"];

    // Leaves absent fields out, so an optional field added later doesn't change the hash of a
    // request that doesn't use it.
    private static readonly JsonSerializerOptions HashOptions = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>The same for two requests that ask for the same thing, however they are written.</summary>
    public byte[] Hash() => SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this, HashOptions));

    /// <summary>The request, or what is wrong with it.</summary>
    public static async Task<(CreateJobRequest? Request, IReadOnlyList<FieldError> Errors, string? Error)> ReadAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        JsonDocument document;
        try
        {
            document = await JsonDocument.ParseAsync(request.Body, new JsonDocumentOptions { AllowDuplicateProperties = false }, cancellationToken);
        }
        catch (JsonException)
        {
            return (null, [], "The request body is not valid JSON.");
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (null, [], "The request body must be a JSON object.");
            }

            var errors = new List<FieldError>();
            var parsed = Parse(document.RootElement, errors);
            return errors.Count == 0 ? (parsed, [], null) : (null, errors, null);
        }
    }

    private static CreateJobRequest Parse(JsonElement root, List<FieldError> errors)
    {
        var lift = OneOf(root, "lift", "", Lifts, errors);
        var features = ReadFeatures(root, errors);
        var subjectId = Identifier(root, "subjectId", errors);
        if (subjectId is null && !root.TryGetProperty("subjectId", out _))
        {
            errors.Add(new FieldError("/subjectId", "is required."));
        }
        else if (subjectId is "." or "..")
        {
            // Part of the video's path, where HTTP clients resolve these before sending.
            errors.Add(new FieldError("/subjectId", "can't be \".\" or \"..\"."));
        }

        var trainingAllowed = false;
        if (!root.TryGetProperty("trainingAllowed", out var training))
        {
            errors.Add(new FieldError("/trainingAllowed", "is required."));
        }
        else if (training.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            errors.Add(new FieldError("/trainingAllowed", "must be true or false."));
        }
        else
        {
            trainingAllowed = training.GetBoolean();
        }

        var plateDiameterMm = ReadPlateDiameter(root, errors);
        var (contentType, sizeBytes, uploadMode) = ReadVideo(root, errors);
        var clientReference = Identifier(root, "clientReference", errors);
        RefuseUnknown(root, "", RequestProperties, errors);

        return new CreateJobRequest(lift, features, subjectId ?? "", trainingAllowed, plateDiameterMm, contentType, sizeBytes, uploadMode, clientReference);
    }

    private static string[] ReadFeatures(JsonElement root, List<FieldError> errors)
    {
        if (!root.TryGetProperty("features", out var element))
        {
            errors.Add(new FieldError("/features", "is required."));
            return [];
        }

        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() == 0)
        {
            errors.Add(new FieldError("/features", "must be a list of at least one feature."));
            return [];
        }

        var features = new List<string>();
        foreach (var (index, item) in element.EnumerateArray().Index())
        {
            var feature = item.ValueKind == JsonValueKind.String ? item.GetString()! : item.GetRawText();
            if (item.ValueKind != JsonValueKind.String || !KnownFeatures.Contains(feature))
            {
                errors.Add(new FieldError($"/features/{index}", $"\"{Shorten(feature)}\" is not a feature."));
            }
            else if (features.Contains(feature))
            {
                errors.Add(new FieldError($"/features/{index}", $"\"{feature}\" is repeated."));
            }

            features.Add(feature);
        }

        return [.. features];
    }

    private static int? ReadPlateDiameter(JsonElement root, List<FieldError> errors)
    {
        if (!root.TryGetProperty("equipment", out var equipment))
        {
            return null;
        }

        if (equipment.ValueKind != JsonValueKind.Object)
        {
            errors.Add(new FieldError("/equipment", "must be an object."));
            return null;
        }

        if (!equipment.TryGetProperty("plateDiameterMm", out var diameter))
        {
            return null;
        }

        if (diameter.ValueKind == JsonValueKind.Number && diameter.TryGetInt32(out var millimetres) && millimetres is >= 200 and <= 500)
        {
            return millimetres;
        }

        errors.Add(new FieldError("/equipment/plateDiameterMm", "must be a whole number from 200 to 500."));
        return null;
    }

    private static (string ContentType, long SizeBytes, string UploadMode) ReadVideo(JsonElement root, List<FieldError> errors)
    {
        const string Single = "single";
        if (!root.TryGetProperty("video", out var video))
        {
            errors.Add(new FieldError("/video", "is required."));
            return ("", 0, Single);
        }

        if (video.ValueKind != JsonValueKind.Object)
        {
            errors.Add(new FieldError("/video", "must be an object."));
            return ("", 0, Single);
        }

        // Only that it is a string: one Vision doesn't read is the contract's 422, not a 400.
        var contentType = "";
        if (video.TryGetProperty("contentType", out var type) && type.ValueKind == JsonValueKind.String)
        {
            contentType = type.GetString()!;
        }
        else
        {
            errors.Add(new FieldError("/video/contentType", "is required, as text."));
        }

        // Only that it is positive: one over the tenant's limit is the contract's 413.
        long sizeBytes = 0;
        if (!video.TryGetProperty("sizeBytes", out var size) || size.ValueKind != JsonValueKind.Number || !size.TryGetInt64(out sizeBytes) || sizeBytes < 1)
        {
            errors.Add(new FieldError("/video/sizeBytes", "is required, as a whole number of bytes above 0."));
        }

        var uploadMode = video.TryGetProperty("uploadMode", out _) ? OneOf(video, "uploadMode", "/video", UploadModes, errors) : Single;
        RefuseUnknown(video, "/video", VideoProperties, errors);
        return (contentType, sizeBytes, uploadMode);
    }

    private static string OneOf(JsonElement parent, string name, string at, string[] allowed, List<FieldError> errors)
    {
        if (parent.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.String && allowed.Contains(element.GetString()))
        {
            return element.GetString()!;
        }

        errors.Add(new FieldError($"{at}/{name}", $"must be one of: {string.Join(", ", allowed)}."));
        return "";
    }

    /// <summary>An optional id made of the characters the contract allows; null when absent or wrong.</summary>
    private static string? Identifier(JsonElement root, string name, List<FieldError> errors)
    {
        if (!root.TryGetProperty(name, out var element))
        {
            return null;
        }

        if (element.ValueKind == JsonValueKind.String && VisionIdentifier.IsValid(element.GetString()!, minLength: 1))
        {
            return element.GetString();
        }

        errors.Add(new FieldError($"/{name}", "must be 1 to 128 letters, digits, \".\", \"_\", \":\" or \"-\"."));
        return null;
    }

    private static void RefuseUnknown(JsonElement parent, string at, string[] known, List<FieldError> errors)
    {
        foreach (var property in parent.EnumerateObject().Where(p => !known.Contains(p.Name)))
        {
            // "~" and "/" have a meaning in a JSON pointer.
            errors.Add(new FieldError($"{at}/{Shorten(property.Name).Replace("~", "~0").Replace("/", "~1")}", "is not a known property."));
        }
    }

    private static string Shorten(string text) => text.Length <= 64 ? text : text[..64];
}

/// <summary>The contract's pattern for ids a tenant chooses: <c>^[A-Za-z0-9._:-]+$</c>, up to 128 long.</summary>
public static class VisionIdentifier
{
    public static bool IsValid(string text, int minLength) =>
        text.Length >= minLength && text.Length <= 128 && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or ':' or '-');
}
