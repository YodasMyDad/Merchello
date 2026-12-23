using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.DataSync.Dtos;

namespace Merchello.Core.DataSync.Services;

/// <summary>
/// Removes values copied from a customer's file out of stored DataSync JSON. A mapping needs only the column names.
/// </summary>
internal static class DataSyncStoredMappings
{
    private const string SampleValuesProperty = "sampleValues";
    private const string ColumnMappingsProperty = "columnMappings";
    private const string CellOverridesProperty = "cellOverrides";

    /// <summary>
    /// Text that appears only in JSON that holds at least one sample value.
    /// </summary>
    public const string SampleValueMarker = "\"sampleValues\":[\"";

    /// <summary>
    /// Text that appears only in a run snapshot that holds at least one edited cell.
    /// </summary>
    public const string CellOverrideMarker = "\"cellOverrides\":[{";

    public static List<DataSyncColumnMappingDto> WithoutSampleValues(IEnumerable<DataSyncColumnMappingDto>? mappings) =>
        (mappings ?? []).Select(m => new DataSyncColumnMappingDto
        {
            SourceHeader = m.SourceHeader,
            TargetField = m.TargetField,
            Confidence = m.Confidence
        }).ToList();

    /// <summary>
    /// Empties the sample values in the stored mappings of a session or preset. Everything else is kept.
    /// </summary>
    public static string? StripMappings(string? json) =>
        Edit(json, node => ClearSampleValues(node as JsonArray));

    /// <summary>
    /// Empties the sample values and the cells that staff edited in the stored options of a run that has ended.
    /// </summary>
    public static string? StripRunOptions(string? json) =>
        Edit(json, node =>
        {
            if (node is not JsonObject options)
            {
                return;
            }

            ClearSampleValues(options[ColumnMappingsProperty] as JsonArray);
            if (options[CellOverridesProperty] is JsonArray { Count: > 0 })
            {
                options[CellOverridesProperty] = new JsonArray();
            }
        });

    private static void ClearSampleValues(JsonArray? mappings)
    {
        foreach (var mapping in (mappings ?? []).OfType<JsonObject>())
        {
            if (mapping[SampleValuesProperty] is JsonArray { Count: > 0 })
            {
                mapping[SampleValuesProperty] = new JsonArray();
            }
        }
    }

    private static string? Edit(string? json, Action<JsonNode?> edit)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return json;
        }

        try
        {
            var node = JsonNode.Parse(json);
            edit(node);
            return node?.ToJsonString();
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            // Nothing can read this text as a mapping, so there is nothing in it worth keeping.
            return null;
        }
    }
}
