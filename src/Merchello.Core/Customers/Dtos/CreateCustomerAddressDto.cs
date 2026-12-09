using System.ComponentModel.DataAnnotations;
using Merchello.Core.Customers.Models;

namespace Merchello.Core.Customers.Dtos;

public class CreateCustomerAddressDto
{
    public string? Label { get; set; }
    public AddressType AddressType { get; set; } = AddressType.Both;
    public bool IsDefault { get; set; }

    [Required]
    public string Name { get; set; } = string.Empty;

    public string? Company { get; set; }

    [Required]
    public string AddressOne { get; set; } = string.Empty;

    public string? AddressTwo { get; set; }

    [Required]
    public string TownCity { get; set; } = string.Empty;

    public string? CountyState { get; set; }
    public string? RegionCode { get; set; }

    [Required]
    public string PostalCode { get; set; } = string.Empty;

    [Required]
    public string Country { get; set; } = string.Empty;

    [Required]
    public string CountryCode { get; set; } = string.Empty;

    public string? Phone { get; set; }
}
