using System.Globalization;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.GiftCards.Dtos;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Payments.Helpers;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Locking;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Security;

namespace Merchello.Services;

/// <summary>
/// Shared single-source-of-truth helper for split-tender gift card verification,
/// attempt-scoped redemption, and atomic compensation (reversing BOTH the gift card balance
/// AND the recorded invoice payment row) across all storefront checkout payment paths.
/// </summary>
internal static class CheckoutGiftCardHelper
{

    internal sealed record RedeemedGiftCardEntry(
        Guid GiftCardId,
        decimal Amount,
        Guid? PaymentId,
        string TransactionReference);

    internal sealed record GiftCardCoverage(Guid GiftCardId, decimal Amount);

    internal static bool InvoiceContainsGiftCardPurchase(Invoice invoice) =>
        invoice.Orders?.Any(o => o.LineItems?.Any(li => li.LineItemType == LineItemType.GiftCard) == true) == true;

    internal static decimal SumAppliedAmount(IEnumerable<AppliedGiftCardSessionItem> items) =>
        items.Sum(g => g.AppliedAmount);

    internal static decimal SumEffectiveCap(IEnumerable<AppliedGiftCardSessionItem> items) =>
        items.Sum(g =>
        {
            var cap = g.MaxApplyAmount is > 0m
                ? Math.Min(g.MaxApplyAmount.Value, g.AvailableBalance > 0m ? g.AvailableBalance : g.MaxApplyAmount.Value)
                : (g.AvailableBalance > 0m ? g.AvailableBalance : g.AppliedAmount);
            return Math.Max(0m, cap);
        });

    /// <summary>
    /// Strips any account-applied store credit cards bound to a different customer (or after sign-out).
    /// </summary>
    internal static (List<AppliedGiftCardSessionItem> Pruned, bool Changed) PruneForeignAccountStoreCredit(
        IReadOnlyList<AppliedGiftCardSessionItem> applied,
        Guid? currentCustomerId)
    {
        if (applied.Count == 0)
        {
            return ([], false);
        }

        var filtered = applied
            .Where(g => !g.OwnerCustomerId.HasValue || (currentCustomerId.HasValue && g.OwnerCustomerId.Value == currentCustomerId.Value))
            .ToList();

        return (filtered, filtered.Count != applied.Count);
    }

    /// <summary>
    /// Builds the 1-click Store Credit summary DTO for an authenticated member in the active checkout currency.
    /// Returns null when the customer has no eligible store credit balance in the active currency.
    /// </summary>
    internal static AvailableStoreCreditDto? BuildAvailableStoreCreditSummary(
        List<GiftCard> storeCreditCards,
        List<AppliedGiftCardDto> appliedCards,
        Basket basket,
        decimal displayTotal,
        StorefrontDisplayContext displayCtx,
        ICurrencyService currencyService,
        bool hasSubscriptionProducts)
    {
        if (storeCreditCards.Count == 0)
        {
            return null;
        }

        var currency = displayCtx.CurrencyCode;
        var totalBalance = currencyService.Round(
            storeCreditCards.Sum(c => Math.Max(0m, c.CurrentBalance)),
            currency);
        if (totalBalance <= 0m)
        {
            return null;
        }

        var storeCreditCardIds = storeCreditCards.Select(c => c.Id).ToHashSet();
        var appliedStoreCreditAmount = currencyService.Round(
            appliedCards
                .Where(a => storeCreditCardIds.Contains(a.GiftCardId) || a.CardType == GiftCardType.StoreCredit)
                .Sum(a => Math.Max(0m, a.AppliedAmount)),
            currency);

        var appliedIds = appliedCards.Select(a => a.GiftCardId).ToHashSet();
        var isApplied = storeCreditCards.Any(c => appliedIds.Contains(c.Id));
        var remainingAvailable = Math.Max(0m, currencyService.Round(totalBalance - appliedStoreCreditAmount, currency));

        var otherApplied = currencyService.Round(
            appliedCards
                .Where(a => !storeCreditCardIds.Contains(a.GiftCardId))
                .Sum(a => Math.Max(0m, a.AppliedAmount)),
            currency);
        var remainingBeforeStoreCredit = Math.Max(0m, currencyService.Round(displayTotal - otherApplied, currency));

        var hasGiftCardPurchase = basket.LineItems.Any(li => li.LineItemType == LineItemType.GiftCard);
        var hasUncoveredBalance = remainingBeforeStoreCredit > appliedStoreCreditAmount;
        var canApply = !hasGiftCardPurchase &&
                       remainingBeforeStoreCredit > 0m &&
                       remainingAvailable > 0m &&
                       (!isApplied || hasUncoveredBalance);
        string? unavailableReason = null;

        if (hasGiftCardPurchase)
        {
            canApply = false;
            unavailableReason = "Store credit cannot be used to purchase gift cards.";
        }
        else if (displayTotal <= 0m)
        {
            canApply = false;
            unavailableReason = hasSubscriptionProducts
                ? "No upfront balance is due on this free-trial subscription."
                : "No balance is due on this order.";
        }

        return new AvailableStoreCreditDto
        {
            TotalBalance = totalBalance,
            FormattedTotalBalance = currencyService.FormatWithSymbol(totalBalance, displayCtx.CurrencySymbol, displayCtx.DecimalPlaces),
            CurrencyCode = currency,
            CardCount = storeCreditCards.Count,
            AppliedAmount = appliedStoreCreditAmount,
            FormattedAppliedAmount = currencyService.FormatWithSymbol(appliedStoreCreditAmount, displayCtx.CurrencySymbol, displayCtx.DecimalPlaces),
            RemainingAvailableBalance = remainingAvailable,
            FormattedRemainingAvailableBalance = currencyService.FormatWithSymbol(remainingAvailable, displayCtx.CurrencySymbol, displayCtx.DecimalPlaces),
            IsApplied = isApplied,
            CanApply = canApply,
            UnavailableReason = unavailableReason
        };
    }

