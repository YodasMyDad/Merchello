using Merchello.Automate.Triggers.Base;
namespace Merchello.Automate.Triggers.Customers;

public sealed class CustomerUpdatedTriggerOutput : MerchelloTriggerOutputBase
{
    public Guid CustomerId { get; init; }
    public string Email { get; init; } = string.Empty;
    public string? FirstName { get; init; }
    public string? LastName { get; init; }
    public string? Phone { get; init; }
    public Guid? MemberKey { get; init; }
    public bool AcceptsMarketing { get; init; }
    public bool IsFlagged { get; init; }
    public bool HasAccountTerms { get; init; }
    public bool TaxExempt { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public DateTime DateUpdatedUtc { get; init; }
}
