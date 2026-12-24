using Merchello.AI.Constants;
using Merchello.AI.Security;
using Merchello.Core.Authorization;
using Merchello.Core.GiftCards.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.AI.Core.Tools;

namespace Merchello.AI.Tools;

/// <summary>
/// Retrieves read-only details and transaction ledger for a Merchello gift card.
/// Always masks card codes and never exposes PINs or hashes.
/// </summary>
[AITool(
    MerchelloAIConstants.Tools.GetGiftCard,
    "Get Merchello Gift Card",
    ScopeId = MerchelloAIConstants.ToolScopes.DiscountsRead,
    Tags = ["merchello", "gift-cards", "discounts", "store-credit"])]
public sealed class GetGiftCardTool(
    IServiceScopeFactory serviceScopeFactory) : AIToolBase<GetGiftCardArgs>
{
    public override string Description =>
        "Gets details, balance, status, and transaction history for a Merchello gift card by GiftCardId. Card codes are masked and PINs are never returned.";

    protected override string? DescribeInvocation(GetGiftCardArgs args)
        => $"Loading Merchello gift card {args.GiftCardId}";

    protected override async Task<object> ExecuteAsync(
        GetGiftCardArgs args,
        CancellationToken cancellationToken = default)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var authorizer = scope.ServiceProvider.GetRequiredService<IMerchelloAIToolAuthorizer>();
        if (!authorizer.HasPermission(MerchelloPermissions.Discounts.Read))
        {
            return MerchelloAIToolResults.Unauthorized(MerchelloPermissions.Discounts.Read);
        }

        var resolvedStore = await MerchelloAIStoreScopeHelper.ResolveStoreScopeAsync(
            scope.ServiceProvider,
            authorizer,
            args.StoreKey,
            cancellationToken);
        if (resolvedStore.ErrorResult is not null)
        {
            return resolvedStore.ErrorResult;
        }

        using var storeScope = MerchelloAIStoreScopeHelper.BeginResolvedStoreScope(
            scope.ServiceProvider,
            resolvedStore);

        if (args.GiftCardId == Guid.Empty)
        {
            return MerchelloAIToolResults.InvalidArgument("giftCardId must be a valid non-empty GUID.");
        }

        var giftCardService = scope.ServiceProvider.GetRequiredService<IGiftCardService>();
        var card = await giftCardService.GetGiftCardAsync(args.GiftCardId, cancellationToken);
        if (card is null)
        {
            return MerchelloAIToolResults.NotFound($"Gift card '{args.GiftCardId}' was not found.");
        }

        var canReadCustomerPii = authorizer.HasPermission(MerchelloPermissions.Customers.Read);
        var transactions = await giftCardService.GetTransactionsAsync(card.Id, cancellationToken);

        return new
        {
            giftCardId = card.Id,
            withheld = MerchelloAIToolResults.GetWithheldCustomerNote(canReadCustomerPii),
            maskedCode = MaskCode(card.Code),
            cardType = card.CardType.ToString(),
            status = card.Status.ToString(),
            initialBalance = card.InitialBalance,
            currentBalance = card.CurrentBalance,
            currencyCode = card.CurrencyCode,
            isReloadable = card.IsReloadable,
            purchasedByCustomerId = card.PurchasedByCustomerId,
            issuedToCustomerId = card.IssuedToCustomerId,
            recipientEmail = canReadCustomerPii
                ? MerchelloAIOutputSanitizer.RedactText(card.RecipientEmail)
                : MerchelloAIOutputSanitizer.MaskEmail(card.RecipientEmail),
            recipientName = canReadCustomerPii ? MerchelloAIOutputSanitizer.WrapText(card.RecipientName) : null,
            activationDateUtc = card.ActivationDate,
            expirationDateUtc = card.ExpirationDate,
            dateCreatedUtc = card.DateCreated,
            transactions = transactions
                .OrderByDescending(t => t.DateCreated)
                .Take(50)
                .Select(t => new
                {
                    transactionId = t.Id,
                    type = t.TransactionType.ToString(),
                    amount = t.Amount,
                    balanceAfter = t.BalanceAfter,
                    invoiceId = t.InvoiceId,
                    description = MerchelloAIOutputSanitizer.WrapText(t.Description),
                    dateCreatedUtc = t.DateCreated
                })
                .ToList()
        };
    }

    private static string MaskCode(string code) =>
        string.IsNullOrEmpty(code) || code.Length <= 4 ? "****" : $"****-{code[^4..]}";
}
