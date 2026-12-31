using System.Text.Json.Serialization;
using Merchello.Core.ConfigSync.Services;

namespace Merchello.Core.ConfigSync.Dtos;

public class ConfigSyncTaxGroupDto : ConfigSyncSectionDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;

    /// <summary>A file without it leaves an existing group alone. A new group must have it.</summary>
    public decimal TaxPercentage { get; set; }

    /// <summary>
    /// All regional rates of the group. Rates that are not in the list are removed on import, and an empty list removes
    /// them all. <c>null</c>, or a file without the list, leaves the rates alone.
    /// </summary>
    [JsonConverter(typeof(ConfigSyncSectionConverter<List<ConfigSyncTaxGroupRateDto>>))]
    public List<ConfigSyncTaxGroupRateDto>? Rates { get; set; } = [];
}
