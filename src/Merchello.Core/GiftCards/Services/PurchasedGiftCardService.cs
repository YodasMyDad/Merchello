using Merchello.Core.Accounting.Models;
using Merchello.Core.Customers.Services;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.GiftCards.Services;

/// <summary>
/// Issues the gift cards that were bought on an invoice. <see cref="PurchasedGiftCards"/> has the rules.
/// </summary>
/// <remarks>
/// Never twice: one run per invoice at a time in this process (<see cref="InvoicePaymentLocks"/>), and across servers the
/// unique index on <c>(SourceInvoiceId, SourceLineItemId, IssuanceIndex)</c>. The rules are checked again in the
/// transaction that saves the card, with the invoice locked, so a refund or hold at the same moment is seen.
/// </remarks>
public class PurchasedGiftCardService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IPaymentService paymentService,
    ICurrencyService currencyService,
    IGiftCardService giftCardService,
    ILogger<PurchasedGiftCardService> logger,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    ICustomerOrderVisibilityService? orderVisibilityService = null) : IPurchasedGiftCardService
{
    private const string NoLongerWaitingMessage = "This gift card was issued already, or its order or payment changed.";

    /// <inheritdoc />
    public async Task IssueAsync(Guid invoiceId, CancellationToken cancellationToken = default) =>
        await InvoicePaymentLocks.ExecuteLockedAsync(invoiceId, async () =>
        {
            if (await GetPlanAsync(invoiceId, cancellationToken) is not { } plan)
            {
                return;
            }

            // Enter the purchasing invoice's store scope synchronously so newly issued gift cards
            // inherit the owning store's StoreId and runtime settings even under All-Stores or webhook contexts.
            var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(
                plan.Invoice.StoreId,
                multiStoreService,
                cancellationToken);
            using var invoiceStoreScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

            List<string> failures = [];
            var hasChanged = false;
            foreach (var bought in plan.ToIssue)
            {
                var failedUnits = 0;
                foreach (var slot in bought.Slots)
                {
                    switch (await IssueAsync(plan.Invoice, bought.Line, slot, "Checkout", decidedRefundIds: null, cancellationToken))
                    {
                        case { Success: false }:
                            failedUnits++;
                            break;
                        case { ResultObject: null }:
                            hasChanged = true;
                            break;
                    }
                }

                if (failedUnits > 0)
                {
                    failures.Add($"{PurchasedGiftCards.Describe(bought.Line, failedUnits)} could not be issued. To try again, press \"Issue gift card\" on this order.");
                }
            }

            var notes = hasChanged
                ? (await GetPlanAsync(invoiceId, cancellationToken))?.Notes ?? []
                : plan.Notes;
            await GiftCardStaffNotes.AddAsync(efCoreScopeProvider, logger, invoiceId, [.. notes, .. failures], onlyOnce: true);
        }, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<WaitingGiftCard>> GetWaitingAsync(Guid invoiceId, CancellationToken cancellationToken = default)
    {
        if (await GetPlanAsync(invoiceId, cancellationToken) is not { } plan ||
            !plan.Invoice.StoreId.MatchesStoreScope(storeContext))
        {
            return [];
        }

        return
        [
            .. plan.Unclear.SelectMany(bought => Map(bought, plan.RefundedAmount)),
            .. plan.ToIssue.SelectMany(bought => Map(bought, null))
        ];

        IEnumerable<WaitingGiftCard> Map(PurchasedGiftCard bought, decimal? unclearRefund) =>
            bought.Slots.Select(slot => new WaitingGiftCard
            {
                LineItemId = bought.Line.Id,
                IssuanceIndex = slot,
                Name = bought.Line.Name,
                Amount = bought.Line.Amount,
                CurrencyCode = plan.Invoice.CurrencyCode,
                UnclearRefundAmount = unclearRefund
            });
    }

    /// <inheritdoc />
    public async Task<CrudResult<GiftCard>> IssueWaitingAsync(
        IssueWaitingGiftCardParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<GiftCard>();
        await InvoicePaymentLocks.ExecuteLockedAsync(parameters.InvoiceId, async () =>
        {
            var plan = await GetPlanAsync(parameters.InvoiceId, cancellationToken);
            var bought = plan?.Unclear.Concat(plan.ToIssue)
                .FirstOrDefault(x => x.Line.Id == parameters.LineItemId && x.Slots.Contains(parameters.IssuanceIndex));
            if (plan == null || bought == null || !plan.Invoice.StoreId.MatchesStoreScope(storeContext))
            {
                result.AddWarningMessage(NoLongerWaitingMessage);
                return;
            }

            var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(
                plan.Invoice.StoreId,
                multiStoreService,
                cancellationToken);
            using var invoiceStoreScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

            var issued = await IssueAsync(
                plan.Invoice,
                bought.Line,
                parameters.IssuanceIndex,
                parameters.PerformedBy,
                plan.RefundIds,
                cancellationToken);
            if (!issued.Success)
            {
                result = issued;
                return;
            }

            // Another server was faster, or the order or payment changed.
            if (issued.ResultObject == null || issued.Messages.Any(m => m.ResultMessageType == ResultMessageType.Warning))
            {
                result.AddWarningMessage(NoLongerWaitingMessage);
                return;
            }

            result.ResultObject = issued.ResultObject;
            await TryAddNoteAsync(parameters.InvoiceId, $"{PurchasedGiftCards.Describe(bought.Line, 1)} was issued by {parameters.PerformedBy}.");
        }, cancellationToken);
        return result;
    }

    // The card exists now, so a note that fails must not look like a card that failed.
    private async Task TryAddNoteAsync(Guid invoiceId, string note)
    {
        try
        {
            await GiftCardStaffNotes.AddAsync(efCoreScopeProvider, logger, invoiceId, [note], onlyOnce: false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The note about an issued gift card could not be saved for invoice {InvoiceId}", invoiceId);
        }
    }

    private async Task<PurchasedGiftCardPlan?> GetPlanAsync(Guid invoiceId, CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var plan = await scope.ExecuteWithContextAsync(async db =>
            await PurchasedGiftCards.CreatePlanAsync(db, invoiceId, paymentService, currencyService, cancellationToken));
        scope.Complete();
        return plan;
    }

    private async Task<CrudResult<GiftCard>> IssueAsync(
        Invoice invoice,
        LineItem line,
        int slot,
        string performedBy,
        IReadOnlyCollection<Guid>? decidedRefundIds,
        CancellationToken cancellationToken)
    {
        // Staff decided, so the refunds they knew about do not take the card back.
        Dictionary<string, object> extendedData = [];
        GiftCardRefundDecision.Write(extendedData, decidedRefundIds ?? []);

        var billingEmail = invoice.BillingAddress?.Email;
        var recipientEmail = ExtractString(line.ExtendedData, Constants.ExtendedDataKeys.GiftCardRecipientEmail) ?? billingEmail;

        // The account may belong to somebody who registered the buyer's address. The card then goes by address only.
        var isAccountOfBuyer = orderVisibilityService == null || !await orderVisibilityService.IsHiddenAsync(invoice, cancellationToken);
        CrudResult<GiftCard> result;
        try
        {
            result = await giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
            {
                InitialBalance = line.Amount,
                CurrencyCode = invoice.CurrencyCode,
                CardType = GiftCardType.Digital,
                ActivateImmediately = true,
                PurchasedByCustomerId = invoice.CustomerId,
                IssuedToCustomerId = isAccountOfBuyer && EmailAddressMatch.IsSame(recipientEmail, billingEmail)
                    ? invoice.CustomerId
                    : null,
                RecipientEmail = recipientEmail,
                RecipientName = ExtractString(line.ExtendedData, Constants.ExtendedDataKeys.GiftCardRecipientName)
                    ?? invoice.BillingAddress?.Name,
                PersonalMessage = ExtractString(line.ExtendedData, Constants.ExtendedDataKeys.GiftCardPersonalMessage),
                SourceInvoiceId = invoice.Id,
                SourceLineItemId = line.Id,
                IssuanceIndex = slot,
                PerformedBy = performedBy,
                ExtendedData = extendedData,
                IsStillWanted = async (db, ct) =>
                {
                    var plan = await PurchasedGiftCards.CreatePlanAsync(db, invoice.Id, paymentService, currencyService, ct);
                    return plan != null &&
                           (decidedRefundIds != null ? plan.ToIssue.Concat(plan.Unclear) : plan.ToIssue)
                           .Any(x => x.Line.Id == line.Id && x.Slots.Contains(slot));
                }
            }, cancellationToken);
        }
        catch (Exception ex)
        {
            // One card must not stop the others.
            logger.LogError(
                ex,
                "Error issuing purchased gift card for invoice {InvoiceId}, line item {LineItemId}, slot {IssuanceIndex}",
                invoice.Id,
                line.Id,
                slot);
            result = new CrudResult<GiftCard>();
            result.AddErrorMessage("The gift card could not be issued.");
        }

        if (!result.Success)
        {
            logger.LogWarning(
                "Failed to issue purchased gift card for invoice {InvoiceId}, line item {LineItemId}, slot {IssuanceIndex}: {Message}",
                invoice.Id,
                line.Id,
                slot,
                result.Messages.FirstOrDefault()?.Message);
        }

        return result;
    }

    private static string? ExtractString(Dictionary<string, object>? data, string key)
    {
        if (data == null || !data.TryGetValue(key, out var raw))
        {
            return null;
        }

        var unwrapped = raw.UnwrapJsonElement();
        var value = unwrapped?.ToString();
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
