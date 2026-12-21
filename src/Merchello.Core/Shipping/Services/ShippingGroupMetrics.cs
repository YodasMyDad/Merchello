namespace Merchello.Core.Shipping.Services;

/// <summary>
/// Unified shipping-group metrics (weight, net subtotal, tax, and item quantity) used across
/// checkout grouping, fallback shipping options, shipping quoting, and invoice creation.
/// </summary>
internal readonly record struct ShippingGroupMetrics(
    decimal WeightKg,
    decimal NetSubTotal,
    decimal TaxAmount,
    int Quantity);
