using Merchello.Core.Tax.Models;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;

namespace Merchello.Tests.Tax.Handlers;

/// <summary>
/// A tax provider that keeps what it is sent, to compare with what the shop keeps.
/// "taxjar": one order per id, created or replaced; returns are records of their own; a known reference succeeds.
/// "stripe": a transaction per calculation, a reference is used once, the same idempotency key repeats the answer, only
/// tax_ ids can be reversed. A full reversal takes back what is left.
/// </summary>
internal sealed class LedgerTaxProvider : TaxProviderBase, ITaxTransactionLifecycleProvider
{
    private readonly Dictionary<string, (decimal Amount, decimal Tax)> _sales = [];
    private readonly Dictionary<string, (string Sale, decimal Amount, decimal Tax)> _returns = [];
    private readonly Dictionary<string, string> _transactionByCalculation = [];
    private readonly HashSet<string> _saleReferences = [];

    public string Kind { get; set; } = "taxjar";
    public List<string> Calls { get; } = [];
    public List<TaxTransactionCommitRequest> Commits { get; } = [];

    /// <summary>What it works out for a sale that was charged without asking it.</summary>
    public decimal? OwnTax { get; set; }
    public decimal Net => _sales.Values.Sum(s => s.Amount) - _returns.Values.Sum(r => r.Amount);
    public decimal NetTax => _sales.Values.Sum(s => s.Tax) - _returns.Values.Sum(r => r.Tax);

    /// <summary>How many requests succeed before one fails.</summary>
    public int? AnswersBeforeFailure { get; set; }
    public bool IsLost { get; set; }
    public Func<Task>? DuringNextCall { get; set; }

    public void Reset()
    {
        _sales.Clear();
        _returns.Clear();
        _transactionByCalculation.Clear();
        _saleReferences.Clear();
        Calls.Clear();
        Commits.Clear();
        (AnswersBeforeFailure, IsLost, DuringNextCall) = (null, false, null);
    }

    public override TaxProviderMetadata Metadata => new(
        Alias: "ledger",
        DisplayName: "Ledger",
        Icon: "icon-calculator",
        Description: "Test provider",
        SupportsRealTimeCalculation: false,
        RequiresApiCredentials: false);

    public override Task<TaxCalculationResult> CalculateOrderTaxAsync(TaxCalculationRequest request, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<TaxTransactionLifecycleResult> CommitTransactionAsync(TaxTransactionCommitRequest request, CancellationToken cancellationToken = default) =>
        AnswerAsync($"commit {request.SubTotal + request.ShippingAmount + request.TotalTax}", () =>
        {
            Commits.Add(request);
            var amount = request.SubTotal + request.ShippingAmount + request.TotalTax;
            var calculationId = request.TransactionId;
            if (calculationId == null && request.IsTaxCollectedWithoutProvider)
            {
                calculationId = Kind == "taxjar" ? request.InvoiceNumber : $"taxcalc_{request.InvoiceNumber}";
            }

            if (Kind == "taxjar")
            {
                _sales[calculationId!] = (amount, request.TotalTax);
                return TaxTransactionLifecycleResult.Succeeded(calculationId, OwnTax);
            }

            if (!calculationId!.StartsWith("taxcalc_", StringComparison.Ordinal))
            {
                return TaxTransactionLifecycleResult.NotApplicable();
            }

            if (_transactionByCalculation.TryGetValue(calculationId, out var known))
            {
                return TaxTransactionLifecycleResult.Succeeded(known);
            }

            var revision = "0";
            request.ExtendedData?.TryGetValue(TaxLifecycleExtendedDataKeys.AmendmentSequence, out revision);
            if (!_saleReferences.Add(revision ?? "0"))
            {
                return TaxTransactionLifecycleResult.Failed("The reference is already in use");
            }

            var id = "tax_" + Guid.NewGuid().ToString("N");
            _transactionByCalculation[calculationId] = id;
            _sales[id] = (amount, request.TotalTax);
            return TaxTransactionLifecycleResult.Succeeded(id, OwnTax);
        });

    public Task<TaxTransactionLifecycleResult> VoidTransactionAsync(TaxTransactionVoidRequest request, CancellationToken cancellationToken = default) =>
        AnswerAsync("void", () =>
        {
            if (Kind == "taxjar")
            {
                _sales.Remove(request.TransactionId);
                return TaxTransactionLifecycleResult.Succeeded(request.TransactionId);
            }

            if (!request.TransactionId.StartsWith("tax_", StringComparison.Ordinal))
            {
                return TaxTransactionLifecycleResult.NotApplicable();
            }

            var returns = _returns.Values.Where(r => r.Sale == request.TransactionId).ToList();
            _sales[request.TransactionId] = (returns.Sum(r => r.Amount), returns.Sum(r => r.Tax));
            return TaxTransactionLifecycleResult.Succeeded("reversal");
        });

    public Task<TaxTransactionLifecycleResult> RefundTransactionAsync(TaxTransactionRefundRequest request, CancellationToken cancellationToken = default) =>
        AnswerAsync($"refund {request.RefundAmount}", () =>
        {
            if (Kind == "stripe" && !request.OriginalTransactionId!.StartsWith("tax_", StringComparison.Ordinal))
            {
                return TaxTransactionLifecycleResult.NotApplicable();
            }

            if (_returns.TryGetValue(request.RefundReference, out var known))
            {
                return Kind == "stripe" && known.Amount != request.RefundAmount
                    ? TaxTransactionLifecycleResult.Failed("The idempotency key was used with other parameters")
                    : TaxTransactionLifecycleResult.Succeeded(request.RefundReference);
            }

            _returns[request.RefundReference] = (request.OriginalTransactionId!, request.RefundAmount, request.RefundTaxAmount);
            return TaxTransactionLifecycleResult.Succeeded(request.RefundReference);
        });

    private async Task<TaxTransactionLifecycleResult> AnswerAsync(string call, Func<TaxTransactionLifecycleResult> record)
    {
        if (DuringNextCall is { } other)
        {
            DuringNextCall = null;
            await other();
        }

        var isFailure = AnswersBeforeFailure == 0;
        AnswersBeforeFailure = isFailure ? null : AnswersBeforeFailure - 1;
        Calls.Add(call + (isFailure ? IsLost ? " (answer lost)" : " (refused)" : ""));
        if (!isFailure)
        {
            return record();
        }

        if (IsLost)
        {
            record();
        }

        return TaxTransactionLifecycleResult.Failed("Timeout");
    }
}
