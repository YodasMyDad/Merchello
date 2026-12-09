namespace Merchello.Core.ConfigSync.Dtos;

public class ConfigSyncTaxGroupRateDto
{
    public Guid Id { get; set; }
    public string CountryCode { get; set; } = string.Empty;
    public string? RegionCode { get; set; }
    public decimal TaxPercentage { get; set; }
}
