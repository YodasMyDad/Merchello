using System.ComponentModel.DataAnnotations;

namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Request DTO for manually creating a customer from the backoffice.
/// </summary>
public class CreateCustomerDto
{
    [Required]
    [EmailAddress]
    [MaxLength(254)]
    public required string Email { get; set; }

    [MaxLength(200)]
    public string? FirstName { get; set; }

    [MaxLength(200)]
    public string? LastName { get; set; }

    [MaxLength(50)]
    public string? Phone { get; set; }

    [MaxLength(2000)]
    public string? Notes { get; set; }

    public bool TaxExempt { get; set; }

    [MaxLength(100)]
    public string? TaxExemptionNumber { get; set; }

    [MaxLength(20)]
    public string? PreferredCulture { get; set; }

    public Guid? MemberKey { get; set; }

    public List<string>? Tags { get; set; }

    public bool IsFlagged { get; set; }

    public bool AcceptsMarketing { get; set; }

    public bool HasAccountTerms { get; set; }

    [Range(1, 365)]
    public int? PaymentTermsDays { get; set; }

    [Range(0, double.MaxValue)]
    public decimal? CreditLimit { get; set; }
}
