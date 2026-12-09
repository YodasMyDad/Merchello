using System.ComponentModel.DataAnnotations;
using Merchello.Core.Settings.Models;

namespace Merchello.Core.Settings.Dtos;

public class CreateStoreDto
{
    [Required]
    [MaxLength(200)]
    public string DisplayName { get; set; } = string.Empty;

    [Required]
    [MaxLength(64)]
    public string StoreKey { get; set; } = string.Empty;

    [MaxLength(3)]
    public string? StoreCurrencyCode { get; set; }

    [MaxLength(2)]
    public string? DefaultShippingCountry { get; set; }

    public StoreMode StoreMode { get; set; } = StoreMode.Simple;

    public Guid? CloneFromStoreId { get; set; }

    public Guid? UmbracoRootKey { get; set; }

    [MaxLength(255)]
    public string? Hostname { get; set; }

    [MaxLength(128)]
    public string? PathPrefix { get; set; }

    [MaxLength(20)]
    public string? Culture { get; set; }
}
