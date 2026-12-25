using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;

namespace Merchello.Core.Settings.Services;

/// <summary>
/// Applies single field changes to a DTO, and refuses a field that somebody else changed after the caller loaded it.
/// </summary>
internal static class FieldChanges
{
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Returns <paramref name="current"/> with the changes in it, or null with errors in <paramref name="result"/>.
    /// </summary>
    public static TModel? Apply<TModel, TResult>(
        TModel current,
        IReadOnlyList<StoreSettingChangeDto> changes,
        IReadOnlyList<string> readOnlyFields,
        CrudResult<TResult> result)
        where TModel : class
    {
        var live = ToEditableJson(current, readOnlyFields);
        var target = live.DeepClone().AsObject();

        foreach (var change in changes)
        {
            var field = change.Field?.Trim() ?? string.Empty;
            var parent = FindParent(target, field, out var name);
            if (parent == null || parent[name] is JsonObject || change.Value.ValueKind == JsonValueKind.Undefined)
            {
                result.AddErrorMessage($"'{field}' is not a store setting that can be changed, or it has no value.");
                continue;
            }

            if (!TryNormalize<TModel>(live, field, change.Value, readOnlyFields, out var value))
            {
                result.AddErrorMessage($"The value of '{field}' has the wrong format.");
                continue;
            }

            var liveValue = Find(live, field);
            if (change.ExpectedValue.ValueKind != JsonValueKind.Undefined &&
                !JsonNode.DeepEquals(liveValue, value) &&
                (!TryNormalize<TModel>(live, field, change.ExpectedValue, readOnlyFields, out var expected) ||
                 !JsonNode.DeepEquals(liveValue, expected)))
            {
                result.Messages.Add(new StoreSettingConflictMessage
                {
                    ResultMessageType = ResultMessageType.Error,
                    Message = $"'{field}' was changed by somebody else after these settings were loaded. Nothing was saved. Check the new value and save again to replace it.",
                    Conflict = new StoreSettingConflictDto
                    {
                        Field = field,
                        ExpectedValue = change.ExpectedValue,
                        CurrentValue = JsonSerializer.SerializeToElement(liveValue, JsonOptions)
                    }
                });
                continue;
            }

            parent[name] = value?.DeepClone();
        }

        return result.Success ? target.Deserialize<TModel>(JsonOptions) : null;
    }

    public static JsonObject ToEditableJson<TModel>(TModel model, IReadOnlyList<string> readOnlyFields)
    {
        var json = JsonSerializer.SerializeToNode(model, JsonOptions)!.AsObject();
        foreach (var field in readOnlyFields)
        {
            FindParent(json, field, out var name)?.Remove(name);
        }

        return json;
    }

    public static JsonNode? Find(JsonObject root, string field) => FindParent(root, field, out var name)?[name];

    /// <summary>
    /// Reads a value the way a full save would, so <c>1</c> and <c>1.0</c> are equal.
    /// </summary>
    private static bool TryNormalize<TModel>(
        JsonObject live,
        string field,
        JsonElement value,
        IReadOnlyList<string> readOnlyFields,
        out JsonNode? normalized)
    {
        normalized = null;
        var probe = live.DeepClone().AsObject();
        FindParent(probe, field, out var name)![name] = JsonSerializer.SerializeToNode(value, JsonOptions);
        try
        {
            normalized = Find(ToEditableJson(probe.Deserialize<TModel>(JsonOptions)!, readOnlyFields), field);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Returns the object that holds the field, or null when the field does not exist.
    /// </summary>
    private static JsonObject? FindParent(JsonObject root, string field, out string name)
    {
        var segments = field.Split('.');
        name = segments[^1];
        JsonObject? parent = root;
        foreach (var segment in segments[..^1])
        {
            parent = parent?[segment] as JsonObject;
        }

        return parent?.ContainsKey(name) == true ? parent : null;
    }
}
