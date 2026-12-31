using Merchello.Core.Customers.Models;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// Who may order on account. The checkout page and the agent checkout share this rule.
/// </summary>
internal static class PurchaseOrderAccount
{
    /// <summary>
    /// Whether only the signed-in customer may place a purchase order with this customer's email address.
    /// </summary>
    public static bool NeedsSignIn(Customer customer) => customer.MemberKey.HasValue || customer.HasAccountTerms;
}
