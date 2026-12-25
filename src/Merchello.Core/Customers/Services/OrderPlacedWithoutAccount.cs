using System.Globalization;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Customers.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Customers.Services;

/// <summary>
/// Marks an invoice that belongs to a customer only because the email address matches. Anybody can register somebody
/// else's address, so such an order must not show up in the account until the address is confirmed.
/// Invoices from before this mark have none, and stay visible.
/// </summary>
internal static class OrderPlacedWithoutAccount
{
    private static readonly string[] Marks =
    [
        Constants.ExtendedDataKeys.PlacedWithoutAccount,
        Constants.ExtendedDataKeys.PlacedWithOtherAddress,
        Constants.ExtendedDataKeys.AssignedToCustomerByStaff
    ];

    /// <summary>
    /// Marks a new invoice when the customer has an account and the account holder did not place the order, or when the
    /// address on the order is not exactly the customer's.
    /// </summary>
    /// <param name="invoice">The new invoice.</param>
    /// <param name="customer">The customer it was given to.</param>
    /// <param name="placedByAccountHolder">Whether the holder of the customer's account was signed in.</param>
    /// <param name="matchedByEmail">The address by which the customer was found, if it was found by address.</param>
    /// <param name="isAssignedByStaff">Whether staff gave the order to this customer. The billing address may then be another one.</param>
    public static void MarkIfNeeded(
        Invoice invoice,
        Customer? customer,
        bool placedByAccountHolder,
        string? matchedByEmail = null,
        bool isAssignedByStaff = false)
    {
        if (customer == null || placedByAccountHolder)
        {
            return;
        }

        var isOtherAddress = !string.IsNullOrWhiteSpace(matchedByEmail) && !EmailAddressMatch.IsSame(matchedByEmail, customer.Email);
        if (customer.MemberKey == null && !isOtherAddress)
        {
            return;
        }

        invoice.ExtendedData[Constants.ExtendedDataKeys.PlacedWithoutAccount] = true;
        if (isOtherAddress)
        {
            invoice.ExtendedData[Constants.ExtendedDataKeys.PlacedWithOtherAddress] = true;
            invoice.Notes.Add(new InvoiceNote
            {
                DateCreated = DateTime.UtcNow,
                Author = "System",
                VisibleToCustomer = false,
                Description = $"Placed with {matchedByEmail!.Trim()}, which is not exactly the address of this customer " +
                              $"({customer.Email}). It may be somebody else, so the customer's account does not show this order."
            });
        }
        else if (isAssignedByStaff)
        {
            invoice.ExtendedData[Constants.ExtendedDataKeys.AssignedToCustomerByStaff] = true;
        }
    }

    /// <summary>
    /// Gives a renewal the marks of the order before it. It has the same billing address.
    /// </summary>
    public static void CopyMarks(IReadOnlyDictionary<string, object>? previousOrder, Invoice renewal)
    {
        foreach (var key in Marks.Where(key => HasFlag(previousOrder, key)))
        {
            renewal.ExtendedData[key] = true;
        }
    }

    /// <summary>
    /// Staff merge a customer into another one: they decide that the orders of its address are the other one's.
    /// </summary>
    public static void AssignOnMerge(Invoice invoice, string? sourceEmail)
    {
        if (IsMarked(invoice) && IsForAddress(invoice.ExtendedData, invoice.BillingAddress?.Email, sourceEmail))
        {
            invoice.ExtendedData = new Dictionary<string, object>(invoice.ExtendedData)
            {
                [Constants.ExtendedDataKeys.AssignedToCustomerByStaff] = true
            };
        }
    }

    public static bool IsMarked(Invoice invoice) => IsMarked(invoice.ExtendedData);

    public static bool IsMarked(IReadOnlyDictionary<string, object>? extendedData) =>
        HasFlag(extendedData, Constants.ExtendedDataKeys.PlacedWithoutAccount);

    /// <summary>
    /// Whether the order was placed with an address that was not the customer's. It may be somebody else's, so the customer
    /// does not owe it. Decided when the order was made: a later change of the customer's address has no effect.
    /// </summary>
    public static bool IsPlacedWithOtherAddress(Invoice invoice) =>
        HasFlag(invoice.ExtendedData, Constants.ExtendedDataKeys.PlacedWithOtherAddress);

    /// <summary>
    /// Whether a marked order is for the holder of this address. Confirming one address says nothing about orders that
    /// were placed with another one.
    /// </summary>
    public static bool IsForAddress(IReadOnlyDictionary<string, object>? extendedData, string? billingEmail, string? email) =>
        !HasFlag(extendedData, Constants.ExtendedDataKeys.PlacedWithOtherAddress) &&
        (HasFlag(extendedData, Constants.ExtendedDataKeys.AssignedToCustomerByStaff) || EmailAddressMatch.IsSame(billingEmail, email));

    /// <summary>
    /// Whether messages about this order go to the address and the name on it, and not to those of the customer record.
    /// The record's address is never used for an order that was placed with another one, even if the order has none.
    /// </summary>
    public static bool IsForBuyerOnOrder(IReadOnlyDictionary<string, object>? extendedData, string? billingEmail) =>
        IsMarked(extendedData) &&
        (HasFlag(extendedData, Constants.ExtendedDataKeys.PlacedWithOtherAddress) ||
         (!HasFlag(extendedData, Constants.ExtendedDataKeys.AssignedToCustomerByStaff) && !string.IsNullOrWhiteSpace(billingEmail)));

    private static bool HasFlag(IReadOnlyDictionary<string, object>? extendedData, string key) =>
        extendedData != null &&
        extendedData.TryGetValue(key, out var raw) &&
        bool.TryParse(Convert.ToString(raw.UnwrapJsonElement(), CultureInfo.InvariantCulture), out var isSet) &&
        isSet;
}
