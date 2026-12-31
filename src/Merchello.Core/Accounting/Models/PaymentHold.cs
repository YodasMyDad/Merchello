namespace Merchello.Core.Accounting.Models;

/// <summary>
/// Why a basket must not be charged again yet.
/// </summary>
/// <param name="Message">Explains it to the shopper.</param>
/// <param name="MessageKey">Checkout translation key for the message.</param>
/// <param name="CanPayAnotherWay">
/// True when the earlier payment has gone unconfirmed for so long that the shopper may choose to pay again, after a
/// clear warning that both payments could go through.
/// </param>
public sealed record PaymentHold(string Message, string MessageKey, bool CanPayAnotherWay);
