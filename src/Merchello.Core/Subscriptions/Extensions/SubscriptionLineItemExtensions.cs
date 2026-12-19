using System.Globalization;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Subscriptions.Models;

namespace Merchello.Core.Subscriptions.Extensions;

/// <summary>
/// Helpers for reading and writing Subscribe &amp; Save selling plan and $0 trial metadata on <see cref="LineItem"/>.
/// </summary>
public static class SubscriptionLineItemExtensions
{
    public static bool IsSubscriptionLine(this LineItem lineItem)
    {
        if (!lineItem.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.IsSubscription, out var raw))
        {
            return false;
        }

        var unwrapped = raw.UnwrapJsonElement();
        return unwrapped is true ||
               (unwrapped is string s && bool.TryParse(s, out var parsed) && parsed);
    }

    public static Guid? GetSellingPlanId(this LineItem lineItem)
    {
        if (!lineItem.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.SubscriptionSellingPlanId, out var raw))
        {
            return null;
        }

        var str = raw.UnwrapJsonElement()?.ToString();
        return Guid.TryParse(str, out var id) && id != Guid.Empty ? id : null;
    }

    public static string? GetSellingPlanName(this LineItem lineItem)
    {
        if (!lineItem.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.SubscriptionSellingPlanName, out var raw))
        {
            return null;
        }

        var name = raw.UnwrapJsonElement()?.ToString();
        return string.IsNullOrWhiteSpace(name) ? null : name.Trim();
    }

    public static (SellingPlanDiscountType DiscountType, decimal DiscountValue) GetSellingPlanDiscount(this LineItem lineItem)
    {
        var discountType = SellingPlanDiscountType.None;
        if (lineItem.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.SubscriptionSellingPlanDiscountType, out var rawType))
        {
            var typeStr = rawType.UnwrapJsonElement()?.ToString();
            if (!string.IsNullOrWhiteSpace(typeStr) &&
                Enum.TryParse<SellingPlanDiscountType>(typeStr, ignoreCase: true, out var parsedType))
            {
                discountType = parsedType;
            }
        }

        var discountValue = 0m;
        if (lineItem.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.SubscriptionSellingPlanDiscountValue, out var rawVal))
        {
            var unwrapped = rawVal.UnwrapJsonElement();
            if (unwrapped is decimal d)
            {
                discountValue = d;
            }
            else if (unwrapped != null &&
                     decimal.TryParse(Convert.ToString(unwrapped, CultureInfo.InvariantCulture), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
            {
                discountValue = parsed;
            }
        }

        return (discountType, Math.Max(0m, discountValue));
    }

    public static int GetSubscriptionTrialDays(this LineItem lineItem)
    {
        if (!lineItem.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.SubscriptionTrialDays, out var raw))
        {
            return 0;
        }

        var unwrapped = raw.UnwrapJsonElement();
        if (unwrapped is int i)
        {
            return Math.Max(0, i);
        }

        return unwrapped != null &&
               int.TryParse(Convert.ToString(unwrapped, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Max(0, parsed)
            : 0;
    }

    public static bool IsZeroUpfrontTrialLine(this LineItem lineItem)
    {
        if (!lineItem.IsSubscriptionLine() || lineItem.GetSubscriptionTrialDays() <= 0)
        {
            return false;
        }

        if (!lineItem.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.SubscriptionIsZeroUpfrontTrial, out var raw))
        {
            return false;
        }

        var unwrapped = raw.UnwrapJsonElement();
        return unwrapped is true ||
               (unwrapped is string s && bool.TryParse(s, out var parsed) && parsed);
    }

    public static decimal? GetSubscriptionRecurringUnitAmount(this LineItem lineItem) =>
        TryReadDecimal(lineItem, Constants.ExtendedDataKeys.SubscriptionRecurringUnitAmount);

    public static decimal? GetSubscriptionRecurringPresentmentUnitAmount(this LineItem lineItem) =>
        TryReadDecimal(lineItem, Constants.ExtendedDataKeys.SubscriptionRecurringPresentmentUnitAmount);

    /// <summary>
    /// Deterministic merge key so one-time items and different Subscribe &amp; Save plans never merge into one basket line.
    /// </summary>
    public static string GetSellingPlanMergeKey(this LineItem lineItem)
    {
        if (!lineItem.IsSubscriptionLine())
        {
            return "one-time";
        }

        var sellingPlanId = lineItem.GetSellingPlanId();
        return sellingPlanId.HasValue
            ? $"sub:plan:{sellingPlanId.Value:D}"
            : "sub:legacy";
    }

    public static void ApplyResolvedSellingPlanMetadata(this LineItem lineItem, ResolvedProductSellingPlan resolved)
    {
        if (!resolved.IsSubscription)
        {
            ClearSubscriptionMetadata(lineItem);
            return;
        }

        lineItem.ExtendedData[Constants.ExtendedDataKeys.IsSubscription] = true;
        lineItem.ExtendedData[Constants.ExtendedDataKeys.SubscriptionBillingInterval] =
            (resolved.BillingInterval ?? BillingInterval.Monthly).ToString();
        lineItem.ExtendedData[Constants.ExtendedDataKeys.SubscriptionBillingIntervalCount] = Math.Max(1, resolved.BillingIntervalCount);
        lineItem.ExtendedData[Constants.ExtendedDataKeys.SubscriptionTrialDays] = Math.Max(0, resolved.TrialDays);

        if (resolved.SellingPlanId.HasValue && resolved.SellingPlanId.Value != Guid.Empty)
        {
            lineItem.ExtendedData[Constants.ExtendedDataKeys.SubscriptionSellingPlanId] = resolved.SellingPlanId.Value.ToString();
        }
        else
        {
            lineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionSellingPlanId);
        }

        if (!string.IsNullOrWhiteSpace(resolved.SellingPlanName))
        {
            lineItem.ExtendedData[Constants.ExtendedDataKeys.SubscriptionSellingPlanName] = resolved.SellingPlanName.Trim();
        }
        else
        {
            lineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionSellingPlanName);
        }

        if (resolved.PricingAdjustmentType != SellingPlanDiscountType.None)
        {
            lineItem.ExtendedData[Constants.ExtendedDataKeys.SubscriptionSellingPlanDiscountType] = resolved.PricingAdjustmentType.ToString();
            lineItem.ExtendedData[Constants.ExtendedDataKeys.SubscriptionSellingPlanDiscountValue] = resolved.PricingAdjustmentValue;
        }
        else
        {
            lineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionSellingPlanDiscountType);
            lineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionSellingPlanDiscountValue);
        }

        if (resolved.IsZeroUpfrontTrial && resolved.TrialDays > 0)
        {
            lineItem.ExtendedData[Constants.ExtendedDataKeys.SubscriptionIsZeroUpfrontTrial] = true;
        }
        else
        {
            lineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionIsZeroUpfrontTrial);
        }

        SetOrRemoveOptionalString(lineItem, Constants.ExtendedDataKeys.SubscriptionStripePriceId, resolved.StripePriceId);
        SetOrRemoveOptionalString(lineItem, Constants.ExtendedDataKeys.SubscriptionPayPalPlanId, resolved.PayPalPlanId);
        SetOrRemoveOptionalString(lineItem, Constants.ExtendedDataKeys.SubscriptionBraintreePlanId, resolved.BraintreePlanId);
    }

    public static void ClearSubscriptionMetadata(this LineItem lineItem)
    {
        lineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.IsSubscription);
        lineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionBillingInterval);
        lineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionBillingIntervalCount);
        lineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionTrialDays);
        lineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionSellingPlanId);
        lineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionSellingPlanName);
        lineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionSellingPlanDiscountType);
        lineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionSellingPlanDiscountValue);
        lineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionRecurringUnitAmount);
        lineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionRecurringPresentmentUnitAmount);
        lineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionIsZeroUpfrontTrial);
        lineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionStripePriceId);
        lineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionPayPalPlanId);
        lineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionBraintreePlanId);
    }

    private static decimal? TryReadDecimal(LineItem lineItem, string key)
    {
        if (!lineItem.ExtendedData.TryGetValue(key, out var raw))
        {
            return null;
        }

        var unwrapped = raw.UnwrapJsonElement();
        if (unwrapped is decimal d)
        {
            return d;
        }

        return unwrapped != null &&
               decimal.TryParse(Convert.ToString(unwrapped, CultureInfo.InvariantCulture), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static void SetOrRemoveOptionalString(LineItem lineItem, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            lineItem.ExtendedData[key] = value.Trim();
        }
        else
        {
            lineItem.ExtendedData.Remove(key);
        }
    }
}
