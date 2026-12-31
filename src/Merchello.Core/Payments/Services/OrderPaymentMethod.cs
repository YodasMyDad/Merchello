namespace Merchello.Core.Payments.Services;

/// <summary>
/// A payment method that the gateway keeps for the renewals of one order. An order can belong to a customer only because
/// the email address matches, so the gateway's record of that customer is for the account holder alone. Any other buyer
/// gets a new record, which has the ID of the order instead of the customer.
/// </summary>
internal static class OrderPaymentMethod
{
    /// <summary>Whose gateway record is used. Null when nobody needs one.</summary>
    public static Guid? GetGatewayCustomerId(Guid? ownCustomerId, Guid invoiceId, bool savePaymentMethod) =>
        ownCustomerId ?? (savePaymentMethod && invoiceId != Guid.Empty ? invoiceId : null);

    public static bool IsForOrder(Guid? gatewayCustomerId, Guid invoiceId) =>
        invoiceId != Guid.Empty && gatewayCustomerId == invoiceId;
}
