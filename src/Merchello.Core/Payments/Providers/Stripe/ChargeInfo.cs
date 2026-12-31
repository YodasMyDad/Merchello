using global::Stripe;

namespace Merchello.Core.Payments.Providers.Stripe;

/// <summary>
/// Settlement and risk data of a payment, and its current state in Stripe when that could be read.
/// </summary>
internal sealed record ChargeInfo(
    string? SettlementCurrency,
    decimal? SettlementExchangeRate,
    decimal? SettlementAmount,
    decimal? RiskScore,
    string? RiskScoreSource,
    PaymentIntent? PaymentIntent = null);
