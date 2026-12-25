using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Protocols.Authentication;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.Notifications;
using Merchello.Core.Protocols.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Services.Interfaces;

namespace Merchello.Core.Protocols.UCP;

/// <summary>
/// A completed checkout as an agent reads it, made from the invoice.
/// </summary>
internal static class UcpCompletedCheckout
{
    /// <summary>
    /// Whether the order was confirmed to the shopper: it is paid, or needs no payment now.
    /// </summary>
    public static bool IsPlaced(Invoice invoice) =>
        invoice.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.NotificationsPublished);

    /// <summary>
    /// Whether the money for the whole invoice was received, or is held by the gateway.
    /// </summary>
    public static bool IsPaid(Invoice invoice, IPaymentService paymentService)
    {
        var status = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = invoice.Payments ?? [],
            InvoiceTotal = invoice.Total,
            CurrencyCode = invoice.CurrencyCode
        });
        return status.Status == InvoicePaymentStatus.Paid ||
               (invoice.Total > 0m && status.NetPayment + status.TotalAuthorized >= invoice.Total);
    }

    /// <summary>
    /// The order of a session that somebody started to pay, once it is placed. An order that was paid but never announced
    /// is announced now: staff recorded the payment, or the process stopped after the payment was saved.
    /// </summary>
    public static async Task<Invoice?> FindPlacedOrderAsync(
        IInvoiceService invoiceService,
        IPaymentService paymentService,
        ProtocolSession session,
        CancellationToken ct)
    {
        if (await invoiceService.GetPaidInvoiceForBasketAsync(session.Id, ct) is not { } paid)
        {
            return null;
        }

        if (!IsPlaced(paid))
        {
            // The number of a purchase order is no sign: it is saved before anybody knows whether the order can be placed
            if (!paid.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.AcceptedWithoutPayment) && !IsPaid(paid, paymentService))
            {
                return null;
            }

            await invoiceService.PublishDeferredInvoiceNotificationsAsync(paid.Id, CancellationToken.None);
        }

        return await invoiceService.GetInvoiceAsync(paid.Id, ct) is { } invoice && IsPlaced(invoice) ? invoice : null;
    }

    /// <summary>
    /// Completes a session whose order was paid without a request of the agent, and tells the rest of the shop once.
    /// </summary>
    public static async Task CompleteAsync(
        IProtocolSessionStore sessionStore,
        IMerchelloNotificationPublisher notificationPublisher,
        ICurrencyService? currencyService,
        ProtocolSession session,
        Invoice invoice,
        AgentIdentity? agent,
        CancellationToken ct)
    {
        if (await sessionStore.TryCompleteAsync(session.Id, invoice.Id, ct))
        {
            await notificationPublisher.PublishAsync(
                new ProtocolSessionCompletedNotification(
                    MapState(session, invoice, invoice.StoreCurrencyCode ?? invoice.CurrencyCode, currencyService),
                    invoice.Id.ToString(),
                    session.Protocol,
                    agent),
                CancellationToken.None);
        }
    }

    /// <summary>
    /// The state of a session that the buyer completed on the checkout page. What the buyer typed there is not in it.
    /// </summary>
    public static CheckoutSessionState MapState(ProtocolSession session, Invoice invoice, string fallbackCurrency, ICurrencyService? currencyService)
    {
        var totals = MapTotals(invoice, fallbackCurrency, currencyService);
        return new CheckoutSessionState
        {
            SessionId = session.Id.ToString(),
            Status = ProtocolSessionStatuses.Completed,
            CreatedAt = session.CreatedAtUtc,
            UpdatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = session.ExpiresAtUtc,
            Currency = totals.Currency,
            LineItems = [.. (invoice.Orders ?? [])
                .SelectMany(order => order.LineItems ?? [])
                .Where(line => line.LineItemType == LineItemType.Product)
                .Select(line => MapLine(line, totals.Currency, currencyService))],
            Totals = totals,
            Messages = []
        };
    }

    public static CheckoutTotalsState MapTotals(Invoice invoice, string fallbackCurrency, ICurrencyService? currencyService)
    {
        var currency = string.IsNullOrWhiteSpace(invoice.CurrencyCode) ? fallbackCurrency : invoice.CurrencyCode;
        var subtotal = ToMinorUnits(invoice.SubTotal, currency, currencyService);
        var discount = Math.Abs(ToMinorUnits(invoice.Discount, currency, currencyService));
        var shipping = ToMinorUnits(invoice.Orders?.Sum(o => o.ShippingCost) ?? 0m, currency, currencyService);
        var fee = ToMinorUnits(invoice.PaymentFee ?? invoice.Orders?
            .SelectMany(o => o.LineItems ?? [])
            .Where(li => li.LineItemType == LineItemType.PaymentFee)
            .Sum(li => li.Amount * li.Quantity) ?? 0m, currency, currencyService);
        var tax = ToMinorUnits(invoice.Tax, currency, currencyService);
        var total = ToMinorUnits(invoice.Total, currency, currencyService);

        var computed = subtotal - discount + shipping + fee + tax;
        var (adjustment, totalBefore) = AdjustmentAfterTax.TakeOff(
            currencyService == null ? 0L : ToMinorUnits(InvoicePostTaxAdjustmentHelper.GetPostTaxAdjustmentsDelta(invoice, currencyService), currency, currencyService),
            total,
            invoice.PricesIncludeTax ? computed - tax : computed);
        if (invoice.PricesIncludeTax && computed > totalBefore)
        {
            var excess = computed - totalBefore;
            if (shipping > 0 &&
                invoice.ExtendedData != null &&
                invoice.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.EffectiveShippingTaxRate, out var rateObj) &&
                decimal.TryParse(rateObj.UnwrapJsonElement()?.ToString(), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var shipRate) &&
                shipRate > 0m)
            {
                var netShip = Math.Round(shipping / (1m + (shipRate / 100m)), 0, MidpointRounding.AwayFromZero);
                var embeddedShipVat = Math.Max(0L, shipping - (long)netShip);
                if (embeddedShipVat > 0 && excess >= embeddedShipVat)
                {
                    var reduceShip = Math.Min(excess, Math.Min(embeddedShipVat, shipping));
                    shipping -= reduceShip;
                    excess -= reduceShip;
                }
            }

            var reduceSubtotal = Math.Min(excess, subtotal);
            subtotal -= reduceSubtotal;
            excess -= reduceSubtotal;
            if (excess > 0 && shipping > 0)
            {
                var reduceShipping = Math.Min(excess, shipping);
                shipping -= reduceShipping;
            }

            computed = subtotal - discount + shipping + fee + tax;
        }

        // The total is what is charged. The parts are rounded each, so they carry the difference.
        var drift = totalBefore - computed;
        if (tax + drift >= 0)
        {
            tax += drift;
        }
        else
        {
            discount -= drift;
        }

        var breakdown = new List<CheckoutTotalBreakdown>
        {
            new() { Type = "subtotal", Label = "Subtotal", Amount = subtotal }
        };
        if (discount > 0) breakdown.Add(new CheckoutTotalBreakdown { Type = "discount", Label = "Discount", Amount = -discount });
        if (shipping > 0) breakdown.Add(new CheckoutTotalBreakdown { Type = "fulfillment", Label = "Shipping", Amount = shipping });
        if (fee > 0) breakdown.Add(new CheckoutTotalBreakdown { Type = "fee", Label = "Payment Fee", Amount = fee });
        if (tax > 0) breakdown.Add(new CheckoutTotalBreakdown { Type = "tax", Label = "Tax", Amount = tax });
        AdjustmentAfterTax.AddRow(breakdown, adjustment);
        breakdown.Add(new CheckoutTotalBreakdown { Type = "total", Label = "Total", Amount = total });

        return new CheckoutTotalsState
        {
            Subtotal = subtotal,
            Discount = discount,
            Fulfillment = shipping,
            Fee = fee,
            Tax = tax,
            Adjustment = adjustment,
            Total = total,
            Currency = currency,
            Breakdown = breakdown
        };
    }

    private static CheckoutLineItemState MapLine(LineItem line, string currency, ICurrencyService? currencyService)
    {
        // The totals hold the destination's tax, so the lines do too
        var unitPrice = ToDestinationAmount(line.Amount);
        var total = ToMinorUnits(ToDestinationAmount(line.Amount * line.Quantity), currency, currencyService);
        return new CheckoutLineItemState
        {
            LineItemId = line.Id.ToString(),
            ProductId = line.ProductId?.ToString(),
            VariantId = line.ProductId?.ToString(),
            Sku = line.Sku ?? string.Empty,
            Name = line.Name ?? string.Empty,
            Quantity = line.Quantity,
            UnitPrice = ToMinorUnits(unitPrice, currency, currencyService),
            LineTotal = total,
            FinalTotal = total
        };

        decimal ToDestinationAmount(decimal amount) =>
            currencyService == null ? amount : line.ToDestinationAmount(amount, currencyService, currency);
    }

    private static long ToMinorUnits(decimal amount, string currency, ICurrencyService? currencyService) =>
        currencyService?.ToMinorUnits(amount, currency) ?? (long)Math.Round(amount * 100m, MidpointRounding.AwayFromZero);
}
