using System.Text.Json;
using System.Text.Json.Serialization;
using Merchello.Core.ConfigSync.Dtos;

namespace Merchello.Deploy.Models;

/// <summary>
/// A snapshot that was read from JSON, with that JSON. The hash of an artifact covers the JSON as it was exported, which
/// can have more or fewer properties than <see cref="StoreConfigSnapshotDto"/> has in this version of Merchello.
/// </summary>
internal sealed class ReceivedStoreConfigSnapshot : StoreConfigSnapshotDto
{
    [JsonIgnore]
    public JsonElement Json { get; set; }
}
