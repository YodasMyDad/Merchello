namespace Merchello.Core.Customers.Models;

/// <summary>
/// Result of redeeming a signed single-use customer account activation token.
/// </summary>
public class CompleteAccountActivationResult
{
    public bool Success { get; init; }
    public CustomerAccountActivationStatus Status { get; init; }
    public Guid? CustomerId { get; init; }
    public Guid? MemberKey { get; init; }
    public string? MaskedEmail { get; init; }
    public string? ErrorMessage { get; init; }
    public List<string> ValidationErrors { get; init; } = [];
}
