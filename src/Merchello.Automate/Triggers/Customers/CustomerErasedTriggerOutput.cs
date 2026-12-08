using Merchello.Automate.Triggers.Base;
namespace Merchello.Automate.Triggers.Customers;

/// <summary>
/// Strictly zero-PII output emitted by <see cref="CustomerErasedTrigger"/>.
/// Contains only non-personal audit identifiers so erased personal data never leaks into Automate run history.
/// </summary>
public sealed class CustomerErasedTriggerOutput : MerchelloTriggerOutputBase
{
    public Guid CustomerId { get; init; }
    public DateTime AnonymizedAtUtc { get; init; }
    public string? AnonymizedBy { get; init; }
    public bool LinkedMemberDeleted { get; init; }
    public int InvoicesPreservedAndScrubbed { get; init; }
}
