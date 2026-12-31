using System.Text.Json;
using Merchello.Core.Mcp.Protocol;

namespace Merchello.Core.Mcp.Tools.Read;

/// <summary>
/// Checks the arguments of a read tool against the input schema that the tool publishes. Without this check a filter
/// with an unknown name or value would be ignored, and the assistant would present the unfiltered list as the answer.
/// </summary>
internal static class McpToolArgumentValidator
{
    /// <summary>
    /// Returns an error that names the allowed values, or null when all arguments can be used.
    /// </summary>
    public static McpToolResult? Validate(IMcpTool tool, JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        using var schema = JsonDocument.Parse(tool.InputSchemaJson);
        if (!schema.RootElement.TryGetProperty("properties", out var properties))
        {
            return null;
        }

        foreach (var argument in arguments.EnumerateObject())
        {
            if (!properties.TryGetProperty(argument.Name, out var definition))
            {
                var names = string.Join(", ", properties.EnumerateObject().Select(p => p.Name));
                return McpToolResult.Error("invalid_params", $"Unknown argument '{argument.Name}'. Use: {names}.");
            }

            if (argument.Value.ValueKind != JsonValueKind.Null &&
                !string.IsNullOrWhiteSpace(argument.Value.ToString()) &&
                DescribeProblem(definition, arguments, argument) is { } problem)
            {
                return McpToolResult.Error("invalid_params", problem);
            }
        }

        return null;
    }

    /// <summary>
    /// Checks a value that the tool has already translated, for a filter that also takes other spellings than its schema lists.
    /// </summary>
    public static McpToolResult? ValidateChoice(IMcpTool tool, string name, string value)
    {
        using var schema = JsonDocument.Parse(tool.InputSchemaJson);
        var definition = schema.RootElement.GetProperty("properties").GetProperty(name);
        return DescribeUnknownChoice(definition.GetProperty("enum"), name, value) is { } problem
            ? McpToolResult.Error("invalid_params", problem)
            : null;
    }

    private static string? DescribeUnknownChoice(JsonElement allowed, string name, string value)
    {
        var allowedValues = allowed.EnumerateArray().Select(v => v.GetString()!).ToList();
        return allowedValues.Contains(value.Trim(), StringComparer.OrdinalIgnoreCase)
            ? null
            : $"Unknown {name} '{value}'. Use one of: {string.Join(", ", allowedValues)}.";
    }

    private static string? DescribeProblem(JsonElement definition, JsonElement arguments, JsonProperty argument)
    {
        var name = argument.Name;
        if (definition.TryGetProperty("enum", out var allowed))
        {
            return DescribeUnknownChoice(allowed, name, argument.Value.ToString());
        }

        var expected = GetText(definition, "format") ?? GetText(definition, "type");
        return expected switch
        {
            "uuid" when McpToolJsonHelper.GetOptionalGuid(arguments, name) is null => $"{name} must be a UUID.",
            "date-time" when McpToolJsonHelper.GetOptionalDateTimeUtc(arguments, name) is null =>
                $"{name} must be an ISO-8601 date, for example 2026-01-31T00:00:00Z.",
            "number" when McpToolJsonHelper.GetOptionalDecimal(arguments, name) is null => $"{name} must be a number.",
            "integer" when McpToolJsonHelper.ReadWholeNumber(argument.Value) is null => $"{name} must be a whole number.",
            "boolean" when McpToolJsonHelper.GetOptionalBool(arguments, name) is null => $"{name} must be true or false.",
            _ => null
        };
    }

    private static string? GetText(JsonElement definition, string name) =>
        definition.TryGetProperty(name, out var value) ? value.GetString() : null;
}
