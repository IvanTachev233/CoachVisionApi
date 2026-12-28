using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace CoachVision.Api.Tests.Contract;

/// <summary>
/// Checks JSON against a schema in <c>contracts/openapi/vision-v1.yaml</c>. Covers the JSON Schema
/// keywords that file uses and throws on any other, so a keyword added to the contract later can't
/// be skipped in silence. Written here because the .NET validator for this schema version now
/// comes with a maintenance-fee licence.
/// </summary>
public static class VisionContract
{
    private static readonly HashSet<string> Annotations = ["description", "title", "summary", "examples", "example", "default", "discriminator"];

    private static readonly JsonObject Document = Load();

    /// <summary>Problems found, as "/json/pointer: what is wrong"; empty when the value is valid.</summary>
    public static IReadOnlyList<string> Validate(string schemaName, JsonNode? value)
    {
        var errors = new List<string>();
        Check(Resolve($"#/components/schemas/{schemaName}"), value, "", errors);
        return errors;
    }

    public static void AssertValid(string schemaName, JsonNode? value)
    {
        var errors = Validate(schemaName, value);
        Assert.True(errors.Count == 0, $"Not a valid {schemaName}:\n{string.Join('\n', errors)}\n{value?.ToJsonString()}");
    }

    public static JsonNode Example(string name) => Resolve($"#/components/examples/{name}")["value"]!.DeepClone();

    /// <summary>The media type and schema the contract gives for one response of one operation.</summary>
    public static (string MediaType, string SchemaName) Response(string path, string method, int status)
    {
        var response = Deref(Document["paths"]![path]![method]!["responses"]![status.ToString(CultureInfo.InvariantCulture)]
            ?? throw new InvalidOperationException($"The contract has no {status} for {method} {path}."));
        var (mediaType, content) = response["content"]!.AsObject().Single();
        return (mediaType, content!["schema"]!["$ref"]!.GetValue<string>().Split('/')[^1]);
    }

    private static void Check(JsonNode schemaNode, JsonNode? value, string at, List<string> errors)
    {
        var schema = schemaNode.AsObject();
        foreach (var (keyword, rule) in schema)
        {
            switch (keyword)
            {
                case "$ref":
                    Check(Resolve(rule!.GetValue<string>()), value, at, errors);
                    break;
                case "type":
                    if (!HasType(value, rule!.GetValue<string>()))
                    {
                        errors.Add($"{at}: is not of type {rule}");
                        return;
                    }

                    break;
                case "const":
                    if (!JsonNode.DeepEquals(rule, value))
                    {
                        errors.Add($"{at}: is not {rule}");
                    }

                    break;
                case "enum":
                    if (!rule!.AsArray().Any(allowed => JsonNode.DeepEquals(allowed, value)))
                    {
                        errors.Add($"{at}: {value} is not one of {rule.ToJsonString()}");
                    }

                    break;
                case "required" when value is JsonObject target:
                    errors.AddRange(rule!.AsArray().Select(name => name!.GetValue<string>()).Where(name => !target.ContainsKey(name)).Select(name => $"{at}/{name}: is missing"));
                    break;
                case "properties" when value is JsonObject target:
                    foreach (var (name, property) in rule!.AsObject())
                    {
                        if (target.TryGetPropertyValue(name, out var child))
                        {
                            Check(property!, child, $"{at}/{name}", errors);
                        }
                    }

                    break;
                case "additionalProperties" when value is JsonObject target:
                    foreach (var (name, child) in target.Where(p => schema["properties"]?.AsObject().ContainsKey(p.Key) != true))
                    {
                        if (rule is JsonObject childSchema)
                        {
                            Check(childSchema, child, $"{at}/{name}", errors);
                        }
                        else if (!rule!.GetValue<bool>())
                        {
                            errors.Add($"{at}/{name}: is not allowed");
                        }
                    }

                    break;
                case "items" when value is JsonArray array:
                    for (var i = 0; i < array.Count; i++)
                    {
                        Check(rule!, array[i], $"{at}/{i}", errors);
                    }

                    break;
                case "minItems" when value is JsonArray array:
                    Require(array.Count >= Number(rule), at, "has too few items", errors);
                    break;
                case "uniqueItems" when value is JsonArray array:
                    Require(array.Select(i => i?.ToJsonString()).Distinct().Count() == array.Count, at, "has repeated items", errors);
                    break;
                case "pattern" when IsString(value, out var text):
                    Require(Regex.IsMatch(text, rule!.GetValue<string>()), at, $"\"{text}\" doesn't match {rule}", errors);
                    break;
                case "minLength" when IsString(value, out var text):
                    Require(text.Length >= Number(rule), at, "is too short", errors);
                    break;
                case "maxLength" when IsString(value, out var text):
                    Require(text.Length <= Number(rule), at, "is too long", errors);
                    break;
                case "format" when IsString(value, out var text):
                    Require(HasFormat(text, rule!.GetValue<string>()), at, $"\"{text}\" is not a {rule}", errors);
                    break;
                case "minimum" when HasType(value, "number"):
                    Require(Number(value) >= Number(rule), at, $"is below {rule}", errors);
                    break;
                case "maximum" when HasType(value, "number"):
                    Require(Number(value) <= Number(rule), at, $"is above {rule}", errors);
                    break;
                case "allOf":
                    foreach (var part in rule!.AsArray())
                    {
                        Check(part!, value, at, errors);
                    }

                    break;
                case "oneOf":
                    var tries = rule!.AsArray().Select(option =>
                    {
                        var found = new List<string>();
                        Check(option!, value, at, found);
                        return found;
                    }).ToList();
                    Require(tries.Count(found => found.Count == 0) == 1, at, $"matches {tries.Count(f => f.Count == 0)} of the allowed shapes, not one ({string.Join("; ", tries.SelectMany(f => f).Take(4))})", errors);
                    break;
                // Keywords for another JSON type than the value's: nothing to check.
                case "required" or "properties" or "additionalProperties" or "items" or "minItems" or "uniqueItems" or "pattern"
                    or "minLength" or "maxLength" or "format" or "minimum" or "maximum":
                    break;
                default:
                    if (!Annotations.Contains(keyword))
                    {
                        throw new NotSupportedException($"The contract uses \"{keyword}\" at {at}, which this checker doesn't know.");
                    }

                    break;
            }
        }
    }

