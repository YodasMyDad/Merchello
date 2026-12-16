namespace Merchello.Core.Returns.Services.Parameters;

public class GetReturnEligibilityParameters
{
    public required Guid InvoiceId { get; init; }
    public bool IsCustomerSelfService { get; init; }
}
