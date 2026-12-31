using Merchello.AI.Constants;
using Merchello.AI.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Umbraco.AI.Core.Tools;

namespace Merchello.AI.Tools;

/// <summary>
/// Searches Merchello customers by name or email address.
/// </summary>
[AITool(
    MerchelloAIConstants.Tools.SearchCustomers,
    "Search Merchello Customers",
    ScopeId = MerchelloAIConstants.ToolScopes.CustomersRead,
    Tags = ["merchello", "customers", "search"])]
public sealed class SearchCustomersTool(
    IServiceScopeFactory serviceScopeFactory) : AIToolBase<SearchCustomersArgs>
{
    public override string Description =>
        "Searches Merchello customers by name or email address. Returns customer IDs, names, emails, order counts, tags, marketing consent, and B2B account terms.";

    protected override string? DescribeInvocation(SearchCustomersArgs args)
        => string.IsNullOrWhiteSpace(args.Search)
            ? "Listing Merchello customers"
            : $"Searching Merchello customers for '{args.Search}'";

    protected override async Task<object> ExecuteAsync(
        SearchCustomersArgs args,
        CancellationToken cancellationToken = default)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var authorizer = scope.ServiceProvider.GetRequiredService<IMerchelloAIToolAuthorizer>();
        if (!authorizer.HasPermission(MerchelloPermissions.Customers.Read))
        {
            return MerchelloAIToolResults.Unauthorized(MerchelloPermissions.Customers.Read);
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

        var customerService = scope.ServiceProvider.GetRequiredService<ICustomerService>();
        var storeSettingsService = scope.ServiceProvider.GetService<IMerchelloStoreSettingsService>();
        var merchelloSettings = scope.ServiceProvider.GetService<IOptions<MerchelloSettings>>();

        var canReadOrders = authorizer.HasPermission(MerchelloPermissions.Orders.Read);
        var page = Math.Max(1, args.Page);
        var pageSize = Math.Clamp(args.PageSize, 1, 50);

        var result = await customerService.GetPagedAsync(
            new CustomerQueryParameters
            {
                Search = args.Search,
                Page = page,
                PageSize = pageSize
            },
            cancellationToken);

        var storeCurrencyCode = storeSettingsService != null
            ? (await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken)).Merchello.StoreCurrencyCode
            : merchelloSettings?.Value.StoreCurrencyCode;

        return new
        {
            page = result.Page,
            totalPages = result.TotalPages,
            totalItems = result.TotalItems,
            storeCurrencyCode,
            withheld = MerchelloAIToolResults.GetWithheldNote("Order counts are", canReadOrders, MerchelloPermissions.Orders.Read),
            items = result.Items.Select(c => new
            {
                customerId = c.Id,
                email = MerchelloAIOutputSanitizer.RedactText(c.Email),
                firstName = MerchelloAIOutputSanitizer.WrapText(c.FirstName),
                lastName = MerchelloAIOutputSanitizer.WrapText(c.LastName),
                orderCount = canReadOrders ? c.OrderCount : (int?)null,
                tags = MerchelloAIOutputSanitizer.WrapList(c.Tags),
                isFlagged = c.IsFlagged,
                acceptsMarketing = c.AcceptsMarketing,
                hasAccountTerms = c.HasAccountTerms,
                paymentTermsDays = c.PaymentTermsDays,
                creditLimit = c.CreditLimit,
                creditLimitCurrencyCode = storeCurrencyCode,
                dateCreatedUtc = c.DateCreated
            }).ToList()
        };
    }
}
