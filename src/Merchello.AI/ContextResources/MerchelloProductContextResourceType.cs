using System.Globalization;
using System.Text;
using Merchello.AI.Constants;
using Merchello.AI.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.AI.Core.Contexts.ResourceTypes;

namespace Merchello.AI.ContextResources;

/// <summary>
/// Native Umbraco.AI Context Resource Type that grounds AI prompts and Copilot with a live
/// Merchello product's description, SEO metadata, options, add-ons, and variant pricing.
/// Singleton-safe: resolves all scoped services inside <see cref="IServiceScopeFactory"/>.
/// </summary>
[AIContextResourceType(
    MerchelloAIConstants.ContextResourceTypes.MerchelloProduct,
    "Merchello Product",
    Description = "Grounds AI with a live Merchello product including description, SEO fields, options, and variant pricing.",
    Icon = "icon-shopping-basket")]
public sealed class MerchelloProductContextResourceType(
    IAIContextResourceTypeInfrastructure infrastructure,
    IServiceScopeFactory serviceScopeFactory)
    : AIContextResourceTypeBase<MerchelloProductContextResourceSettings, MerchelloProductContextResourceData>(infrastructure)
{
    public override async Task<MerchelloProductContextResourceData?> ResolveDataAsync(
        MerchelloProductContextResourceSettings settings,
        CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(settings.ProductRootId, out var productRootId) || productRootId == Guid.Empty)
        {
            return null;
        }

        using var scope = serviceScopeFactory.CreateScope();
        var authorizer = scope.ServiceProvider.GetRequiredService<IMerchelloAIToolAuthorizer>();
        if (!authorizer.HasPermission(MerchelloPermissions.Catalog.Read))
        {
            return null;
        }

        var resolvedStore = await MerchelloAIStoreScopeHelper.ResolveStoreScopeAsync(
            scope.ServiceProvider,
            authorizer,
            requestedStoreKey: settings.StoreId,
            cancellationToken);
        if (resolvedStore.ErrorResult is not null)
        {
            return null;
        }

        using var storeScope = MerchelloAIStoreScopeHelper.BeginResolvedStoreScope(
            scope.ServiceProvider,
            resolvedStore);

        var allowedProductRootIds = await MerchelloAIStoreScopeHelper.GetAllowedProductRootIdsAsync(
            scope.ServiceProvider,
            cancellationToken);
        if (allowedProductRootIds is not null && !allowedProductRootIds.Contains(productRootId))
        {
            return null;
        }

        var productService = scope.ServiceProvider.GetRequiredService<IProductService>();
        var storeSettingsService = scope.ServiceProvider.GetRequiredService<IMerchelloStoreSettingsService>();

        var product = await productService.GetProductRootWithDetails(productRootId, cancellationToken);
        if (product is null)
        {
            return null;
        }

        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
        var currency = runtime.Merchello.StoreCurrencyCode;

        var options = product.ProductOptions
            .Select(o =>
            {
                var kind = o.IsVariant ? "Variant" : "Add-on";
                var vals = string.Join(", ", o.Values.Select(v => v.Name).Where(n => !string.IsNullOrWhiteSpace(n)));
                return string.IsNullOrWhiteSpace(vals) ? $"{o.Name} ({kind})" : $"{o.Name} ({kind}): {vals}";
            })
            .ToList();

        var variants = settings.IncludeVariants
            ? product.Variants
                .Take(40)
                .Select(v =>
                {
                    var sale = Core.Products.Extensions.ProductSalePricingExtensions.GetEffectiveSalePricing(
                        v.Price, v.OnSale, v.PreviousPrice, v.SaleStartUtc, v.SaleEndUtc);
                    var priceText = sale.EffectivePrice.ToString("0.00", CultureInfo.InvariantCulture);
                    var availability = v.CanPurchase ? "Purchasable" : "Unavailable";
                    var skuPart = string.IsNullOrWhiteSpace(v.Sku) ? string.Empty : $" [{v.Sku}]";
                    return $"{v.Name}{skuPart}: {currency} {priceText} ({availability})";
                })
                .ToList()
            : [];

        return new MerchelloProductContextResourceData
        {
            ProductRootId = product.Id,
            RootName = product.RootName,
            CurrencyCode = currency,
            ProductTypeName = product.ProductTypeName,
            TaxGroupName = product.TaxGroupName,
            IsDigitalProduct = product.IsDigitalProduct,
            Description = product.Description,
            PageTitle = product.PageTitle,
            MetaDescription = product.MetaDescription,
            Options = options,
            Variants = variants
        };
    }

    protected override string FormatDataForLlm(MerchelloProductContextResourceData data)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"## Merchello Product: {MerchelloAIOutputSanitizer.WrapText(data.RootName)}");
        sb.AppendLine($"- **Product ID**: `{data.ProductRootId}`");
        if (!string.IsNullOrWhiteSpace(data.ProductTypeName))
        {
            sb.AppendLine($"- **Product Type**: {MerchelloAIOutputSanitizer.WrapText(data.ProductTypeName)}");
        }

        if (!string.IsNullOrWhiteSpace(data.TaxGroupName))
        {
            sb.AppendLine($"- **Tax Group**: {MerchelloAIOutputSanitizer.WrapText(data.TaxGroupName)}");
        }

        sb.AppendLine($"- **Fulfilment Type**: {(data.IsDigitalProduct ? "Digital" : "Physical")}");

        if (!string.IsNullOrWhiteSpace(data.Description))
        {
            sb.AppendLine();
            sb.AppendLine("### Description");
            sb.AppendLine(MerchelloAIOutputSanitizer.WrapText(data.Description));
        }

        if (!string.IsNullOrWhiteSpace(data.PageTitle) || !string.IsNullOrWhiteSpace(data.MetaDescription))
        {
            sb.AppendLine();
            sb.AppendLine("### SEO");
            if (!string.IsNullOrWhiteSpace(data.PageTitle))
            {
                sb.AppendLine($"- **Page Title**: {MerchelloAIOutputSanitizer.WrapText(data.PageTitle)}");
            }

            if (!string.IsNullOrWhiteSpace(data.MetaDescription))
            {
                sb.AppendLine($"- **Meta Description**: {MerchelloAIOutputSanitizer.WrapText(data.MetaDescription)}");
            }
        }

        if (data.Options.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("### Options");
            foreach (var option in data.Options)
            {
                sb.AppendLine($"- {MerchelloAIOutputSanitizer.WrapText(option)}");
            }
        }

        if (data.Variants.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("### Variants");
            foreach (var variant in data.Variants)
            {
                sb.AppendLine($"- {MerchelloAIOutputSanitizer.WrapText(variant)}");
            }
        }

        return sb.ToString().TrimEnd();
    }
}
