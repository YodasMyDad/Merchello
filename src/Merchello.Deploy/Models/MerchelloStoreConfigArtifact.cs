using System.Text.Json.Serialization;
using Merchello.Core.ConfigSync.Dtos;

namespace Merchello.Deploy.Models;

/// <summary>
/// UDI-addressable deployment artifact wrapping a deterministic zero-PII, zero-secret Merchello store config snapshot (P6.1).
/// </summary>
public class MerchelloStoreConfigArtifact
{
    public string Udi { get; set; } = string.Empty;
    public Guid StoreId { get; set; }
    public string StoreKey { get; set; } = "default";
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// SHA-256 hash of the store and its configuration. The same configuration gives the same hash on every server:
    /// the export time is not part of it.
    /// </summary>
    public string ContentHash { get; set; } = string.Empty;

    /// <summary>
    /// How <see cref="ContentHash"/> was calculated: <see cref="MerchelloDeployConstants.ContentHashVersion"/>, or 0 for
    /// an artifact of Merchello 2.14.2 or older, which does not have this property.
    /// </summary>
    public int ContentHashVersion { get; set; }

    public List<string> Dependencies { get; set; } = [];

    [JsonConverter(typeof(StoreConfigSnapshotJsonConverter))]
    public StoreConfigSnapshotDto Snapshot { get; set; } = new();
}
