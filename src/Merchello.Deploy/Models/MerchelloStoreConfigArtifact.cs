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
    public string ContentHash { get; set; } = string.Empty;
    public List<string> Dependencies { get; set; } = [];
    public StoreConfigSnapshotDto Snapshot { get; set; } = new();
}
