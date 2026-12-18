using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Warehouses.Models;

namespace Merchello.Core.Shipping.Models;

public class ShippingOptionInfo
{
    /// <summary>
    /// The ShippingOption ID for flat-rate options. Guid.Empty for dynamic providers.
    /// </summary>
    public Guid ShippingOptionId { get; set; }

    /// <summary>
    /// Display name (e.g., "Standard Shipping", "FedEx Ground").
    /// </summary>
    public string Name { get; set; } = string.Empty;

    public int DaysFrom { get; set; }
    public int DaysTo { get; set; }
    public bool IsNextDay { get; set; }

    /// <summary>
    /// Shipping cost in basket currency (NET, before tax-inclusive display adjustments).
    /// </summary>
    public decimal Cost { get; set; }

    /// <summary>
    /// The provider key (e.g., "flat-rate", "fedex", "ups").
    /// </summary>
    public string ProviderKey { get; set; } = "flat-rate";

    /// <summary>
    /// The carrier service code for dynamic providers (e.g., "FEDEX_GROUND", "03").
    /// Null for flat-rate options.
    /// </summary>
    public string? ServiceCode { get; set; }

    /// <summary>
    /// The carrier service display name for dynamic providers.
    /// Used for display when no ShippingOption record exists.
    /// </summary>
    public string? ServiceName { get; set; }

    /// <summary>
    /// Estimated delivery date from carrier API (for dynamic providers).
    /// </summary>
    public DateTime? EstimatedDeliveryDate { get; set; }

    /// <summary>
    /// True if this rate is from cache due to carrier API failure.
    /// </summary>
    public bool IsFallbackRate { get; set; }

    /// <summary>
    /// Reason for using fallback rate (e.g., "carrier_api_unavailable", "rate_limit_exceeded").
    /// </summary>
    public string? FallbackReason { get; set; }

    /// <summary>
    /// Whether this shipping option allows customers to select a specific delivery date.
    /// </summary>
    public bool AllowsDeliveryDateSelection { get; set; }

    /// <summary>
    /// Minimum days from order date for delivery (null = no minimum).
    /// </summary>
    public int? MinDeliveryDays { get; set; }

    /// <summary>
    /// Maximum days from order date for delivery (null = no maximum).
    /// </summary>
    public int? MaxDeliveryDays { get; set; }

    /// <summary>
    /// Comma-separated list of allowed days of week (0=Sunday, 6=Saturday).
    /// Null = all days allowed.
    /// </summary>
    public string? AllowedDaysOfWeek { get; set; }

    /// <summary>
    /// Whether the selected delivery date is guaranteed or best effort.
    /// </summary>
    public bool IsDeliveryDateGuaranteed { get; set; }

    /// <summary>
    /// Daily UTC cut-off time after which next-day / earliest delivery shifts forward by one day.
    /// </summary>
    public TimeSpan? NextDayCutOffTime { get; set; }

    /// <summary>
    /// Server-computed earliest selectable delivery date (UTC date, honoring NextDayCutOffTime).
    /// </summary>
    public DateTime? MinDeliveryDate { get; set; }

    /// <summary>
    /// Server-computed latest selectable delivery date (UTC date).
    /// </summary>
    public DateTime? MaxDeliveryDate { get; set; }

    /// <summary>
    /// True when the shipping provider's returned rates already include tax.
    /// </summary>
    public bool RatesIncludeTax { get; set; }

    /// <summary>
    /// True when this option represents Click &amp; Collect local pickup from a warehouse/store location.
    /// </summary>
    public bool IsLocalPickup { get; set; }

    /// <summary>
    /// Warehouse ID for local pickup options.
    /// </summary>
    public Guid? PickupWarehouseId { get; set; }

    /// <summary>
    /// Formatted pickup location street/city/postal summary for checkout display.
    /// </summary>
    public string? PickupAddressSummary { get; set; }

    /// <summary>
    /// Customer-facing pickup instructions configured on the pickup warehouse.
    /// </summary>
    public string? PickupInstructions { get; set; }

    /// <summary>
    /// Estimated ready time label configured on the pickup warehouse (e.g., "Usually ready in 2 hours").
    /// </summary>
    public string? ExpectedReadyTimeLabel { get; set; }

    /// <summary>
    /// Weekly operating hours for the pickup location, if configured.
    /// </summary>
    public List<WarehousePickupHoursEntry>? PickupOperatingHours { get; set; }

    /// <summary>
    /// Whether this option/location can currently fulfill all items in the basket.
    /// </summary>
    public bool IsAvailable { get; set; } = true;

