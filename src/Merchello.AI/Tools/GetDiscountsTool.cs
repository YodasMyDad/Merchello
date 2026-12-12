using Merchello.AI.Constants;
using Merchello.AI.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Umbraco.AI.Core.Tools;

namespace Merchello.AI.Tools;

/// <summary>
/// Lists and searches Merchello promotional discounts and voucher codes.
/// </summary>
[AITool(
    MerchelloAIConstants.Tools.GetDiscounts,
    "Get Merchello Discounts",
    ScopeId = MerchelloAIConstants.ToolScopes.DiscountsRead,
    Tags = ["merchello", "discounts", "promotions", "vouchers"])]
public sealed class GetDiscountsTool(
    IServiceScopeFactory serviceScopeFactory) : AIToolBase<GetDiscountsArgs>
{
    public override string Description =>
        "Lists Merchello discounts and voucher codes with optional search and status filtering (Draft, Active, Scheduled, Expired, Disabled).";

    protected override string? DescribeInvocation(GetDiscountsArgs args)
        => string.IsNullOrWhiteSpace(args.Status)
            ? "Listing Merchello discounts"
            : $"Listing {args.Status} Merchello discounts";

    protected override async Task<object> ExecuteAsync(
        GetDiscountsArgs args,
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

        DiscountStatus? statusFilter = null;
        if (!string.IsNullOrWhiteSpace(args.Status))
        {
            if (!Enum.TryParse<DiscountStatus>(args.Status, ignoreCase: true, out var parsedStatus))
            {
                return MerchelloAIToolResults.InvalidArgument(
                    $"Invalid status '{args.Status}'. Valid values: Draft, Active, Scheduled, Expired, Disabled.");
            }

            statusFilter = parsedStatus;
        }

        var page = Math.Max(1, args.Page);
        var pageSize = Math.Clamp(args.PageSize, 1, 50);

        var discountService = scope.ServiceProvider.GetRequiredService<IDiscountService>();
        var storeSettingsService = scope.ServiceProvider.GetService<IMerchelloStoreSettingsService>();
        var merchelloSettings = scope.ServiceProvider.GetService<IOptions<MerchelloSettings>>();

        var result = await discountService.QueryAsync(
            new DiscountQueryParameters
            {
                SearchTerm = args.Search,
                Status = statusFilter,
                Page = page,
                PageSize = pageSize
            },
            cancellationToken);

        var storeCurrencyCode = storeSettingsService != null
            ? (await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken)).Merchello.StoreCurrencyCode
            : merchelloSettings?.Value.StoreCurrencyCode;

        return new
        {
            page = result.PageIndex,
            totalPages = result.TotalPages,
            totalItems = result.TotalItems,
            storeCurrencyCode,
            items = result.Items.Select(d => new
            {
                discountId = d.Id,
                name = MerchelloAIOutputSanitizer.WrapText(d.Name),
                description = MerchelloAIOutputSanitizer.WrapText(d.Description),
                status = d.Status.ToString(),
                category = d.Category.ToString(),
                method = d.Method.ToString(),
                code = MerchelloAIOutputSanitizer.RedactText(d.Code),
                valueType = d.ValueType.ToString(),
                value = d.Value,
                currencyCode = storeCurrencyCode,
                startsAtUtc = d.StartsAt,
                endsAtUtc = d.EndsAt,
                totalUsageLimit = d.TotalUsageLimit,
                perCustomerUsageLimit = d.PerCustomerUsageLimit,
                requirementType = d.RequirementType.ToString(),
                requirementValue = d.RequirementValue,
                canCombineWithProductDiscounts = d.CanCombineWithProductDiscounts,
                canCombineWithOrderDiscounts = d.CanCombineWithOrderDiscounts,
                canCombineWithShippingDiscounts = d.CanCombineWithShippingDiscounts
            }).ToList()
        };
    }
}