    /// <summary>
    /// Allocates available customer Store Credit cards (FIFO by expiry) onto the session's applied gift cards list,
    /// preserving any existing non-store-credit gift cards in the same currency.
    /// </summary>
    internal static (bool Success, List<AppliedGiftCardSessionItem> AppliedCards, string? ErrorMessage) AllocateStoreCreditToSession(
        IReadOnlyList<AppliedGiftCardSessionItem> currentSessionCards,
        IReadOnlyList<GiftCard> storeCreditCards,
        Guid customerId,
        decimal displayTotal,
        string presentmentCurrency,
        decimal? requestedAmount,
        IGiftCardService giftCardService,
        ICurrencyService currencyService)
    {
        var (ownerPruned, _) = PruneForeignAccountStoreCredit(currentSessionCards, customerId);
        var storeCreditIds = storeCreditCards.Select(c => c.Id).ToHashSet();

        // Preserve any non-store-credit gift cards already applied in this currency,
        // and strip any stale account-owned StoreCredit entries no longer present in active storeCreditCards.
        var appliedList = ownerPruned
            .Where(g => !storeCreditIds.Contains(g.GiftCardId) &&
                        !(g.CardType == GiftCardType.StoreCredit && g.OwnerCustomerId.HasValue) &&
                        string.Equals(g.CurrencyCode, presentmentCurrency, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var alreadyApplied = SumEffectiveCap(appliedList);
        var remainingDue = Math.Max(0m, currencyService.Round(displayTotal - alreadyApplied, presentmentCurrency));
        if (remainingDue <= 0m)
        {
            return (false, appliedList, "Your order total is already fully covered.");
        }

        var explicitBudget = requestedAmount is > 0m
            ? currencyService.Round(requestedAmount.Value, presentmentCurrency)
            : (decimal?)null;

        var totalCreditAvailable = currencyService.Round(
            storeCreditCards.Sum(c => Math.Max(0m, c.CurrentBalance)),
            presentmentCurrency);
        var targetToApply = explicitBudget.HasValue
            ? Math.Min(explicitBudget.Value, Math.Min(totalCreditAvailable, remainingDue))
            : Math.Min(totalCreditAvailable, remainingDue);

        var remainingBudget = explicitBudget.HasValue ? targetToApply : remainingDue;
        var useExplicitCaps = explicitBudget.HasValue;

        foreach (var card in storeCreditCards)
        {
            if (remainingBudget <= 0m)
            {
                break;
            }

            var cardApply = currencyService.Round(Math.Min(card.CurrentBalance, remainingBudget), presentmentCurrency);
            if (cardApply <= 0m)
            {
                continue;
            }

            appliedList.Add(new AppliedGiftCardSessionItem
            {
                GiftCardId = card.Id,
                Code = card.Code.Trim().ToUpperInvariant(),
                Pin = null,
                MaskedCode = giftCardService.MaskCode(card.Code),
                CurrencyCode = card.CurrencyCode,
                CardType = GiftCardType.StoreCredit,
                AppliedAmount = cardApply,
                AvailableBalance = card.CurrentBalance,
                MaxApplyAmount = useExplicitCaps ? cardApply : null,
                OwnerCustomerId = customerId
            });

            remainingBudget = Math.Max(0m, currencyService.Round(remainingBudget - cardApply, presentmentCurrency));
        }

        return (true, appliedList, null);
    }

    internal static async Task<Guid?> ResolveAuthenticatedCustomerIdAsync(
        IMemberManager? memberManager,
        ICustomerService? customerService,
        CancellationToken ct)
    {
        if (memberManager == null || customerService == null)
        {
            return null;
        }

        var member = await memberManager.GetCurrentMemberAsync();
        if (member == null)
        {
            return null;
        }

        var customer = await customerService.GetByMemberKeyAsync(member.Key, ct);
        return customer?.Id;
    }

    /// <summary>
    /// Works out how much each applied gift card will contribute to a charge that is created before the cards are
    /// redeemed (hosted fields and widgets).
    /// </summary>
    internal static async Task<IReadOnlyList<GiftCardCoverage>> EstimateVerifiedCoverageAsync(
        IGiftCardService giftCardService,
        Invoice invoice,
        CheckoutSession session,
        Guid? authenticatedCustomerId,
        CancellationToken ct)
    {
        if (session.AppliedGiftCards.Count == 0 || InvoiceContainsGiftCardPurchase(invoice))
        {
            return [];
        }

        var coverage = new List<GiftCardCoverage>();
        var uncovered = invoice.Total;
        foreach (var gc in session.AppliedGiftCards)
        {
            // Never estimate or apply 1-click account store credit unless the active authenticated member owns it
            if (gc.OwnerCustomerId.HasValue &&
                (!authenticatedCustomerId.HasValue || gc.OwnerCustomerId.Value != authenticatedCustomerId.Value))
            {
                continue;
            }

            var check = await giftCardService.CheckBalanceAsync(gc.Code, gc.Pin, ct);
            if (!check.IsValid ||
                !string.Equals(check.CurrencyCode, invoice.CurrencyCode, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var applyCap = gc.MaxApplyAmount is > 0m
                ? Math.Min(gc.MaxApplyAmount.Value, check.CurrentBalance)
                : check.CurrentBalance;
            var amount = Math.Min(Math.Max(0m, applyCap), uncovered);
            if (amount > 0m)
            {
                coverage.Add(new GiftCardCoverage(gc.GiftCardId, amount));
                uncovered -= amount;
            }
        }

        return coverage;
    }

    /// <summary>
    /// Remembers on the invoice which gift cards the gateway charge was reduced by. The checkout session holding them
    /// is only readable from the shopper's browser, so without this a webhook could not settle the gift card share of
    /// an order whose shopper paid and never came back.
    /// </summary>
    internal static async Task SaveCoverageAsync(
        IInvoiceService invoiceService,
        Invoice invoice,
        IReadOnlyList<GiftCardCoverage> coverage,
        CancellationToken ct)
    {
        var value = coverage.Count == 0
            ? null
            : string.Join('|', coverage.Select(c => $"{c.GiftCardId:N}:{c.Amount.ToString(CultureInfo.InvariantCulture)}"));
        var current = invoice.ExtendedData.GetValueOrDefault(Constants.ExtendedDataKeys.PendingGiftCardCoverage)
            .UnwrapJsonElement()?.ToString();
        if (string.Equals(current ?? string.Empty, value ?? string.Empty, StringComparison.Ordinal))
        {
            return;
        }

        await invoiceService.UpdateExtendedDataPropertyAsync(
            invoice.Id,
            Constants.ExtendedDataKeys.PendingGiftCardCoverage,
            value,
            ct);
    }

    /// <summary>
    /// Redeems the coverage saved by <see cref="SaveCoverageAsync"/> once a webhook has recorded the gateway share.
    /// </summary>
    internal static async Task SettleSavedCoverageAsync(
        IGiftCardService giftCardService,
        IPaymentService paymentService,
        ILogger logger,
        Invoice invoice,
        CancellationToken ct)
    {
        var saved = invoice.ExtendedData.GetValueOrDefault(Constants.ExtendedDataKeys.PendingGiftCardCoverage)
            .UnwrapJsonElement()?.ToString();
        if (string.IsNullOrWhiteSpace(saved) || invoice.IsCancelled || invoice.IsDeleted)
        {
            return;
        }

        var coverage = new List<GiftCardCoverage>();
        foreach (var entry in saved.Split('|'))
        {
            if (entry.Split(':') is [var id, var value] &&
                Guid.TryParse(id, out var giftCardId) &&
                decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var amount))
            {
                coverage.Add(new GiftCardCoverage(giftCardId, amount));
            }
        }

        await InvoicePaymentLocks.ExecuteLockedAsync(invoice.Id, async () =>
        {
            var payments = (await paymentService.GetPaymentsForInvoiceAsync(invoice.Id, ct)).ToList();
            var hasGiftCardShareOrRefund = payments.Any(p =>
                p.PaymentSuccess &&
                (p.PaymentType != PaymentType.Payment ||
                 string.Equals(p.PaymentProviderAlias, Constants.PaymentProviders.Aliases.GiftCard, StringComparison.OrdinalIgnoreCase)));
            var balanceDue = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = payments,
                InvoiceTotal = invoice.Total,
                CurrencyCode = invoice.CurrencyCode,
                StoreCurrencyCode = invoice.StoreCurrencyCode
            }).BalanceDue;

            // A larger balance means this wasn't the charge the coverage was reserved for (a deposit, say)
            if (hasGiftCardShareOrRefund || balanceDue <= 0m || balanceDue > coverage.Sum(c => c.Amount))
            {
                return;
            }

            var session = new CheckoutSession { BasketId = invoice.BasketId ?? Guid.Empty };
            foreach (var (giftCardId, amount) in coverage)
            {
                if (await giftCardService.GetGiftCardAsync(giftCardId, ct) is not { } card)
                {
                    continue;
                }

                session.AppliedGiftCards.Add(new AppliedGiftCardSessionItem
                {
                    GiftCardId = card.Id,
                    Code = card.Code,
                    IsPinPreVerified = true,
                    MaskedCode = giftCardService.MaskCode(card.Code),
                    CurrencyCode = card.CurrencyCode,
                    CardType = card.CardType,
                    MaxApplyAmount = amount
                });
            }

            var redeemed = new List<RedeemedGiftCardEntry>();
            var outcome = await RedeemSessionGiftCardsForInvoiceAsync(
                giftCardService,
                paymentService,
                invoice,
                session,
                redeemed,
                authenticatedCustomerId: null,
                ct);
            if (!outcome.Success)
            {
                logger.LogError(
                    "Gift card share of invoice {InvoiceId} could not be redeemed after its gateway payment settled: {Error}. The invoice is only part paid.",
                    invoice.Id,
                    outcome.ErrorMessage);
                await CompensateRedeemedGiftCardsAsync(giftCardService, paymentService, logger, invoice.Id, redeemed, ct);
            }
        }, ct);
    }

    internal static async Task<(bool Success, decimal RemainingBalanceDue, string? ErrorMessage)> RedeemSessionGiftCardsForInvoiceAsync(
        IGiftCardService giftCardService,
        IPaymentService paymentService,
        Invoice invoice,
        CheckoutSession session,
        List<RedeemedGiftCardEntry> redeemedTracker,
        Guid? authenticatedCustomerId,
        CancellationToken ct)
    {
        if (session.AppliedGiftCards.Count == 0)
        {
            return (true, invoice.Total, null);
        }

        if (InvoiceContainsGiftCardPurchase(invoice))
        {
            return (false, invoice.Total, "Gift cards cannot be used to purchase other gift cards.");
        }

        // Fail closed before touching any card balance if a session carries foreign/signed-out account store credit
        foreach (var gc in session.AppliedGiftCards)
        {
            if (gc.OwnerCustomerId.HasValue &&
                (!authenticatedCustomerId.HasValue || gc.OwnerCustomerId.Value != authenticatedCustomerId.Value))
            {
                return (false, invoice.Total, "Applied store credit is no longer valid for the current account. Please refresh checkout and try again.");
            }
        }

        return await InvoicePaymentLocks.ExecuteLockedAsync(invoice.Id, async () =>
        {
            var existingPayments = (await paymentService.GetPaymentsForInvoiceAsync(invoice.Id, ct)).ToList();
            var currentStatus = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = existingPayments,
                InvoiceTotal = invoice.Total,
                CurrencyCode = invoice.CurrencyCode,
                StoreCurrencyCode = invoice.StoreCurrencyCode
            });

            var remaining = currentStatus.BalanceDue;
            if (remaining <= 0m)
            {
                return (true, 0m, (string?)null);
            }

            // Track unrefunded gift-card payments already recorded on this invoice per GiftCardId
            // so retries (e.g., 3DS RequiresAction completion or browser Back) never double-debit the same card.
            var alreadyRedeemedByCard = new Dictionary<Guid, decimal>();
            foreach (var p in existingPayments.Where(p =>
                p.PaymentType == PaymentType.Payment &&
                p.PaymentSuccess &&
                p.CaptureStatus == PaymentCaptureStatus.Captured &&
                string.Equals(p.PaymentProviderAlias, Constants.PaymentProviders.Aliases.GiftCard, StringComparison.OrdinalIgnoreCase)))
            {
                var parts = (p.TransactionId ?? string.Empty).Split(':');
                if (parts.Length < 2 || !Guid.TryParse(parts[1], out var existingCardId))
                {
                    continue;
                }

                var refundedForPayment = existingPayments
                    .Where(r => r.ParentPaymentId == p.Id && r.PaymentSuccess && r.PaymentType is PaymentType.Refund or PaymentType.PartialRefund)
                    .Sum(r => Math.Abs(r.Amount));
                var netActive = Math.Max(0m, p.Amount - refundedForPayment);
                if (netActive > 0m)
                {
                    alreadyRedeemedByCard[existingCardId] = alreadyRedeemedByCard.GetValueOrDefault(existingCardId) + netActive;
                }
            }

            var attemptId = Guid.NewGuid().ToString("N")[..12];

            foreach (var gc in session.AppliedGiftCards)
            {
                if (remaining <= 0m)
                {
                    break;
                }

                // Skip cards from a different display currency (e.g., customer switched currency after applying a card)
                if (!string.Equals(gc.CurrencyCode, invoice.CurrencyCode, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var alreadyAppliedForCard = alreadyRedeemedByCard.GetValueOrDefault(gc.GiftCardId);
                decimal requested;

                if (gc.MaxApplyAmount is > 0m)
                {
                    var remainingForCap = Math.Max(0m, gc.MaxApplyAmount.Value - alreadyAppliedForCard);
                    if (remainingForCap <= 0m)
                    {
                        continue;
                    }

                    if (alreadyAppliedForCard > 0m)
                    {
                        // On 3DS/redirect retry, if this card was already drained on Attempt 1, skip cleanly.
                        var liveCheck = await giftCardService.CheckBalanceAsync(gc.Code, gc.Pin, ct);
                        if (!liveCheck.IsValid || liveCheck.CurrentBalance <= 0m)
                        {
                            continue;
                        }

                        requested = Math.Min(Math.Min(remainingForCap, remaining), liveCheck.CurrentBalance);
                    }
                    else
                    {
                        requested = Math.Min(remainingForCap, remaining);
                    }
                }
                else
                {
                    if (alreadyAppliedForCard > 0m)
                    {
                        // Uncapped card was already applied on Attempt 1 (e.g., $30 card on $100 invoice before 3DS).
                        // Check live balance first so a depleted card is strictly idempotent on retry rather than failing.
                        var liveCheck = await giftCardService.CheckBalanceAsync(gc.Code, gc.Pin, ct);
                        if (!liveCheck.IsValid || liveCheck.CurrentBalance <= 0m)
                        {
                            continue;
                        }

                        requested = Math.Min(remaining, liveCheck.CurrentBalance);
                    }
                    else
                    {
                        requested = remaining;
                    }
                }

                if (requested <= 0m)
                {
                    continue;
                }

                var txRef = $"{GiftCardService.RedemptionReferencePrefix}{invoice.Id:N}-{gc.GiftCardId:N}-{attemptId}";
                var redemption = await giftCardService.RedeemAsync(new RedeemGiftCardParameters
                {
                    Code = gc.Code,
                    Pin = gc.Pin,
                    IsPinPreVerified = gc.IsPinPreVerified,
                    Amount = requested,
                    CurrencyCode = invoice.CurrencyCode,
                    InvoiceId = invoice.Id,
                    TransactionReference = txRef,
                    Description = $"Redeemed for invoice {invoice.InvoiceNumber}"
                }, ct);

                if (!redemption.Success || redemption.GiftCard == null || redemption.Transaction == null || redemption.AmountRedeemed <= 0m)
                {
                    return (false, remaining, redemption.ErrorMessage ?? "Unable to redeem applied gift card.");
                }

                // The gift card debit has committed: recording its payment row must never be aborted by the
                // request token, and a failure must still hand the redemption to the caller's compensation.
                CrudResult<Payment> paymentRecord;
                try
                {
                    paymentRecord = await paymentService.RecordPaymentAsync(new RecordPaymentParameters
                    {
                        InvoiceId = invoice.Id,
                        ProviderAlias = Constants.PaymentProviders.Aliases.GiftCard,
                        MethodAlias = Constants.PaymentProviders.Aliases.GiftCard,
                        MethodDisplayName = gc.CardType == GiftCardType.StoreCredit
                            ? $"Store Credit ({gc.MaskedCode})"
                            : $"Gift Card ({gc.MaskedCode})",
                        TransactionId = $"gc:{redemption.GiftCard.Id:N}:{redemption.Transaction.Id:N}",
                        IdempotencyKey = PaymentIdempotencyKeyHelper.Normalize(txRef),
                        Amount = redemption.AmountRedeemed,
                        CurrencyCode = invoice.CurrencyCode,
                        CaptureStatus = PaymentCaptureStatus.Captured
                    }, CancellationToken.None);
                }
                catch (Exception)
                {
                    redeemedTracker.Add(new RedeemedGiftCardEntry(redemption.GiftCard.Id, redemption.AmountRedeemed, null, txRef));
                    return (false, remaining, "Failed to record gift card payment.");
                }

                if (!paymentRecord.Success)
                {
                    redeemedTracker.Add(new RedeemedGiftCardEntry(redemption.GiftCard.Id, redemption.AmountRedeemed, null, txRef));
                    return (false, remaining, paymentRecord.Messages.FirstOrDefault()?.Message ?? "Failed to record gift card payment.");
                }

                redeemedTracker.Add(new RedeemedGiftCardEntry(
                    redemption.GiftCard.Id,
                    redemption.AmountRedeemed,
                    paymentRecord.ResultObject?.Id,
                    txRef));
                remaining = Math.Max(0m, remaining - redemption.AmountRedeemed);
            }

            return (true, remaining, (string?)null);
        }, ct);
    }

    internal static async Task CompensateRedeemedGiftCardsAsync(
        IGiftCardService giftCardService,
        IPaymentService paymentService,
        ILogger logger,
        Guid invoiceId,
        List<RedeemedGiftCardEntry> redeemedTracker,
        CancellationToken ct)
    {
        if (redeemedTracker.Count == 0)
        {
            return;
        }

        RequestLock.StartFollowUp();
        await InvoicePaymentLocks.ExecuteLockedAsync(invoiceId, async () =>
        {
            foreach (var entry in redeemedTracker)
            {
                // 1. Void the recorded gift-card Payment row FIRST and fail closed if voiding fails.
                //    NEVER credit the gift card balance back while a Captured payment row stays active
                //    on the invoice (which would create a free-money double-value state).
                if (entry.PaymentId.HasValue)
                {
                    var voidSucceeded = false;
                    try
                    {
                        var voidPayment = await paymentService.VoidAuthorizationAsync(new VoidPaymentParameters
                        {
                            PaymentId = entry.PaymentId.Value,
                            Reason = "Automatic split-tender reversal after primary payment failed",
                            IsManualVoid = true,
                            AllowCapturedGiftCardReversal = true
                        }, CancellationToken.None);

                        if (voidPayment.Success)
                        {
                            voidSucceeded = true;
                        }
                        else
                        {
                            logger.LogCritical(
                                "CRITICAL: Failed to reverse gift card payment row {PaymentId} ({Amount}) on invoice {InvoiceId}: {Error}. Aborting gift card balance restoration to prevent double-value state.",
                                entry.PaymentId.Value,
                                entry.Amount,
                                invoiceId,
                                voidPayment.Messages.FirstOrDefault()?.Message);
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.LogCritical(
                            ex,
                            "CRITICAL: Exception reversing gift card payment row {PaymentId} ({Amount}) on invoice {InvoiceId}. Aborting gift card balance restoration to prevent double-value state.",
                            entry.PaymentId.Value,
                            entry.Amount,
                            invoiceId);
                    }

                    if (!voidSucceeded)
                    {
                        continue;
                    }
                }

                // 2. Credit the gift card balance back idempotently using attempt-scoped TransactionReference. A card that
                //    cannot take it leaves a note for staff, and the hourly gift card job repeats a credit that failed.
                try
                {
                    await giftCardService.RefundToGiftCardAsync(new RefundToGiftCardParameters
                    {
                        GiftCardId = entry.GiftCardId,
                        Amount = entry.Amount,
                        InvoiceId = invoiceId,
                        PaymentId = entry.PaymentId,
                        Description = "Automatic reversal after primary payment failed",
                        TransactionReference = GiftCardService.ReversalReferencePrefix + entry.TransactionReference,
                        PerformedBy = "System",
                        IsReversal = true
                    }, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    logger.LogCritical(
                        ex,
                        "CRITICAL: Failed to compensate gift card {GiftCardId} ({Amount}) after payment row {PaymentId} was voided on invoice {InvoiceId}",
                        entry.GiftCardId,
                        entry.Amount,
                        entry.PaymentId,
                        invoiceId);
                }
            }
        }, CancellationToken.None);
    }

    internal static async Task CompensateUnpaidInvoiceGiftCardPaymentsAsync(
        IGiftCardService giftCardService,
        IPaymentService paymentService,
        ILogger logger,
        Guid invoiceId,
        CancellationToken ct)
    {
        RequestLock.StartFollowUp();
        await InvoicePaymentLocks.ExecuteLockedAsync(invoiceId, async () =>
        {
            // Never reverse gift cards on an invoice that is already fully settled/paid (e.g. 100% gift-card order)
            var currentInvoiceStatus = await paymentService.GetInvoicePaymentStatusAsync(invoiceId, ct);
            if (currentInvoiceStatus is InvoicePaymentStatus.Paid or InvoicePaymentStatus.Refunded or InvoicePaymentStatus.PartiallyRefunded)
            {
                return;
            }

            var payments = (await paymentService.GetPaymentsForInvoiceAsync(invoiceId, ct)).ToList();
            var giftCardPayments = payments
                .Where(p =>
                    p.PaymentType == PaymentType.Payment &&
                    p.PaymentSuccess &&
                    p.CaptureStatus == PaymentCaptureStatus.Captured &&
                    string.Equals(p.PaymentProviderAlias, Constants.PaymentProviders.Aliases.GiftCard, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (giftCardPayments.Count == 0)
            {
                return;
            }

            // Only reverse if the invoice still has no settled non-gift-card payment (i.e. cancelled before paying remainder)
            var hasOtherSettledPayment = payments.Any(p =>
                p.PaymentType == PaymentType.Payment &&
                p.PaymentSuccess &&
                !string.Equals(p.PaymentProviderAlias, Constants.PaymentProviders.Aliases.GiftCard, StringComparison.OrdinalIgnoreCase));
            if (hasOtherSettledPayment)
            {
                return;
            }

            var entries = new List<RedeemedGiftCardEntry>();
            foreach (var gcPay in giftCardPayments)
            {
                var alreadyRefunded = payments
                    .Where(r => r.ParentPaymentId == gcPay.Id && r.PaymentSuccess && r.PaymentType is PaymentType.Refund or PaymentType.PartialRefund)
                    .Sum(r => Math.Abs(r.Amount));
                var unrefunded = gcPay.Amount - alreadyRefunded;
                if (unrefunded <= 0m)
                {
                    continue;
                }

                // TransactionId format: gc:{giftCardId:N}:{txId:N}
                var parts = (gcPay.TransactionId ?? string.Empty).Split(':');
                if (parts.Length < 2 || !Guid.TryParse(parts[1], out var giftCardId))
                {
                    continue;
                }

                var txRef = !string.IsNullOrWhiteSpace(gcPay.IdempotencyKey)
                    ? gcPay.IdempotencyKey
                    : $"gc-cancel-{gcPay.Id:N}";
                entries.Add(new RedeemedGiftCardEntry(giftCardId, unrefunded, gcPay.Id, txRef));
            }

            if (entries.Count > 0)
            {
                await CompensateRedeemedGiftCardsAsync(giftCardService, paymentService, logger, invoiceId, entries, ct);
            }
        }, ct);
    }
}
