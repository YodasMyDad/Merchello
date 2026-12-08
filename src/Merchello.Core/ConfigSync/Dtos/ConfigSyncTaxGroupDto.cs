namespace Merchello.Core.ConfigSync.Dtos;

public class ConfigSyncTaxGroupDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public decimal TaxPercentage { get; set; }
    public List<ConfigSyncTaxGroupRateDto> Rates { get; set; } = [];
}
