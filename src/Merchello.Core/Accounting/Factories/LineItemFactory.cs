using System.Globalization;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Services.Interfaces;

namespace Merchello.Core.Accounting.Factories;

public class LineItemFactory(ICurrencyService currencyService)
{
    /// <summary>
    /// Keeps on a line that its product is not released yet, so documents and emails can tell the customer.
    /// </summary>
    internal static void SetReleaseFacts(Dictionary<string, object> extendedData, bool isPreOrder, DateTime? expectedReleaseDateUtc)
    {
        if (isPreOrder)
        {
            extendedData[Constants.ExtendedDataKeys.IsPreOrder] = true;
        }

        if (expectedReleaseDateUtc.HasValue)
        {
            extendedData[Constants.ExtendedDataKeys.ExpectedReleaseDateUtc] =
                expectedReleaseDateUtc.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// Creates a line item from a product.
    /// </summary>
    public LineItem CreateFromProduct(Product product, int quantity)
    {
        var taxRate = product.ProductRoot.TaxGroup?.TaxPercentage ?? 0m;
        var extendedData = new Dictionary<string, object>();
        SetReleaseFacts(extendedData, product.IsPreOrder, product.ExpectedReleaseDateUtc);

        return new LineItem
        {
            Id = GuidExtensions.NewSequentialGuid,
            ProductId = product.Id,
            Name = product.Name,
            Sku = product.Sku,
            Quantity = quantity,
            Amount = product.GetEffectiveSalePricing().EffectivePrice,
            Cost = product.CostOfGoods,
            LineItemType = LineItemType.Product,
            IsTaxable = product.ProductRoot.TaxGroupId != Guid.Empty,
            TaxRate = taxRate,
            TaxGroupId = product.ProductRoot.TaxGroupId,
            ExtendedData = extendedData
        };
    }

    /// <summary>
    /// Creates a product line item for auto-add upsell scenarios.
    /// </summary>
    public LineItem CreateAutoAddProductLineItem(
        Guid productId,
        string name,
        string sku,
        decimal amount,
        Dictionary<string, object>? extendedData = null)
    {
        return new LineItem
        {
            Id = GuidExtensions.NewSequentialGuid,
            ProductId = productId,
            Name = name,
            Sku = sku,
            Quantity = 1,
            Amount = amount,
            LineItemType = LineItemType.Product,
            ExtendedData = extendedData != null ? new Dictionary<string, object>(extendedData) : []
        };
    }

    /// <summary>
    /// Creates a detached copy of a basket line item for a single concurrency-retry attempt
    /// so in-place merge mutations inside LineItemService.AddLineItem do not compound across retries.
    /// </summary>
    public LineItem CloneForBasketAdd(LineItem source, int quantity)
    {
        return new LineItem
        {
            Id = source.Id,
            ProductId = source.ProductId,
            Name = source.Name,
            Sku = source.Sku,
            Quantity = quantity,
            Amount = source.Amount,
            OriginalAmount = source.OriginalAmount,
            Cost = source.Cost,
            TaxRate = source.TaxRate,
            TaxGroupId = source.TaxGroupId,
            IsTaxable = source.IsTaxable,
            LineItemType = source.LineItemType,
            DependantLineItemSku = source.DependantLineItemSku,
            FrozenUnitPrice = source.FrozenUnitPrice,
            PriceFrozenAtUtc = source.PriceFrozenAtUtc,
            PresentmentUnitPriceOverride = source.PresentmentUnitPriceOverride,
            PriceListId = source.PriceListId,
            CustomPropertiesJson = source.CustomPropertiesJson,
            ProtectedExtendedDataJson = source.ProtectedExtendedDataJson,
            ExtendedData = new Dictionary<string, object>(source.ExtendedData)
        };
    }

    /// <summary>
    /// Creates an add-on line item for a basket from a product option value.
    /// Ensures TaxGroupId is preserved and tax rate is resolved from the product's tax group.
    /// </summary>
    public LineItem CreateAddonForBasket(
        Product product,
        ProductOption option,
        ProductOptionValue value,
        string dependantLineItemSku,
        Guid? parentLineItemId,
        int quantity)
    {
        var taxRate = product.ProductRoot.TaxGroup?.TaxPercentage ?? 0m;
        var rawSku = string.IsNullOrWhiteSpace(value.SkuSuffix)
            ? $"ADDON-{value.Id.ToString()[..8]}"
            : $"{product.Sku}-{value.SkuSuffix}";
        var sku = rawSku.Length <= 200 ? rawSku : rawSku[..200];

        return new LineItem
        {
            Id = GuidExtensions.NewSequentialGuid,
            Name = $"{option.Name}: {value.Name}",
            Sku = sku,
            DependantLineItemSku = dependantLineItemSku,
            Quantity = quantity,
            Amount = value.PriceAdjustment,
            LineItemType = LineItemType.Addon,
            IsTaxable = product.ProductRoot.TaxGroupId != Guid.Empty,
            TaxRate = taxRate,
            TaxGroupId = product.ProductRoot.TaxGroupId,
            ExtendedData = new Dictionary<string, object>
            {
                ["AddonOptionId"] = option.Id.ToString(),
                ["AddonValueId"] = value.Id.ToString(),
                ["CostAdjustment"] = value.CostAdjustment,
                ["WeightKg"] = value.WeightKg ?? 0m,
                [Constants.ExtendedDataKeys.ParentLineItemId] = parentLineItemId?.ToString() ?? string.Empty
            }
        };
    }

    /// <summary>
    /// Creates a shipping line item.
    /// </summary>
    public LineItem CreateShippingLineItem(string name, decimal amount)
    {
        return new LineItem
        {
            Id = GuidExtensions.NewSequentialGuid,
            Name = name,
            Quantity = 1,
            Amount = amount,
            LineItemType = LineItemType.Shipping,
            IsTaxable = false
        };
    }

    /// <summary>
    /// Creates a payment processing fee / surcharge line item for an order.
    /// </summary>
    public LineItem CreatePaymentFee(
        Guid orderId,
        string name,
        string sku,
        decimal amount,
        bool isTaxable,
        decimal taxRate,
        Guid? taxGroupId,
        string providerAlias,
        string methodAlias)
    {
        return new LineItem
        {
            Id = GuidExtensions.NewSequentialGuid,
            OrderId = orderId,
            Name = name,
            Sku = sku,
            Quantity = 1,
            Amount = amount,
            LineItemType = LineItemType.PaymentFee,
            IsTaxable = isTaxable,
            TaxRate = taxRate,
            TaxGroupId = taxGroupId,
            ExtendedData = new Dictionary<string, object>
            {
                [Constants.ExtendedDataKeys.PaymentFeeProviderAlias] = providerAlias,
                [Constants.ExtendedDataKeys.PaymentFeeMethodAlias] = methodAlias
            }
        };
    }

    /// <summary>
    /// Creates an order line item from a basket line item with allocated quantity and amount.
    /// Used during order creation when basket items may be split across multiple orders.
    /// </summary>
    /// <param name="basketLineItem">The source basket line item</param>
    /// <param name="allocatedQuantity">Quantity allocated to this order</param>
    /// <param name="allocatedAmount">Amount allocated to this order</param>
    /// <param name="cost">Cost of goods for this item (captured at order time for profit calculations)</param>
    public LineItem CreateForOrder(
        LineItem basketLineItem,
        int allocatedQuantity,
        decimal allocatedAmount,
        decimal cost = 0)
    {
        return new LineItem
        {
            Id = GuidExtensions.NewSequentialGuid,
            ProductId = basketLineItem.ProductId,
            Name = basketLineItem.Name,
            Sku = basketLineItem.Sku,
            Quantity = allocatedQuantity,
            Amount = allocatedAmount,
            Cost = cost,
            OriginalAmount = basketLineItem.OriginalAmount,
            LineItemType = basketLineItem.LineItemType,
            IsTaxable = basketLineItem.IsTaxable,
            TaxRate = basketLineItem.TaxRate,
            TaxGroupId = basketLineItem.TaxGroupId,
            DependantLineItemSku = basketLineItem.DependantLineItemSku,
            FrozenUnitPrice = basketLineItem.FrozenUnitPrice,
            PriceFrozenAtUtc = basketLineItem.PriceFrozenAtUtc,
            CustomPropertiesJson = basketLineItem.CustomPropertiesJson,
            ProtectedExtendedDataJson = basketLineItem.ProtectedExtendedDataJson,
            ExtendedData = new Dictionary<string, object>(basketLineItem.ExtendedData)
        };
    }

    /// <summary>
    /// Creates an add-on line item for an order (e.g., custom/service items dependent on a product).
    /// Cost is extracted from ExtendedData["CostAdjustment"] if available.
    /// </summary>
    /// <param name="addonItem">The basket add-on line item</param>
    /// <param name="quantity">Quantity allocated to this order</param>
    /// <param name="amount">Amount in presentment currency (converted from store currency)</param>
    public LineItem CreateAddonForOrder(LineItem addonItem, int quantity, decimal amount)
    {
        // Extract cost from ExtendedData if available (stored when add-on was added to basket)
        var cost = GetDecimalFromExtendedData(addonItem.ExtendedData, "CostAdjustment");

        return new LineItem
        {
            Id = GuidExtensions.NewSequentialGuid,
            ProductId = null,
            Name = addonItem.Name,
            Sku = addonItem.Sku,
            Quantity = quantity,
            Amount = amount,
            Cost = cost,
            OriginalAmount = addonItem.OriginalAmount,
            LineItemType = addonItem.LineItemType,
            IsTaxable = addonItem.IsTaxable,
            TaxRate = addonItem.TaxRate,
            TaxGroupId = addonItem.TaxGroupId,
            DependantLineItemSku = addonItem.DependantLineItemSku,
            CustomPropertiesJson = addonItem.CustomPropertiesJson,
            ProtectedExtendedDataJson = addonItem.ProtectedExtendedDataJson,
            ExtendedData = new Dictionary<string, object>(addonItem.ExtendedData)
        };
    }

    /// <summary>
    /// Creates a discount line item for an order, scaling proportionally if the product was split across orders.
    /// For multi-warehouse fulfillment, discounts are allocated proportionally to each order.
    /// </summary>
    /// <param name="discountItem">The basket discount line item</param>
    /// <param name="allocatedQuantity">Quantity allocated to this order</param>
    /// <param name="originalQuantity">Original quantity in the basket</param>
    /// <param name="convertedAmount">Discount amount already converted to presentment currency</param>
    /// <param name="currencyCode">Presentment currency code for proper rounding (e.g., JPY=0dp, BHD=3dp)</param>
    public LineItem CreateDiscountForOrder(
        LineItem discountItem,
        int allocatedQuantity,
        int originalQuantity,
        decimal convertedAmount,
        string currencyCode)
    {
        // Scale discount amount proportionally if quantity was split
        // e.g., if 10 items with £5 discount split 6/4 → £3/£2 discount per order
        var scaleFactor = originalQuantity > 0 ? (decimal)allocatedQuantity / originalQuantity : 1m;
        var scaledAmount = currencyService.Round(convertedAmount * scaleFactor, currencyCode);

        return new LineItem
        {
            Id = GuidExtensions.NewSequentialGuid,
            ProductId = null,
            Name = discountItem.Name,
            Sku = discountItem.Sku,
            Quantity = 1, // Discounts are always qty 1, amount is the discount value
            Amount = scaledAmount,
            OriginalAmount = discountItem.OriginalAmount,
            LineItemType = LineItemType.Discount,
            IsTaxable = false, // Discounts are not taxable
            TaxRate = 0,
            DependantLineItemSku = discountItem.DependantLineItemSku,
            ExtendedData = new Dictionary<string, object>(discountItem.ExtendedData) // Preserves DiscountId, DiscountCode, etc.
        };
    }

    /// <summary>
    /// Creates a line item copy for a shipment with an adjusted quantity.
    /// Used when creating partial shipments from order line items.
    /// </summary>
    /// <param name="source">The source order line item to copy</param>
    /// <param name="quantity">Quantity being shipped (may differ from source for partial shipments)</param>
    public LineItem CreateForShipment(LineItem source, int quantity)
    {
        return new LineItem
        {
            Id = GuidExtensions.NewSequentialGuid,
            ProductId = source.ProductId,
            Name = source.Name,
            Sku = source.Sku,
            Quantity = quantity,
            Amount = source.Amount,
            OriginalAmount = source.OriginalAmount,
            LineItemType = source.LineItemType,
            IsTaxable = source.IsTaxable,
            TaxRate = source.TaxRate,
            DependantLineItemSku = source.DependantLineItemSku,
            CustomPropertiesJson = source.CustomPropertiesJson,
            ProtectedExtendedDataJson = source.ProtectedExtendedDataJson,
            ExtendedData = new Dictionary<string, object>(source.ExtendedData)
        };
    }

    /// <summary>
    /// Creates a discount line item. Amount should be negative (representing a reduction).
    /// </summary>
    public LineItem CreateDiscountLineItem(
        string name,
        string sku,
        decimal amount,
        string? dependantLineItemSku = null,
        Guid? orderId = null,
        Dictionary<string, object>? extendedData = null)
    {
        return new LineItem
        {
            Id = GuidExtensions.NewSequentialGuid,
            OrderId = orderId,
            LineItemType = LineItemType.Discount,
            DependantLineItemSku = dependantLineItemSku,
            Name = name,
            Sku = sku,
            Amount = amount,
            Quantity = 1,
            IsTaxable = false,
            TaxRate = 0,
            ExtendedData = extendedData != null ? new Dictionary<string, object>(extendedData) : []
        };
    }

    /// <summary>
    /// Creates a lightweight line item reference for shipment tracking.
    /// Preserves the source line item's Id for correlation.
    /// </summary>
    public static LineItem CreateShipmentTrackingLineItem(LineItem source, int quantity)
    {
        return new LineItem
        {
            Id = source.Id,
            ProductId = source.ProductId,
            Sku = source.Sku,
            Name = source.Name,
            Quantity = quantity,
            Amount = source.Amount,
            LineItemType = source.LineItemType,
            CustomPropertiesJson = source.CustomPropertiesJson,
            ExtendedData = source.ExtendedData != null
                ? new Dictionary<string, object>(source.ExtendedData)
                : []
        };
    }

    /// <summary>
    /// Creates a custom line item for manual orders.
    /// </summary>
    public static LineItem CreateCustomLineItem(
        Guid orderId,
        string name,
        string sku,
        decimal amount,
        decimal cost,
        int quantity,
        bool isTaxable,
        decimal taxRate,
        Dictionary<string, object>? extendedData = null,
        Guid? taxGroupId = null)
    {
        return new LineItem
        {
            Id = GuidExtensions.NewSequentialGuid,
            OrderId = orderId,
            LineItemType = LineItemType.Custom,
            Name = name,
            Sku = sku,
            Amount = amount,
            Cost = cost,
            Quantity = quantity,
            IsTaxable = isTaxable,
            TaxRate = taxRate,
            TaxGroupId = taxGroupId,
            ExtendedData = extendedData != null ? new Dictionary<string, object>(extendedData) : []
        };
    }

    /// <summary>
    /// Creates a product line item for a recurring subscription renewal order.
    /// Uses <see cref="LineItemType.Product"/> so fulfilment, inventory, RMA returns, digital delivery,
    /// and product analytics treat renewals identically to standard product orders.
    /// </summary>
    public static LineItem CreateSubscriptionRenewalLineItem(
        Guid orderId,
        Guid productId,
        string name,
        string sku,
        decimal unitAmount,
        decimal cost,
        int quantity,
        bool isTaxable,
        decimal taxRate,
        Guid? taxGroupId,
        bool isDigitalProduct,
        decimal? amountInStoreCurrency = null,
        decimal? costInStoreCurrency = null)
    {
        var extendedData = new Dictionary<string, object>
        {
            [Constants.ExtendedDataKeys.IsSubscription] = true
        };

        if (isDigitalProduct)
        {
            extendedData[Constants.ExtendedDataKeys.IsDigital] = true;
        }

        return new LineItem
        {
            Id = GuidExtensions.NewSequentialGuid,
            OrderId = orderId,
            ProductId = productId,
            LineItemType = LineItemType.Product,
            Name = name,
            Sku = sku,
            Amount = unitAmount,
            AmountInStoreCurrency = amountInStoreCurrency,
            Cost = cost,
            CostInStoreCurrency = costInStoreCurrency,
            Quantity = Math.Max(1, quantity),
            IsTaxable = isTaxable,
            TaxRate = taxRate,
            TaxGroupId = taxGroupId,
            ExtendedData = extendedData
        };
    }

    /// <summary>
    /// Creates a virtual line item for invoice edit preview calculations.
    /// </summary>
    public static LineItem CreateVirtualForEditPreview(
        Guid id,
        Guid? productId,
        string? sku,
        string name,
        LineItemType lineItemType,
        decimal amount,
        int quantity,
        bool isTaxable,
        decimal taxRate,
        Guid? taxGroupId,
        string? dependantLineItemSku = null)
    {
        return new LineItem
        {
            Id = id,
            ProductId = productId,
            Sku = sku,
            Name = name,
            LineItemType = lineItemType,
            Amount = amount,
            Quantity = quantity,
            IsTaxable = isTaxable,
            TaxRate = taxRate,
            TaxGroupId = taxGroupId,
            DependantLineItemSku = dependantLineItemSku
        };
    }

    /// <summary>
    /// Clones an existing discount line item for invoice edit preview calculations.
    /// </summary>
    public static LineItem CloneDiscountForPreview(
        LineItem source,
        decimal? amountOverride = null,
        string? dependantLineItemSkuOverride = null)
    {
        return new LineItem
        {
            Id = source.Id,
            OrderId = source.OrderId,
            LineItemType = LineItemType.Discount,
            Name = source.Name,
            Sku = source.Sku,
            DependantLineItemSku = dependantLineItemSkuOverride ?? source.DependantLineItemSku,
            Quantity = 1,
            Amount = amountOverride ?? source.Amount,
            IsTaxable = false,
            TaxRate = 0,
            ExtendedData = new Dictionary<string, object>(source.ExtendedData)
        };
    }

    /// <summary>
    /// Creates a virtual line item for basket simulation during order edit preview.
    /// </summary>
    public static LineItem CreateVirtualForPreview(
        Guid productId,
        string name,
        string sku,
        int quantity,
        decimal unitPrice)
    {
        return new LineItem
        {
            Id = productId, // Use ProductId as the identifier for virtual items
            ProductId = productId,
            Name = name,
            Sku = sku,
            Quantity = quantity,
            Amount = unitPrice * quantity
        };
    }

    /// <summary>
    /// Creates a product line item for an order edit operation.
    /// </summary>
    public static LineItem CreateProductForOrderEdit(
        Guid orderId,
        Product product,
        int quantity,
        bool isTaxable,
        decimal taxRate,
        Dictionary<string, object>? extendedData = null,
        decimal? unitPriceOverride = null,
        decimal? originalAmountOverride = null)
    {
        var unitPrice = unitPriceOverride ?? product.GetEffectiveSalePricing().EffectivePrice;
        var originalAmount = originalAmountOverride ?? unitPrice;

        return new LineItem
        {
            Id = GuidExtensions.NewSequentialGuid,
            OrderId = orderId,
            LineItemType = LineItemType.Product,
            ProductId = product.Id,
            Name = ProductDisplayName.Combine(product.ProductRoot?.RootName, product.Name) ?? "Unknown Product",
            Sku = product.Sku ?? $"PROD-{product.Id:N}"[..20],
            Amount = unitPrice,
            OriginalAmount = originalAmount,
            Quantity = quantity,
            Cost = product.CostOfGoods,
            IsTaxable = isTaxable,
            TaxRate = taxRate,
            TaxGroupId = product.ProductRoot?.TaxGroupId,
            ExtendedData = extendedData != null ? new Dictionary<string, object>(extendedData) : []
        };
    }

    /// <summary>
    /// Creates an addon line item for an order edit operation.
    /// </summary>
    public static LineItem CreateAddonForOrderEdit(
        Guid orderId,
        string parentSku,
        Guid? parentLineItemId,
        string name,
        string sku,
        decimal priceAdjustment,
        int quantity,
        bool isTaxable,
        decimal taxRate,
        Dictionary<string, object>? extendedData = null,
        Guid? taxGroupId = null)
    {
        var clampedParentSku = parentSku.Length <= 200 ? parentSku : parentSku[..200];
        var clampedSku = sku.Length <= 200 ? sku : sku[..200];

        return new LineItem
        {
            Id = GuidExtensions.NewSequentialGuid,
            OrderId = orderId,
            LineItemType = LineItemType.Addon,
            DependantLineItemSku = clampedParentSku,
            Name = name,
            Sku = clampedSku,
            Amount = priceAdjustment,
            Quantity = quantity,
            IsTaxable = isTaxable,
            TaxRate = taxRate,
            TaxGroupId = taxGroupId,
            ExtendedData = BuildAddonExtendedData(extendedData, parentLineItemId)
        };
    }

    /// <summary>
    /// Creates a line item during historical order import.
    /// </summary>
    public LineItem CreateForImport(
        Guid orderId,
        Guid? productId,
        string name,
        string? sku,
        LineItemType lineItemType,
        int quantity,
        decimal amount,
        decimal? amountInStoreCurrency,
        decimal cost,
        decimal? costInStoreCurrency,
        decimal? originalAmount,
        decimal? originalAmountInStoreCurrency,
        bool isTaxable,
        decimal taxRate,
        Guid? taxGroupId,
        DateTime dateCreatedUtc,
        Dictionary<string, object>? extendedData = null)
    {
        return new LineItem
        {
            Id = GuidExtensions.NewSequentialGuid,
            OrderId = orderId,
            ProductId = productId,
            Name = name,
            Sku = sku,
            LineItemType = lineItemType,
            Quantity = quantity,
            Amount = amount,
            AmountInStoreCurrency = amountInStoreCurrency,
            Cost = cost,
            CostInStoreCurrency = costInStoreCurrency,
            OriginalAmount = originalAmount,
            OriginalAmountInStoreCurrency = originalAmountInStoreCurrency,
            IsTaxable = isTaxable,
            TaxRate = taxRate,
            TaxGroupId = taxGroupId,
            DateCreated = dateCreatedUtc,
            DateUpdated = dateCreatedUtc,
            ExtendedData = extendedData != null
                ? new Dictionary<string, object>(extendedData, StringComparer.OrdinalIgnoreCase)
                : []
        };
    }

    private static Dictionary<string, object> BuildAddonExtendedData(
        Dictionary<string, object>? extendedData,
        Guid? parentLineItemId)
    {
        var data = extendedData != null ? new Dictionary<string, object>(extendedData) : [];
        if (parentLineItemId.HasValue)
        {
            data[Constants.ExtendedDataKeys.ParentLineItemId] = parentLineItemId.Value.ToString();
        }

        return data;
    }

    /// <summary>
    /// Safely extracts a decimal value from ExtendedData, handling JSON deserialization edge cases.
    /// </summary>
    private static decimal GetDecimalFromExtendedData(Dictionary<string, object> extendedData, string key)
    {
        if (!extendedData.TryGetValue(key, out var value))
            return 0m;
        try { return Convert.ToDecimal(value.UnwrapJsonElement(), CultureInfo.InvariantCulture); }
        catch { return 0m; }
    }
}

