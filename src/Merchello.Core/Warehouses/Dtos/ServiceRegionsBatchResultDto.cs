namespace Merchello.Core.Warehouses.Dtos;

/// <summary>
/// Result DTO returned after batch-creating or updating warehouse service regions.
/// </summary>
public class ServiceRegionsBatchResultDto
{
    public int CreatedCount { get; set; }
    public int UpdatedCount { get; set; }
    public int SkippedCount { get; set; }
    public List<ServiceRegionDto> Regions { get; set; } = [];
}
