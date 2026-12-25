using System.Globalization;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Payments.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Services;
using Merchello.Core.Tax.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Tax.Services;

/// <summary>
/// Finds payments that were saved while the tax provider was never told, because the site stopped in between. Such an
/// invoice has no mark for <see cref="TaxTransactionRetryJob"/>. Every payment is looked at once: the moment up to which
/// that was done is stored, and starts when this version first runs, so sales from before it are never sent.
/// </summary>
/// <remarks>
/// Payments have no index on their date, invoices do. So the frequent check starts from the few newest invoices, which most
/// payments are for, and a daily one reads the payments of all invoices that can still be paid.
/// </remarks>
internal sealed class MissedTaxPaymentCheck(
    MissedTaxPaymentCheck.InvoiceRange range,
    IServiceScopeFactory serviceScopeFactory,
    ILogger logger)
{
    internal static readonly InvoiceRange NewInvoices =
        new("Merchello.Tax.PaymentsCheckedUntilUtc", TimeSpan.FromDays(2), TimeSpan.FromHours(1));

    internal static readonly InvoiceRange AllInvoices =
        new("Merchello.Tax.AllPaymentsCheckedUntilUtc", TimeSpan.FromDays(180), TimeSpan.FromDays(1));

    /// <summary>How many sales are sent in a run.</summary>
    internal const int MaxAskedPerRun = 50;

    /// <summary>For most payments nothing turns out to be due, such as deposits. Finding that out takes time too.</summary>
    internal const int MaxHandledPerRun = 500;

    private const int BatchSize = 200;

    /// <summary>The server that took the payment gets this long to tell the provider itself.</summary>
    private static readonly TimeSpan HandlingTime = TimeSpan.FromMinutes(15);

    /// <summary>For a site that was off, or ran another version for a while.</summary>
    private static readonly TimeSpan MaxLookBack = TimeSpan.FromDays(180);

    /// <summary>Stores the first moment to look at, unless there is one.</summary>
    public Task StartAsync(DateTime nowUtc, CancellationToken cancellationToken) =>
        UseKeyValuesAsync(
            keyValues =>
            {
                if (Read(keyValues) == null)
                {
                    Write(keyValues, nowUtc);
                }

                return true;
            },
            cancellationToken);

    /// <param name="tellProvider">
    /// Handles a payment as if it was just made, in the scope of the invoice's store. True when the provider was asked.
    /// </param>
    /// <returns>False when the run stopped at a limit. The next one goes on from there, however long ago that is.</returns>
    public async Task<bool> RunAsync(DateTime nowUtc, Func<Payment, Guid?, Task<bool>> tellProvider, CancellationToken cancellationToken)
    {
        if (await UseKeyValuesAsync(Read, cancellationToken) is not { } checkedUntil)
        {
            await StartAsync(nowUtc, cancellationToken);
            return true;
        }

        var from = checkedUntil < nowUtc - MaxLookBack ? nowUtc - MaxLookBack : checkedUntil;
        var until = nowUtc - HandlingTime;
        var skip = 0; // Payments at exactly the moment "from" that were looked at
        var handled = 0;
        var asked = 0;
        var lastHandledUtc = DateTime.MinValue;
        while (from < until)
        {
            var batch = await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                () => GetPaymentsAsync(from, until, skip, cancellationToken),
                logger,
                "load payments that the tax provider may have missed",
                cancellationToken);
            foreach (var (payment, storeId, extendedData) in batch)
            {
                var capturedUtc = payment.DateCapturedUtc!.Value;
                if (!IsMissed(extendedData, capturedUtc))
                {
                    continue;
                }

                cancellationToken.ThrowIfCancellationRequested();

                // Only a moment is stored, so payments of the same moment are handled in one run
                if ((asked >= MaxAskedPerRun || handled >= MaxHandledPerRun) && capturedUtc > lastHandledUtc)
                {
                    await SaveAsync(capturedUtc);
                    return false;
                }

                handled++;
                lastHandledUtc = capturedUtc;
                if (await tellProvider(payment, storeId))
                {
                    asked++;
                }
            }

            if (batch.Count < BatchSize)
            {
                break;
            }

            var last = batch[^1].Payment.DateCapturedUtc!.Value;
            skip = last == from ? skip + BatchSize : batch.Count(p => p.Payment.DateCapturedUtc == last);
            from = last;
            await SaveAsync(from);
        }

        if (from < until)
        {
            await SaveAsync(until);
        }

        return true;

        Task SaveAsync(DateTime value) => UseKeyValuesAsync(
            keyValues =>
            {
                Write(keyValues, value);
                return true;
            },
            CancellationToken.None);
    }

    /// <summary>
    /// False when the provider was told, when it does not record sales, or when a retry is set.
    /// </summary>
    private static bool IsMissed(IReadOnlyDictionary<string, object> data, DateTime capturedUtc)
    {
        var alias = GetText(data, Constants.ExtendedDataKeys.TaxProviderAlias);
        return !string.IsNullOrWhiteSpace(alias) &&
               !string.Equals(alias, "manual", StringComparison.OrdinalIgnoreCase) &&
               !data.ContainsKey(TaxLifecycleExtendedDataKeys.NotRecordedByProvider) &&
               !data.ContainsKey(TaxLifecycleExtendedDataKeys.FiledByGateway) &&
               !data.ContainsKey(Constants.ExtendedDataKeys.TaxProviderVoidedAtUtc) &&
               !TaxTransactionRetrySchedule.IsPending(data) &&
               TaxProviderLedger.GetOpenRequest(data) == null &&
               !(ParseUtc(GetText(data, Constants.ExtendedDataKeys.TaxProviderCommittedAtUtc)) >= capturedUtc);
    }

    [CrossStoreQuery("One job looks at the payments of all stores, and handles each inside the scope of its own store.")]
    private async Task<List<CapturedPayment>> GetPaymentsAsync(
        DateTime from,
        DateTime until,
        int skip,
        CancellationToken cancellationToken)
    {
        using var serviceScope = serviceScopeFactory.CreateScope();
        var scopeProvider = serviceScope.ServiceProvider.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>();

        using var scope = scopeProvider.CreateScope();
        var payments = await scope.ExecuteWithContextAsync(async db =>
            await QueryPayments(db, range, from, until, skip).ToListAsync(cancellationToken));
        scope.Complete();
        return payments;
    }

    internal static IQueryable<CapturedPayment> QueryPayments(MerchelloDbContext db, InvoiceRange range, DateTime from, DateTime until, int skip)
    {
        var createdSince = from - range.MaxInvoiceAge;
        return db.Invoices
            .AsNoTracking()
            .TagWith(range.CheckedUntilKey) // SQL Server then keeps a plan for each range
            .Where(i => !i.IsDeleted && i.DateCreated >= createdSince && !i.IsCancelled)
            .SelectMany(
                i => i.Payments!.Where(p =>
                    p.PaymentSuccess &&
                    p.PaymentType == PaymentType.Payment &&
                    p.PaymentProviderAlias != Constants.PaymentProviders.Aliases.Imported && // the old shop has reported those
                    p.DateCapturedUtc >= from &&
                    p.DateCapturedUtc < until),
                (i, p) => new { Payment = p, i.StoreId, i.ExtendedData })
            .OrderBy(p => p.Payment.DateCapturedUtc)
            .ThenBy(p => p.Payment.Id)
            .Skip(skip)
            .Take(BatchSize)
            .Select(p => new CapturedPayment(p.Payment, p.StoreId, p.ExtendedData));
    }

    /// <param name="CheckedUntilKey">Where the moment is stored up to which payments were looked at.</param>
    /// <param name="MaxInvoiceAge">How old an invoice can be when it is paid.</param>
    /// <param name="Interval">How often to look.</param>
    internal sealed record InvoiceRange(string CheckedUntilKey, TimeSpan MaxInvoiceAge, TimeSpan Interval);

    internal sealed record CapturedPayment(Payment Payment, Guid? StoreId, Dictionary<string, object> ExtendedData);

    private Task<T> UseKeyValuesAsync<T>(Func<IKeyValueService, T> use, CancellationToken cancellationToken) =>
        HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
            () =>
            {
                using var scope = serviceScopeFactory.CreateScope();
                return Task.FromResult(use(scope.ServiceProvider.GetRequiredService<IKeyValueService>()));
            },
            logger,
            "read or store up to when payments were checked for the tax provider",
            cancellationToken);

    private DateTime? Read(IKeyValueService keyValues) => ParseUtc(keyValues.GetValue(range.CheckedUntilKey));

    private void Write(IKeyValueService keyValues, DateTime value) =>
        keyValues.SetValue(range.CheckedUntilKey, value.ToString("O", CultureInfo.InvariantCulture));

    private static string? GetText(IReadOnlyDictionary<string, object> data, string key) =>
        data.TryGetValue(key, out var raw) ? raw.UnwrapJsonElement()?.ToString() : null;

    private static DateTime? ParseUtc(string? text) =>
        DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var value)
            ? value
            : null;
}
