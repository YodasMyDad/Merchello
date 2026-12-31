namespace Merchello.Core.ConfigSync.Dtos;

public class ConfigSyncTaxGroupRateDto : ConfigSyncSectionDto
{
    public Guid Id { get; set; }
    public string CountryCode { get; set; } = string.Empty;
    public string? RegionCode { get; set; }

    /// <summary>A file without it leaves an existing rate alone. A new rate must have it.</summary>
    public decimal TaxPercentage { get; set; }
}
