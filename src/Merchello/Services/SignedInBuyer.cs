using Merchello.Core.Accounting.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Umbraco.Cms.Core.Security;

namespace Merchello.Services;

/// <summary>
/// An order gets its customer from the email address when the member has no customer of their own, so the customer of an
/// order can be somebody else. Only the account holder may save to, or use, what the gateway keeps for that customer.
/// </summary>
internal static class SignedInBuyer
{
    /// <summary>The customer of the order, when it is the signed-in member's own. Otherwise null.</summary>
    public static async Task<Guid?> FindOwnCustomerIdAsync(
        IMemberManager memberManager,
        ICustomerService customerService,
        Invoice? invoice,
        CancellationToken cancellationToken)
    {
        if (invoice == null || invoice.CustomerId == Guid.Empty || await memberManager.GetCurrentMemberAsync() is not { } member)
        {
            return null;
        }

        var customer = await customerService.GetByMemberKeyAsync(member.Key, cancellationToken);
        return customer?.Id == invoice.CustomerId ? customer.Id : null;
    }
}
