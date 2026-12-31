using System.Text.Json;
using System.Text.Json.Serialization;
using Merchello.Core.ConfigSync.Dtos;

namespace Merchello.Core.ConfigSync.Services;

/// <summary>
/// Reads a section, or a list of them, like any other value and notes in <see cref="ConfigSyncSectionDto.FieldsInFile"/>
/// which settings the file has. Use it on a property, not on a type: it would call itself.
/// </summary>
internal sealed class ConfigSyncSectionConverter<T> : JsonConverter<T> where T : class
{
    public override T? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var value = document.Deserialize<T>(options);
        if (value is ConfigSyncSectionDto section)
        {
            section.FieldsInFile = GetFields(document.RootElement);
        }
        else if (value is IEnumerable<ConfigSyncSectionDto?> sections)
        {
            foreach (var (item, json) in sections.Zip(document.RootElement.EnumerateArray()))
            {
                item?.FieldsInFile = GetFields(json);
            }
        }

        return value;
    }

    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value, options);

    private static HashSet<string> GetFields(JsonElement json)
    {
        var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Add(json, string.Empty);
        return fields;

        void Add(JsonElement element, string path)
        {
            foreach (var property in element.EnumerateObject())
            {
                fields.Add(path + property.Name);
                if (property.Value.ValueKind == JsonValueKind.Object)
                {
                    Add(property.Value, $"{path}{property.Name}.");
                }
            }
        }
    }
}
