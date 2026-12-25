using System.Text.Json;
using System.Text.Json.Serialization;
using Merchello.Core.ConfigSync.Dtos;

namespace Merchello.Deploy.Models;

/// <summary>
/// Reads the snapshot of an artifact as a <see cref="ReceivedStoreConfigSnapshot"/>. It writes it like any other object.
/// </summary>
internal sealed class StoreConfigSnapshotJsonConverter : JsonConverter<StoreConfigSnapshotDto>
{
    public override StoreConfigSnapshotDto? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var snapshot = document.Deserialize<ReceivedStoreConfigSnapshot>(options);
        if (snapshot != null)
        {
            snapshot.Json = document.RootElement.Clone();
        }

        return snapshot;
    }

    public override void Write(Utf8JsonWriter writer, StoreConfigSnapshotDto value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value, options);
}
