using Merchello.AI.Constants;
using Merchello.AI.Security;
using Merchello.Core.Authorization;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.AI.Core.Tools;

namespace Merchello.AI.Tools;

/// <summary>
/// Searches and lists Merchello gift cards with masked codes.
/// </summary>
[AITool(
    MerchelloAIConstants.Tools.SearchGiftCards,
    "Search Merchello Gift Cards",
    ScopeId = MerchelloAIConstants.ToolScopes.DiscountsRead,
    Tags = ["merchello", "gift-cards", "discounts", "store-credit"])]
public sealed class SearchGiftCardsTool(
    IServiceScopeFactory serviceScopeFactory) : AIToolBase<SearchGiftCardsArgs>
{
    public override string Description =>
        "Searches Merchello gift cards with optional status, search term, or customer filters. Card codes are masked and PINs are never returned.";

    protected override string? DescribeInvocation(SearchGiftCardsArgs args)
        => string.IsNullOrWhiteSpace(args.Status)
            ? "Searching Merchello gift cards"
            : $"Searching {args.Status} Merchello gift cards";

    protected override async Task<object> ExecuteAsync(
        SearchGiftCardsArgs args,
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

        GiftCardStatus? statusFilter = null;
        if (!string.IsNullOrWhiteSpace(args.Status))
        {
            if (!Enum.TryParse<GiftCardStatus>(args.Status, ignoreCase: true, out var parsed))
            {
                return MerchelloAIToolResults.InvalidArgument(
                    $"Invalid status '{args.Status}'. Valid values: Inactive, Active, Depleted, Expired, Suspended, Cancelled.");
            }

            statusFilter = parsed;
        }

        var canReadCustomerPii = authorizer.HasPermission(MerchelloPermissions.Customers.Read);
        var giftCardService = scope.ServiceProvider.GetRequiredService<IGiftCardService>();
        var result = await giftCardService.QueryGiftCardsAsync(new GiftCardQueryParameters
        {
            Search = args.Search,
            ExcludeSensitiveCodeSearch = true,
            CanSearchCustomerEmail = canReadCustomerPii,
            Status = statusFilter,
            CustomerId = args.CustomerId,
            Page = Math.Max(1, args.Page),
            PageSize = Math.Clamp(args.PageSize, 1, 50)
        }, cancellationToken);

        return new
        {
            page = result.PageIndex,
            totalPages = result.TotalPages,
            totalItems = result.TotalItems,
            items = result.Items.Select(c => new
            {
                giftCardId = c.Id,
                maskedCode = string.IsNullOrEmpty(c.Code) || c.Code.Length <= 4 ? "****" : $"****-{c.Code[^4..]}",
                status = c.Status.ToString(),
                cardType = c.CardType.ToString(),
                initialBalance = c.InitialBalance,
                currentBalance = c.CurrentBalance,
                currencyCode = c.CurrencyCode,
                recipientEmail = canReadCustomerPii
                    ? MerchelloAIOutputSanitizer.RedactText(c.RecipientEmail)
                    : MerchelloAIOutputSanitizer.MaskEmail(c.RecipientEmail),
                recipientName = canReadCustomerPii ? MerchelloAIOutputSanitizer.WrapText(c.RecipientName) : null,
                expirationDateUtc = c.ExpirationDate,
                dateCreatedUtc = c.DateCreated
            }).ToList()
        };
    }
}
