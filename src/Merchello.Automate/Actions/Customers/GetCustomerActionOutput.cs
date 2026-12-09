namespace Merchello.Automate.Actions.Customers;

public sealed class GetCustomerActionOutput
{
    public bool Found { get; init; }
    public Guid CustomerId { get; init; }
    public string Email { get; init; } = string.Empty;
    public string? FirstName { get; init; }
    public string? LastName { get; init; }
    public string? Phone { get; init; }
    public Guid? MemberKey { get; init; }
    public bool IsFlagged { get; init; }
    public bool AcceptsMarketing { get; init; }
    public bool TaxExempt { get; init; }
    public bool HasAccountTerms { get; init; }
    public int? PaymentTermsDays { get; init; }
    public decimal? CreditLimit { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public int TotalOrderCount { get; init; }
    public decimal TotalSpendInStoreCurrency { get; init; }
    public DateTime DateCreatedUtc { get; init; }
}
