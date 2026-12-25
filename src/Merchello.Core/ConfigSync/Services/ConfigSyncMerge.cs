using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.ConfigSync.Dtos;

namespace Merchello.Core.ConfigSync.Services;

/// <summary>Completes a section of a file with what the target has, so that settings the file does not have stay as they are.</summary>
internal static class ConfigSyncMerge
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <param name="section">Section of the file.</param>
    /// <param name="current">The same section of the target, as an export writes it.</param>
    public static T Complete<T>(T section, object current) where T : ConfigSyncSectionDto
    {
        if (section.FieldsInFile is not { } fields)
        {
            return section;
        }

        var result = JsonSerializer.SerializeToNode(section, Options)!.AsObject();
        if (!Fill(result, JsonSerializer.SerializeToNode(current, current.GetType(), Options)!.AsObject(), string.Empty, fields))
        {
            return section;
        }

        var complete = result.Deserialize<T>(Options)!;
        complete.FieldsInFile = fields;
        return complete;
    }

    private static bool Fill(JsonObject target, JsonObject current, string path, IReadOnlySet<string> fields)
    {
        var isChanged = false;
        foreach (var (name, value) in current)
        {
            if (!fields.Contains(path + name))
            {
                target[name] = value?.DeepClone();
                isChanged = true;
            }
            else if (target[name] is JsonObject inner && value is JsonObject currentInner)
            {
                isChanged |= Fill(inner, currentInner, $"{path}{name}.", fields);
            }
        }

        return isChanged;
    }
}
