using Merchello.Core.Customers.Models;

namespace Merchello.Core.Customers.Dtos;

public class CustomerAddressDto
{
    public Guid Id { get; set; }
    public Guid CustomerId { get; set; }
    public string? Label { get; set; }
    public AddressType AddressType { get; set; }
    public string AddressTypeLabel { get; set; } = string.Empty;
    public bool IsDefault { get; set; }
    public string? Name { get; set; }
    public string? Company { get; set; }
    public string? AddressOne { get; set; }
    public string? AddressTwo { get; set; }
    public string? TownCity { get; set; }
    public string? CountyState { get; set; }
    public string? RegionCode { get; set; }
    public string? PostalCode { get; set; }
    public string? Country { get; set; }
    public string? CountryCode { get; set; }
    public string? Phone { get; set; }
    public DateTime DateCreated { get; set; }
    public DateTime DateUpdated { get; set; }
}
