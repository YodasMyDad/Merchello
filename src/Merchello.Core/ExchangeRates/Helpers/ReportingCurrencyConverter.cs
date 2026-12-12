using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.ExchangeRates.Helpers;

/// <summary>
/// Single source of truth for converting amounts into one reporting currency (All-Stores dashboards,
/// multi-currency statements, subscription MRR). A missing or non-positive exchange rate is never treated
/// as 1:1 across different currencies: the conversion returns <c>null</c> so the caller excludes the amount
/// from the converted total, records it via <see cref="RecordSkipped"/>, and surfaces one warning per
/// currency pair via <see cref="LogSkipped"/>.
/// </summary>
internal sealed class ReportingCurrencyConverter
{
    private readonly ICurrencyService _currencyService;
    private readonly Dictionary<string, decimal> _rates;
    private readonly Dictionary<(string Source, string Target), (int Count, decimal Amount)> _skipped = [];

    private ReportingCurrencyConverter(
        string reportingCurrencyCode,
        Dictionary<string, decimal> rates,
        ICurrencyService currencyService)
    {
        ReportingCurrencyCode = reportingCurrencyCode;
        _rates = rates;
        _currencyService = currencyService;
    }

    public string ReportingCurrencyCode { get; }

    /// <summary>
    /// Resolves the source-to-reporting rate once per distinct source currency. Only positive rates are kept.
    /// </summary>
    public static async Task<ReportingCurrencyConverter> CreateAsync(
        IExchangeRateCache? exchangeRateCache,
        ICurrencyService currencyService,
        IEnumerable<string?> sourceCurrencies,
        string reportingCurrencyCode,
        CancellationToken cancellationToken)
    {
        var rates = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        if (exchangeRateCache != null && !string.IsNullOrWhiteSpace(reportingCurrencyCode))
        {
            foreach (var rawCurrency in sourceCurrencies)
            {
                if (string.IsNullOrWhiteSpace(rawCurrency))
                {
                    continue;
                }

                var currency = rawCurrency.Trim().ToUpperInvariant();
                if (string.Equals(currency, reportingCurrencyCode, StringComparison.OrdinalIgnoreCase) ||
                    rates.ContainsKey(currency))
                {
                    continue;
                }

                var rate = await exchangeRateCache.GetRateAsync(currency, reportingCurrencyCode, cancellationToken);
                if (rate is > 0m)
                {
                    rates[currency] = rate.Value;
                }
            }
        }

        return new ReportingCurrencyConverter(reportingCurrencyCode, rates, currencyService);
    }

    /// <summary>
    /// Returns the multiplier from <paramref name="sourceCurrency"/> to the reporting currency:
    /// <c>1</c> for the reporting currency itself (or a blank code), the resolved rate when available,
    /// otherwise <c>null</c> (rate unavailable; never assume 1:1).
    /// </summary>
    public decimal? GetRate(string? sourceCurrency)
    {
        if (string.IsNullOrWhiteSpace(sourceCurrency) ||
            string.Equals(sourceCurrency.Trim(), ReportingCurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            return 1m;
        }

        return _rates.TryGetValue(sourceCurrency.Trim(), out var rate) && rate > 0m ? rate : null;
    }

    /// <summary>
    /// Converts <paramref name="amount"/> into the reporting currency, or returns <c>null</c> when the
    /// source currency differs from the reporting currency and no positive rate is available.
    /// </summary>
    public decimal? Convert(decimal amount, string? sourceCurrency)
    {
        if (amount == 0m)
        {
            return amount;
        }

        var rate = GetRate(sourceCurrency);
        if (!rate.HasValue)
        {
            return null;
        }

        return rate.Value == 1m ? amount : _currencyService.Round(amount * rate.Value, ReportingCurrencyCode);
    }

    /// <summary>
    /// Tallies an amount (expressed in <paramref name="sourceCurrency"/>) that was excluded from a converted
    /// total because no rate to <paramref name="targetCurrency"/> was available.
    /// </summary>
    public void RecordSkipped(string? sourceCurrency, string? targetCurrency, decimal amount)
    {
        var key = (NormalizeCode(sourceCurrency), NormalizeCode(targetCurrency));
        _skipped.TryGetValue(key, out var tally);
        _skipped[key] = (tally.Count + 1, tally.Amount + amount);
    }

    /// <summary>
    /// Emits one warning per currency pair for everything recorded via <see cref="RecordSkipped"/>, then
    /// clears the tally.
    /// </summary>
    public void LogSkipped(ILogger? logger, string reportName)
    {
        if (_skipped.Count == 0)
        {
            return;
        }

        if (logger != null)
        {
            foreach (var ((source, target), (count, amount)) in _skipped)
            {
                logger.LogWarning(
                    "{ReportName}: no exchange rate available from {SourceCurrency} to {TargetCurrency}; excluded {SkippedCount} amount(s) totalling {SkippedAmount} (source currency) from the converted total instead of assuming 1:1.",
                    reportName,
                    source,
                    target,
                    count,
                    amount);
            }
        }

        _skipped.Clear();
    }

    private static string NormalizeCode(string? currencyCode) =>
        string.IsNullOrWhiteSpace(currencyCode) ? "?" : currencyCode.Trim().ToUpperInvariant();
}