    /// <summary>
    /// Shopper-facing reason when <see cref="IsAvailable"/> is false (e.g., out of stock at this location).
    /// </summary>
    public string? UnavailableReason { get; set; }

    /// <summary>
    /// True when this pickup location can fulfill the basket only by using backorder capacity
    /// (zero immediate shelf stock for one or more items).
    /// </summary>
    public bool HasBackorderedItems { get; set; }

    /// <summary>
    /// Unified selection identifier using prefixed format:
    /// - "pickup:{warehouseId}" for Click &amp; Collect local pickup
    /// - "so:{guid}" for flat-rate ShippingOption
    /// - "dyn:{provider}:{serviceCode}" for dynamic providers
    /// </summary>
    public string SelectionKey => IsLocalPickup && PickupWarehouseId.HasValue
        ? SelectionKeyExtensions.ForLocalPickup(PickupWarehouseId.Value)
        : ShippingOptionId != Guid.Empty
            ? SelectionKeyExtensions.ForShippingOption(ShippingOptionId)
            : !string.IsNullOrEmpty(ServiceCode)
                ? SelectionKeyExtensions.ForDynamicProvider(ProviderKey, ServiceCode)
                : SelectionKeyExtensions.ForDynamicProvider(ProviderKey, Name);

    public string DeliveryTimeDescription => IsLocalPickup
        ? (ExpectedReadyTimeLabel ?? string.Empty)
        : FormatDeliveryTime(DaysFrom, DaysTo, IsNextDay);

    /// <summary>
    /// Formats delivery time for display. Shared by checkout, product pages, and backoffice.
    /// </summary>
    public static string FormatDeliveryTime(int daysFrom, int daysTo, bool isNextDay)
    {
        if (isNextDay) return "Next Day Delivery";
        if (daysFrom <= 0 && daysTo <= 0) return string.Empty;
        return daysFrom == daysTo ? $"{daysFrom} days" : $"{daysFrom}-{daysTo} days";
    }

    /// <summary>
    /// Computes authoritative UTC delivery date bounds, honoring <see cref="NextDayCutOffTime"/>.
    /// </summary>
    public static (DateTime MinDateUtc, DateTime? MaxDateUtc) ComputeDeliveryDateBoundsUtc(
        ShippingOptionInfo option,
        DateTime utcNow)
    {
        var utc = utcNow.Kind == DateTimeKind.Utc ? utcNow : utcNow.ToUniversalTime();
        var effectiveMinDays = Math.Max(0, option.MinDeliveryDays ?? (option.IsNextDay ? 1 : 0));
        var cutoffShift = option.NextDayCutOffTime.HasValue &&
            utc.TimeOfDay >= option.NextDayCutOffTime.Value &&
            (option.IsNextDay || effectiveMinDays <= 1)
            ? 1
            : 0;
        effectiveMinDays += cutoffShift;

        var minDate = utc.Date.AddDays(effectiveMinDays);
        DateTime? maxDate = null;
        if (option.MaxDeliveryDays.HasValue)
        {
            var effectiveMaxDays = option.MaxDeliveryDays.Value + cutoffShift;
            if (effectiveMaxDays >= effectiveMinDays)
            {
                maxDate = utc.Date.AddDays(effectiveMaxDays);
            }
        }
        return (minDate, maxDate);
    }

    /// <summary>
    /// Validates a requested delivery date against this shipping option's constraints using UTC time.
    /// Returns null when valid, or a shopper-facing error message when invalid.
    /// </summary>
    public static string? ValidateDeliveryDate(
        ShippingOptionInfo option,
        DateTime requestedDate,
        DateTime utcNow)
    {
        if (!option.AllowsDeliveryDateSelection)
        {
            return "Selected shipping option does not support delivery date selection.";
        }

        var date = requestedDate.Date;
        var (minDate, maxDate) = ComputeDeliveryDateBoundsUtc(option, utcNow);
        if (date < minDate)
        {
            return $"Please choose a delivery date on or after {minDate:yyyy-MM-dd}.";
        }

        if (maxDate.HasValue && date > maxDate.Value)
        {
            return $"Please choose a delivery date on or before {maxDate.Value:yyyy-MM-dd}.";
        }

        if (!string.IsNullOrWhiteSpace(option.AllowedDaysOfWeek))
        {
            var allowedDays = option.AllowedDaysOfWeek
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(p => int.TryParse(p, out var d) ? d : -1)
                .Where(d => d is >= 0 and <= 6)
                .ToHashSet();

            if (allowedDays.Count > 0 && !allowedDays.Contains((int)date.DayOfWeek))
            {
                return "Delivery is not available on the selected day of the week.";
            }
        }

        return null;
    }
}

