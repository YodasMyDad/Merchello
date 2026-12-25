using Merchello.Core.Tax.Models;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;

namespace Merchello.Tests.DraftOrders;

/// <summary>
/// A tax provider as Avalara: it rounds the tax of every authority by itself, so a line can differ a cent from its rate
/// times its price. It remembers what it was asked and what was reported to it.
/// </summary>
internal sealed class JurisdictionTaxProvider : TaxProviderBase, ITaxTransactionLifecycleProvider
{
    public decimal[] Rates { get; set; } = [20m];
    public int Digits { get; set; } = 2;
    public bool IsDown { get; set; }

    /// <summary>What others do while this provider works.</summary>
    public Func<Task>? OnAsk { get; set; }

    public List<(TaxCalculationRequest Request, TaxCalculationResult Result)> Calls { get; } = [];
    public List<TaxTransactionCommitRequest> Commits { get; } = [];
    public List<TaxTransactionVoidRequest> Voids { get; } = [];

    public override TaxProviderMetadata Metadata => new("jurisdictions", "Jurisdictions", "icon-cloud", "Test", true, false);

    public override async Task<TaxCalculationResult> CalculateOrderTaxAsync(TaxCalculationRequest request, CancellationToken cancellationToken = default)
    {
        if (OnAsk != null)
        {
            await OnAsk();
        }

        if (IsDown)
        {
            return TaxCalculationResult.Failed("down");
        }

        // As Avalara: with "taxIncluded" the tax is taken out of the amount, and every authority rounds by itself
        decimal Tax(decimal amount, bool isIncluded)
        {
            var net = isIncluded ? amount / (1m + (Rates.Sum() / 100m)) : amount;
            return request.IsTaxExempt ? 0m : Rates.Sum(x => Math.Round(net * x / 100m, Digits, MidpointRounding.AwayFromZero));
        }

        var lines = request.LineItems.Select(x => new LineTaxResult
        {
            LineItemId = x.LineItemId, Sku = x.Sku, IsTaxable = x.IsTaxable, TaxRate = x.IsTaxable && !request.IsTaxExempt ? Rates.Sum() : 0m,
            TaxAmount = x.IsTaxable ? Tax(x.Amount * x.Quantity, x.PricesIncludeTax ?? request.PricesIncludeTax) : 0m
        }).ToList();
        var shipping = Tax(request.ShippingAmount, request.ShippingPricesIncludeTax);
        var result = TaxCalculationResult.Successful(lines.Sum(x => x.TaxAmount) + shipping, lines, shipping, transactionId: $"tx-{request.ReferenceNumber ?? "estimate"}");
        Calls.Add((request, result));
        return result;
    }

    public Task<TaxTransactionLifecycleResult> CommitTransactionAsync(TaxTransactionCommitRequest request, CancellationToken cancellationToken = default)
    {
        Commits.Add(request);
        return Task.FromResult(TaxTransactionLifecycleResult.Succeeded(request.TransactionId));
    }

    public Task<TaxTransactionLifecycleResult> VoidTransactionAsync(TaxTransactionVoidRequest request, CancellationToken cancellationToken = default)
    {
        Voids.Add(request);
        return Task.FromResult(TaxTransactionLifecycleResult.Succeeded(request.TransactionId));
    }

    public Task<TaxTransactionLifecycleResult> RefundTransactionAsync(TaxTransactionRefundRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult(TaxTransactionLifecycleResult.Succeeded(request.RefundReference));
}
