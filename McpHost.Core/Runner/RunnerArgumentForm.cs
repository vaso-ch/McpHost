using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace McpHost.Core.Runner;

public enum RunnerFieldKind { String, Integer, Number, Boolean, Json }

public sealed record RunnerFieldChoice(string Label, string Json);

public sealed record RunnerArgumentField(
    string Name, string Label, string Description, bool Required, bool Nullable,
    RunnerFieldKind Kind, decimal? Minimum, decimal? Maximum, int? MinLength, int? MaxLength,
    string? Format, ImmutableArray<RunnerFieldChoice> Choices)
{
    public string Hint
    {
        get
        {
            var parts = new List<string> { Required ? "Required" : "Optional", Kind.ToString().ToLowerInvariant() };
            if (Nullable) parts.Add("null allowed");
            if (Minimum is { } minimum) parts.Add("min " + minimum.ToString(CultureInfo.InvariantCulture));
            if (Maximum is { } maximum) parts.Add("max " + maximum.ToString(CultureInfo.InvariantCulture));
            if (MinLength is { } minLength) parts.Add("min length " + minLength);
            if (MaxLength is { } maxLength) parts.Add("max length " + maxLength);
            if (!string.IsNullOrWhiteSpace(Format)) parts.Add(Format);
            return string.Join(" · ", parts);
        }
    }
}

/// <summary>Builds a transient argument form from the standard MCP tool inputSchema.</summary>
public sealed class RunnerArgumentForm(ImmutableArray<RunnerArgumentField> fields)
{
    public const string ExplicitNull = "\u0000";
    public ImmutableArray<RunnerArgumentField> Fields { get; } = fields;

