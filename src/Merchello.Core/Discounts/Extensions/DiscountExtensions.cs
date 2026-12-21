using Merchello.Core.Accounting.Models;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Shared.Services.Interfaces;

namespace Merchello.Core.Discounts.Extensions;

public static class DiscountExtensions
{
    /// <summary>
    /// Gets the display label for a discount status.
    /// </summary>
    public static string GetStatusLabel(this DiscountStatus status)
    {
        return status switch
        {
            DiscountStatus.Draft => "Draft",
            DiscountStatus.Active => "Active",
            DiscountStatus.Scheduled => "Scheduled",
            DiscountStatus.Expired => "Expired",
            DiscountStatus.Disabled => "Disabled",
            _ => "Unknown"
        };
    }

    /// <summary>
    /// Gets the color/CSS class for a discount status badge.
    /// </summary>
    public static string GetStatusColor(this DiscountStatus status)
    {
        return status switch
        {
            DiscountStatus.Active => "positive",
            DiscountStatus.Scheduled => "warning",
            DiscountStatus.Expired or DiscountStatus.Disabled => "danger",
            _ => "default"
        };
    }

    /// <summary>
    /// Gets the display label for a discount category.
    /// </summary>
    public static string GetCategoryLabel(this DiscountCategory category)
    {
        return category switch
        {
            DiscountCategory.AmountOffProducts => "Products",
            DiscountCategory.AmountOffOrder => "Order",
            DiscountCategory.BuyXGetY => "Buy X Get Y",
            DiscountCategory.FreeShipping => "Free Shipping",
            _ => "Unknown"
        };
    }

    /// <summary>
    /// Gets the formatted display value for a discount (e.g., "10%", "$5.00", "Free").
    /// </summary>
    public static string GetFormattedValue(this DiscountValueType valueType, decimal value, ICurrencyService currencyService, string storeCurrencyCode)
    {
        return valueType switch
        {
            DiscountValueType.Percentage => $"{value}%",
            DiscountValueType.FixedAmount => currencyService.FormatAmount(value, storeCurrencyCode),
            DiscountValueType.Free => "Free",
            _ => value.ToString()
        };
    }

    /// <summary>
    /// Gets the category-aware formatted display value for a discount.
    /// </summary>
    public static string GetFormattedValue(this Discount discount, ICurrencyService currencyService, string storeCurrencyCode)
    {
        if (discount.Category == DiscountCategory.FreeShipping)
        {
            var baseLabel = discount.ValueType switch
            {
                DiscountValueType.Percentage when discount.Value > 0m => $"{discount.Value:0.##}% off shipping",
                DiscountValueType.FixedAmount when discount.Value > 0m => $"{currencyService.FormatAmount(discount.Value, storeCurrencyCode)} off shipping",
                _ => "Free shipping"
            };
            return discount.MaxDiscountAmount.HasValue
                ? $"{baseLabel} (up to {currencyService.FormatAmount(discount.MaxDiscountAmount.Value, storeCurrencyCode)})"
                : baseLabel;
        }

        if (discount.Category == DiscountCategory.BuyXGetY && discount.BuyXGetYConfig != null)
        {
            var cfg = discount.BuyXGetYConfig;
            var buyPart = cfg.BuyTriggerType == BuyXTriggerType.MinimumPurchaseAmount
                ? $"Spend {currencyService.FormatAmount(cfg.BuyTriggerValue, storeCurrencyCode)}"
                : $"Buy {cfg.BuyTriggerValue:0.##}";
            var getPart = cfg.GetValueType switch
            {
                DiscountValueType.Free => $"get {cfg.GetQuantity} free",
                DiscountValueType.Percentage => $"get {cfg.GetQuantity} at {cfg.GetValue:0.##}% off",
                DiscountValueType.FixedAmount => $"get {cfg.GetQuantity} with {currencyService.FormatAmount(cfg.GetValue, storeCurrencyCode)} off",
                _ => $"get {cfg.GetQuantity}"
            };
            var bogoLabel = $"{buyPart}, {getPart}";
            return discount.MaxDiscountAmount.HasValue
                ? $"{bogoLabel} (max {currencyService.FormatAmount(discount.MaxDiscountAmount.Value, storeCurrencyCode)})"
                : bogoLabel;
        }

        var formatted = discount.ValueType.GetFormattedValue(discount.Value, currencyService, storeCurrencyCode);
        return discount.MaxDiscountAmount.HasValue
            ? $"{formatted} (max {currencyService.FormatAmount(discount.MaxDiscountAmount.Value, storeCurrencyCode)})"
            : formatted;
    }
}
