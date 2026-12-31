namespace Merchello.Core.Warehouses.Dtos;

/// <summary>
/// Request DTO for adding or updating multiple warehouse service regions in one atomic operation.
/// </summary>
public class CreateServiceRegionsBatchDto
{
    /// <summary>
    /// Country codes (ISO 3166-1 alpha-2 or "*" for Worldwide).
    /// </summary>
    public List<string> CountryCodes { get; set; } = [];

    /// <summary>
    /// Optional subdivision code (applied only when a single non-wildcard country is selected).
    /// </summary>
    public string? RegionCode { get; set; }

    /// <summary>
    /// True to exclude these destinations, false to include them.
    /// </summary>
    public bool IsExcluded { get; set; }

    /// <summary>
    /// When true, updates the IsExcluded mode of matching existing regions instead of skipping them.
    /// </summary>
    public bool UpdateExisting { get; set; }
}
