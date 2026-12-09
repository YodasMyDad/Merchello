using System.Collections.Concurrent;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// Implementation of payment idempotency service combining database-backed durable deduplication
/// with process-local in-flight markers.
/// Durable deduplication uses the unique <c>Payment.IdempotencyKey</c> database index across restarts
/// and web nodes; in-flight markers (<see cref="_processingMarkers"/>) are process-local and guard
/// concurrent duplicate requests on the same node before the <see cref="Payment"/> row is persisted.
/// </summary>
public class PaymentIdempotencyService(
    IEFCoreScopeProvider<MerchelloDbContext> scopeProvider,
    ILogger<PaymentIdempotencyService> logger) : IPaymentIdempotencyService
{
    /// <summary>
    /// Duration to hold the processing marker (5 minutes max).
    /// </summary>
    private static readonly TimeSpan ProcessingMarkerTtl = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Minimum interval between periodic scans to clean up expired processing markers.
    /// </summary>
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// UTC ticks of the last expired-marker cleanup scan.
    /// </summary>
    private static long _lastCleanupTicks;

    /// <summary>
    /// Concurrent dictionary for processing markers - provides true atomic TryAdd.
    /// Used to prevent concurrent duplicate processing while payment is in-flight
    /// (before the Payment record is created).
    /// </summary>
    private static readonly ConcurrentDictionary<string, DateTime> _processingMarkers = new();

    /// <inheritdoc />
    /// <remarks>
    /// Queries the Payment table by IdempotencyKey and converts to PaymentResult.
    /// This provides reliable, distributed deduplication that survives restarts.
    /// </remarks>
    public async Task<PaymentResult?> GetCachedPaymentResultAsync(string idempotencyKey, CancellationToken ct = default)
    {
        var payment = await GetPaymentByIdempotencyAsync(idempotencyKey, ct, PaymentType.Payment);

        if (payment == null)
        {
            return null;
        }

        logger.LogInformation(
            "Returning existing payment for idempotency key {Key}. Success: {Success}",
            idempotencyKey, payment.PaymentSuccess);

        // Convert Payment to PaymentResult
        return new PaymentResult
        {
            Success = payment.PaymentSuccess,
            InvoiceId = payment.InvoiceId,
            TransactionId = payment.TransactionId,
            Amount = payment.Amount,
            Status = payment.PaymentSuccess ? PaymentResultStatus.Completed : PaymentResultStatus.Failed,
            SettlementCurrency = payment.SettlementCurrencyCode,
            SettlementExchangeRate = payment.SettlementExchangeRate,
            SettlementAmount = payment.SettlementAmount,
            RiskScore = payment.RiskScore,
            RiskScoreSource = payment.RiskScoreSource
        };
    }

    /// <inheritdoc />
    /// <remarks>
    /// The Payment record with IdempotencyKey is the permanent "cached" record.
    /// This method just clears the in-flight processing marker.
    /// </remarks>
    public void CachePaymentResult(string idempotencyKey, PaymentResult result)
    {
        CacheResult(idempotencyKey, result.Success, "Payment");
    }

    /// <inheritdoc />
    /// <remarks>
    /// Queries the Payment table for refund records by IdempotencyKey.
    /// </remarks>
    public async Task<RefundResult?> GetCachedRefundResultAsync(string idempotencyKey, CancellationToken ct = default)
    {
        var payment = await GetPaymentByIdempotencyAsync(
            idempotencyKey,
            ct,
            PaymentType.Refund,
            PaymentType.PartialRefund);

        if (payment == null)
        {
            return null;
        }

        logger.LogInformation(
            "Returning existing refund for idempotency key {Key}. Success: {Success}",
            idempotencyKey, payment.PaymentSuccess);

        // Convert Payment to RefundResult (refunds have negative amounts, use absolute value)
        return new RefundResult
        {
            Success = payment.PaymentSuccess,
            ParentPaymentId = payment.ParentPaymentId,
            InvoiceId = payment.InvoiceId,
            RefundTransactionId = payment.TransactionId,
            AmountRefunded = Math.Abs(payment.Amount)
        };
    }

    /// <inheritdoc />
    /// <remarks>
    /// The Payment record with IdempotencyKey is the permanent "cached" record.
    /// This method just clears the in-flight processing marker.
    /// </remarks>
    public void CacheRefundResult(string idempotencyKey, RefundResult result)
    {
        CacheResult(idempotencyKey, result.Success, "Refund");
    }

    /// <inheritdoc />
    /// <remarks>
    /// First checks database for existing payment/refund with this idempotency key,
    /// then uses in-memory markers for in-flight request coordination.
    /// </remarks>
    public async Task<bool> TryMarkAsProcessingAsync(string idempotencyKey, CancellationToken ct = default)
    {
        // First check if already permanently processed in database
        using var scope = scopeProvider.CreateScope();
        var exists = await scope.ExecuteWithContextAsync(async db =>
            await db.Payments.AnyAsync(p => p.IdempotencyKey == idempotencyKey, ct));
        scope.Complete();

        if (exists)
        {
            logger.LogInformation(
                "Payment/refund with idempotency key {Key} already exists in database",
                idempotencyKey);
            return false;
        }

        var now = DateTime.UtcNow;
        var expiry = now.Add(ProcessingMarkerTtl);

        // Periodically clean up expired markers without TOCTOU races
        CleanupExpiredMarkers(now);

        // Atomic TryAdd - returns true only if this thread successfully added the marker
        if (_processingMarkers.TryAdd(idempotencyKey, expiry))
        {
            return true;
        }

        // Key exists - check if it's expired
        if (_processingMarkers.TryGetValue(idempotencyKey, out var existingExpiry) && now >= existingExpiry)
        {
            // Marker expired - try to update it
            if (_processingMarkers.TryUpdate(idempotencyKey, expiry, existingExpiry))
            {
                return true;
            }
        }

        logger.LogWarning(
            "Duplicate payment request detected for idempotency key {Key} - request already in-flight",
            idempotencyKey);

        return false;
    }

    /// <inheritdoc />
    public void ClearProcessingMarker(string idempotencyKey)
    {
        _processingMarkers.TryRemove(idempotencyKey, out _);
    }

    private async Task<Payment?> GetPaymentByIdempotencyAsync(
        string idempotencyKey,
        CancellationToken ct,
        params PaymentType[] paymentTypes)
    {
        using var scope = scopeProvider.CreateScope();
        var payment = await scope.ExecuteWithContextAsync(async db => await db.Payments
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.IdempotencyKey == idempotencyKey && paymentTypes.Contains(p.PaymentType), ct));
        scope.Complete();

        return payment;
    }

    private void CacheResult(string idempotencyKey, bool success, string operation)
    {
        // The Payment record is created by the caller (PaymentService).
        // The IdempotencyKey on the Payment record serves as the permanent deduplication marker.
        // Just clear the in-flight processing marker.
        ClearProcessingMarker(idempotencyKey);

        logger.LogDebug(
            "{Operation} with idempotency key {Key} completed. Success: {Success}",
            operation, idempotencyKey, success);
    }

    /// <summary>
    /// Periodically removes expired processing markers using atomic value-checked removal
    /// so active or concurrently refreshed markers are never removed.
    /// </summary>
    private static void CleanupExpiredMarkers(DateTime now)
    {
        var nowTicks = now.Ticks;
        var lastTicks = Interlocked.Read(ref _lastCleanupTicks);
        if (nowTicks - lastTicks < CleanupInterval.Ticks)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _lastCleanupTicks, nowTicks, lastTicks) != lastTicks)
        {
            return;
        }

        foreach (var kvp in _processingMarkers)
        {
            if (now >= kvp.Value)
            {
                _processingMarkers.TryRemove(new KeyValuePair<string, DateTime>(kvp.Key, kvp.Value));
            }
        }
    }
}