    public static bool TryCreate(string inputSchema, out RunnerArgumentForm? form, out string error)
    {
        form = null; error = "";
        try
        {
            using var document = JsonDocument.Parse(inputSchema);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("type", out var type) || type.GetString() != "object")
            { error = "This tool's schema needs the JSON editor."; return false; }
            if (UsesUnsupportedRules(root) ||
                root.TryGetProperty("additionalProperties", out var extras) && extras.ValueKind != JsonValueKind.False)
            { error = "This tool's schema needs the JSON editor."; return false; }
            var hasProperties = root.TryGetProperty("properties", out var properties);
            if (hasProperties && properties.ValueKind != JsonValueKind.Object)
            { error = "This tool's schema needs the JSON editor."; return false; }
            var required = root.TryGetProperty("required", out var names) && names.ValueKind == JsonValueKind.Array
                ? names.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString()!).ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
            var fields = ImmutableArray.CreateBuilder<RunnerArgumentField>();
            IEnumerable<JsonProperty> listed = hasProperties ? properties.EnumerateObject() : Enumerable.Empty<JsonProperty>();
            foreach (var property in listed)
            {
                if (property.Value.ValueKind != JsonValueKind.Object)
                { error = "This tool's schema needs the JSON editor."; return false; }
                var schema = property.Value;
                if (UsesUnsupportedRules(schema))
                { error = "This tool's schema needs the JSON editor."; return false; }
                var types = schema.TryGetProperty("type", out var fieldType)
                    ? fieldType.ValueKind == JsonValueKind.String ? [fieldType.GetString()!]
                    : fieldType.ValueKind == JsonValueKind.Array
                        ? fieldType.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                            .Select(item => item.GetString()!).ToArray() : Array.Empty<string>()
                    : Array.Empty<string>();
                if (types.Count(value => value != "null") > 1)
                { error = "This tool's schema needs the JSON editor."; return false; }
                var kind = types.FirstOrDefault(value => value != "null") switch
                {
                    "string" => RunnerFieldKind.String,
                    "integer" => RunnerFieldKind.Integer,
                    "number" => RunnerFieldKind.Number,
                    "boolean" => RunnerFieldKind.Boolean,
                    _ => RunnerFieldKind.Json
                };
                var choices = ImmutableArray.CreateBuilder<RunnerFieldChoice>();
                if (schema.TryGetProperty("enum", out var values) && values.ValueKind == JsonValueKind.Array)
                    foreach (var choice in values.EnumerateArray())
                        choices.Add(new(choice.ValueKind == JsonValueKind.String ? choice.GetString()! : choice.GetRawText(),
                            choice.GetRawText()));
                var nullable = types.Contains("null", StringComparer.Ordinal) ||
                    choices.Any(choice => choice.Json == "null");
                fields.Add(new(property.Name, property.Name.Replace('_', ' '),
                    schema.TryGetProperty("description", out var description) && description.ValueKind == JsonValueKind.String
                        ? description.GetString() ?? "" : "",
                    required.Contains(property.Name), nullable, kind,
                    Decimal(schema, "minimum"), Decimal(schema, "maximum"),
                    Integer(schema, "minLength"), Integer(schema, "maxLength"),
                    schema.TryGetProperty("format", out var format) && format.ValueKind == JsonValueKind.String
                        ? format.GetString() : null, choices.ToImmutable()));
            }
            if (required.Except(fields.Select(field => field.Name), StringComparer.Ordinal).Any())
            { error = "This tool's schema needs the JSON editor."; return false; }
            form = new(fields.ToImmutable());
            return true;
        }
        catch (JsonException) { error = "This tool's schema is invalid; use the JSON editor."; return false; }
        catch (InvalidOperationException) { error = "This tool's schema needs the JSON editor."; return false; }
    }

    public bool TrySerialize(IReadOnlyDictionary<string, string?> values, out string json, out string error)
    {
        json = "{}"; error = "";
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var field in Fields)
            {
                if (!values.TryGetValue(field.Name, out var input) || input is null)
                {
                    if (field.Required) { error = field.Label + " is required."; return false; }
                    continue;
                }
                if (!TryValue(field, input, out var value, out error)) return false;
                writer.WritePropertyName(field.Name);
                value.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        json = Encoding.UTF8.GetString(stream.ToArray());
        return true;
    }

    public bool TryLoad(string json, out Dictionary<string, string?> values, out string error)
    {
        values = new(StringComparer.Ordinal); error = "";
        if (!McpRunnerClient.TryArguments(json, out var arguments, out error)) return false;
        foreach (var property in arguments.EnumerateObject())
        {
            var field = Fields.FirstOrDefault(item => item.Name == property.Name);
            if (field is null) { error = "The JSON contains a field not shown in the form: " + property.Name; return false; }
            var input = property.Value.ValueKind == JsonValueKind.Null && field.Choices.Length == 0
                ? ExplicitNull : field.Choices.Length != 0 || field.Kind != RunnerFieldKind.String
                ? property.Value.GetRawText() : property.Value.GetString();
            if (input is not null && !TryValue(field, input, out _, out error)) return false;
            values[field.Name] = input;
        }
        return true;
    }

    private static bool TryValue(RunnerArgumentField field, string input, out JsonElement value, out string error)
    {
        value = default; error = "";
        try
        {
            if (input == ExplicitNull)
            {
                if (!field.Nullable) { error = field.Label + " cannot be null."; return false; }
                value = JsonSerializer.SerializeToElement<object?>(null);
                return true;
            }
            if (field.Choices.Length != 0)
            {
                if (!field.Choices.Any(choice => choice.Json == input))
                { error = field.Label + " must be selected from the listed values."; return false; }
                value = JsonSerializer.Deserialize<JsonElement>(input);
            }
            else if (field.Kind == RunnerFieldKind.String)
                value = JsonSerializer.SerializeToElement(input);
            else if (field.Kind == RunnerFieldKind.Boolean)
            {
                if (input is not ("true" or "false") && !(field.Nullable && input == "null"))
                { error = field.Label + " must be true or false."; return false; }
                value = JsonSerializer.Deserialize<JsonElement>(input);
            }
            else
            {
                using var document = JsonDocument.Parse(input);
                value = document.RootElement.Clone();
            }
            if (value.ValueKind == JsonValueKind.Null && field.Nullable) return true;
            if (field.Kind == RunnerFieldKind.String && value.ValueKind == JsonValueKind.String)
            {
                var length = value.GetString()!.Length;
                if (length < (field.MinLength ?? 0) || length > (field.MaxLength ?? int.MaxValue))
                { error = field.Label + " is outside the allowed length."; return false; }
            }
            else if (field.Kind is RunnerFieldKind.Integer or RunnerFieldKind.Number)
            {
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetDecimal(out var number) ||
                    field.Kind == RunnerFieldKind.Integer && decimal.Truncate(number) != number ||
                    field.Minimum is { } min && number < min || field.Maximum is { } max && number > max)
                { error = field.Label + " is outside the allowed numeric range."; return false; }
            }
            else if (field.Kind == RunnerFieldKind.Boolean && value.ValueKind != JsonValueKind.True &&
                     value.ValueKind != JsonValueKind.False)
            { error = field.Label + " must be true or false."; return false; }
            else if (field.Kind == RunnerFieldKind.Json && value.ValueKind is JsonValueKind.Undefined)
            { error = field.Label + " must contain JSON."; return false; }
            return true;
        }
        catch (JsonException) { error = field.Label + " contains invalid JSON."; return false; }
    }

    private static decimal? Decimal(JsonElement schema, string name)
        => schema.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
           value.TryGetDecimal(out var number) ? number : null;
    private static int? Integer(JsonElement schema, string name)
        => schema.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
           value.TryGetInt32(out var number) ? number : null;

    private static bool UsesUnsupportedRules(JsonElement schema)
    {
        string[] unsupported = ["$ref", "allOf", "anyOf", "oneOf", "not", "if", "then", "else",
            "const", "pattern", "patternProperties", "dependentRequired", "dependentSchemas",
            "exclusiveMinimum", "exclusiveMaximum", "multipleOf", "minProperties", "maxProperties",
            "minItems", "maxItems", "uniqueItems"];
        return unsupported.Any(name => schema.TryGetProperty(name, out _));
    }
}