    private static void Require(bool holds, string at, string problem, List<string> errors)
    {
        if (!holds)
        {
            errors.Add($"{at}: {problem}");
        }
    }

    private static bool HasType(JsonNode? value, string type) => type switch
    {
        "object" => value is JsonObject,
        "array" => value is JsonArray,
        "string" => value?.GetValueKind() == JsonValueKind.String,
        "boolean" => value?.GetValueKind() is JsonValueKind.True or JsonValueKind.False,
        "number" => value?.GetValueKind() == JsonValueKind.Number,
        "integer" => value?.GetValueKind() == JsonValueKind.Number && decimal.IsInteger(Number(value)),
        _ => throw new NotSupportedException($"Type {type}."),
    };

    private static bool HasFormat(string text, string format) => format switch
    {
        "uri" => Uri.TryCreate(text, UriKind.Absolute, out _),
        "date-time" => Regex.IsMatch(text, @"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d+)?(Z|[+-]\d\d:\d\d)$"),
        _ => throw new NotSupportedException($"Format {format}."),
    };

    private static bool IsString(JsonNode? value, out string text)
    {
        text = HasType(value, "string") ? value!.GetValue<string>() : "";
        return HasType(value, "string");
    }

    private static decimal Number(JsonNode? value) => decimal.Parse(value!.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture);

    private static JsonNode Deref(JsonNode node) => node["$ref"] is { } reference ? Resolve(reference.GetValue<string>()) : node;

    private static JsonNode Resolve(string reference) =>
        reference.TrimStart('#', '/').Split('/').Aggregate((JsonNode)Document, (node, part) => node[part] ?? throw new InvalidOperationException($"{reference} is not in the contract."));

    private static JsonObject Load()
    {
        var yaml = new YamlStream();
        using var reader = new StreamReader(Path.Combine(AppContext.BaseDirectory, "vision-v1.yaml"));
        yaml.Load(reader);
        return ToJson(yaml.Documents[0].RootNode)!.AsObject();
    }

    private static JsonNode? ToJson(YamlNode node) => node switch
    {
        YamlMappingNode map => new JsonObject(map.Children.Select(c => KeyValuePair.Create(((YamlScalarNode)c.Key).Value!, ToJson(c.Value)))),
        YamlSequenceNode list => new JsonArray([.. list.Children.Select(ToJson)]),
        YamlScalarNode { Style: ScalarStyle.Plain } plain => plain.Value switch
        {
            "true" => true,
            "false" => false,
            "null" or "~" or "" or null => null,
            var text when Regex.IsMatch(text, @"^-?\d+(\.\d+)?$") => JsonNode.Parse(text),
            var text => text,
        },
        YamlScalarNode scalar => scalar.Value,
        _ => throw new NotSupportedException(node.GetType().Name),
    };
}
