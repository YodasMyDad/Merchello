using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Discounts.Services.Interfaces;

/// <summary>
/// Service for managing discounts.
/// </summary>
public interface IDiscountService
{
    // =====================================================
    // CRUD Operations
    // =====================================================

    /// <summary>
    /// Queries discounts with filtering and pagination.
    /// </summary>
    Task<PaginatedList<Discount>> QueryAsync(DiscountQueryParameters parameters, CancellationToken ct = default);

    /// <summary>
    /// Gets a discount by ID with all related entities.
    /// </summary>
    Task<Discount?> GetByIdAsync(Guid discountId, CancellationToken ct = default);

    /// <summary>
    /// Gets a discount by code.
    /// </summary>
    Task<Discount?> GetByCodeAsync(string code, CancellationToken ct = default);

    /// <summary>
    /// Gets a discount by code, optionally allowing single-use bulk coupon codes held solely
    /// by an unpaid non-cancelled invoice for <paramref name="excludeBasketId"/> during checkout retries (H25).
    /// </summary>
    Task<Discount?> GetByCodeAsync(string code, Guid? excludeBasketId, CancellationToken ct = default) =>
        GetByCodeAsync(code, ct);

    /// <summary>
    /// Creates a new discount.
    /// </summary>
    Task<CrudResult<Discount>> CreateAsync(CreateDiscountParameters parameters, CancellationToken ct = default);

    /// <summary>
    /// Updates an existing discount.
    /// </summary>
    Task<CrudResult<Discount>> UpdateAsync(Guid discountId, UpdateDiscountParameters parameters, CancellationToken ct = default);

    /// <summary>
    /// Deletes a discount.
    /// </summary>
    Task<CrudResult<bool>> DeleteAsync(Guid discountId, CancellationToken ct = default);

    // =====================================================
    // Bulk Operations
    // =====================================================

    /// <summary>
    /// Gets all active automatic discounts.
    /// </summary>
    Task<List<Discount>> GetActiveAutomaticDiscountsAsync(CancellationToken ct = default);

    /// <summary>
    /// Checks if there are any active code-based discounts available.
    /// Used to conditionally show the discount code input on checkout.
    /// Excludes discounts that have reached their usage limit.
    /// </summary>
    Task<bool> HasActiveCodeDiscountsAsync(CancellationToken ct = default);

    /// <summary>
    /// Gets discounts by IDs with all related entities.
    /// </summary>
    Task<List<Discount>> GetByIdsAsync(List<Guid> discountIds, CancellationToken ct = default);

    // =====================================================
    // Status Management
    // =====================================================

    /// <summary>
    /// Activates a discount (changes status to Active).
    /// </summary>
    Task<CrudResult<Discount>> ActivateAsync(Guid discountId, CancellationToken ct = default);

    /// <summary>
    /// Deactivates a discount (changes status to Disabled).
    /// </summary>
    Task<CrudResult<Discount>> DeactivateAsync(Guid discountId, CancellationToken ct = default);

    /// <summary>
    /// Updates discount statuses based on scheduling.
    /// Called by background job to expire discounts and activate scheduled ones.
    /// </summary>
    Task UpdateExpiredDiscountsAsync(CancellationToken ct = default);

    // =====================================================
    // Code Generation & Validation
    // =====================================================

    /// <summary>
    /// Generates a unique discount code.
    /// </summary>
    [Obsolete("Use GenerateUniqueCodeAsync instead to avoid synchronous blocking on database I/O.")]
    string GenerateUniqueCode(int length = 8);

    /// <summary>
    /// Asynchronously generates a unique discount code without blocking thread-pool threads.
    /// </summary>
    Task<string> GenerateUniqueCodeAsync(int length = 8, CancellationToken ct = default);

    /// <summary>
    /// Checks if a discount code is available.
    /// </summary>
    Task<bool> IsCodeAvailableAsync(string code, Guid? excludeDiscountId = null, CancellationToken ct = default);

    // =====================================================
    // Usage Tracking
    // =====================================================

    /// <summary>
    /// Gets the total usage count for a discount from the DiscountUsage table.
    /// </summary>
    Task<int> GetUsageCountAsync(Guid discountId, CancellationToken ct = default);

    /// <summary>
    /// Gets usage counts for multiple discounts in a single query.
    /// </summary>
    Task<Dictionary<Guid, int>> GetUsageCountsAsync(List<Guid> discountIds, CancellationToken ct = default);

    /// <summary>
    /// Gets the usage count for a specific customer on a discount.
    /// </summary>
    Task<int> GetCustomerUsageCountAsync(Guid discountId, Guid customerId, CancellationToken ct = default);

    /// <summary>
    /// Gets the usage count for a customer/guest email on a discount (case-insensitive, excluding deleted/cancelled invoices).
    /// </summary>
    Task<int> GetCustomerUsageCountByEmailAsync(Guid discountId, string email, CancellationToken ct = default);

    /// <summary>
    /// Gets the total usage count for a discount excluding unpaid invoices created for the specified basket
    /// (prevents payment retries on the same basket from tripping single-use limits).
    /// </summary>
    Task<int> GetUsageCountExcludingUnpaidBasketAsync(Guid discountId, Guid excludeBasketId, CancellationToken ct = default);

    /// <summary>
    /// Gets the usage count for a specific customer on a discount, excluding unpaid invoices for the specified basket.
    /// </summary>
    Task<int> GetCustomerUsageCountExcludingUnpaidBasketAsync(Guid discountId, Guid customerId, Guid excludeBasketId, CancellationToken ct = default);

    /// <summary>
    /// Gets the usage count for a customer/guest email on a discount, excluding unpaid invoices for the specified basket.
    /// </summary>
    Task<int> GetCustomerUsageCountByEmailExcludingUnpaidBasketAsync(Guid discountId, string email, Guid excludeBasketId, CancellationToken ct = default);

    /// <summary>
    /// Atomically records discount usage for an invoice, enforcing usage limits.
    /// Returns true if usage was recorded successfully, false if limit was exceeded.
    /// Uses database constraints to prevent race conditions.
    /// </summary>
    /// <param name="discountId">The discount being used.</param>
    /// <param name="invoiceId">The invoice where the discount is applied.</param>
    /// <param name="customerId">The customer using the discount (optional).</param>
    /// <param name="amount">The discount amount being applied.</param>
    /// <param name="totalUsageLimit">The maximum total uses allowed (null = unlimited).</param>
    /// <param name="perCustomerLimit">The maximum uses per customer (null = unlimited).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>True if usage was recorded; false if limit exceeded or duplicate.</returns>
    Task<bool> TryRecordUsageAsync(
        Guid discountId,
        Guid invoiceId,
        Guid? customerId,
        decimal amount,
        int? totalUsageLimit,
        int? perCustomerLimit,
        CancellationToken ct = default);

    /// <summary>
    /// Removes discount usage record when a discount is removed from an invoice.
    /// </summary>
    Task RemoveUsageAsync(Guid discountId, Guid invoiceId, CancellationToken ct = default);

    // =====================================================
    // Reporting
    // =====================================================

    /// <summary>
    /// Gets performance metrics for a discount.
    /// </summary>
    Task<Dtos.DiscountPerformanceDto?> GetPerformanceAsync(GetDiscountPerformanceParameters parameters, CancellationToken ct = default);

    /// <summary>
    /// Gets aggregated usage summary for multiple discounts.
    /// </summary>
    Task<List<Dtos.DiscountUsageSummaryDto>> GetUsageSummaryAsync(DiscountReportParameters parameters, CancellationToken ct = default);

    // =====================================================
    // Bulk Coupon Code Pools (Default Interface Methods for backwards compatibility)
    // =====================================================

    /// <summary>
    /// Generates a batch of unique coupon codes for a discount bulk-code pool.
    /// </summary>
    Task<CrudResult<List<DiscountCouponCode>>> GenerateBulkCouponCodesAsync(
        GenerateBulkCouponCodesParameters parameters,
        CancellationToken ct = default) =>
        Task.FromResult(new CrudResult<List<DiscountCouponCode>>());

    /// <summary>
    /// Queries bulk coupon codes belonging to a discount.
    /// </summary>
    Task<PaginatedList<DiscountCouponCode>> GetBulkCouponCodesAsync(
        Guid discountId,
        int page = 1,
        int pageSize = 50,
        string? batchName = null,
        bool? redeemedOnly = null,
        CancellationToken ct = default) =>
        Task.FromResult(new PaginatedList<DiscountCouponCode>([], 0, page, pageSize));

    /// <summary>
    /// Revokes an individual bulk coupon code so it can no longer be redeemed.
    /// </summary>
    Task<CrudResult<bool>> RevokeBulkCouponCodeAsync(
        Guid discountId,
        Guid couponCodeId,
        CancellationToken ct = default) =>
        Task.FromResult(new CrudResult<bool>());

    /// <summary>
    /// Atomically redeems an individual bulk coupon code for an invoice.
    /// </summary>
    Task<bool> TryRedeemBulkCouponCodeAsync(
        string code,
        Guid? customerId,
        Guid invoiceId,
        CancellationToken ct = default) =>
        Task.FromResult(false);

    /// <summary>
    /// Streams bulk coupon codes belonging to a discount in bounded keyset chunks without loading all rows into memory.
    /// </summary>
    IAsyncEnumerable<DiscountCouponCode> StreamBulkCouponCodesAsync(
        Guid discountId,
        string? batchName = null,
        bool? redeemedOnly = null,
        CancellationToken ct = default) =>
        EmptyCouponCodeStreamAsync();

    private static async IAsyncEnumerable<DiscountCouponCode> EmptyCouponCodeStreamAsync()
    {
        await Task.CompletedTask;
        yield break;
    }

    /// <summary>
    /// Checks whether the customer or email address has any prior non-deleted, non-cancelled orders in the active store
    /// (excluding unpaid retry invoices belonging to <paramref name="excludeBasketId"/>).
    /// Used to enforce <see cref="Discount.FirstOrderOnly"/>.
    /// </summary>
    Task<bool> HasPriorOrdersAsync(
        Guid? customerId,
        string? email,
        Guid? excludeBasketId = null,
        CancellationToken ct = default) =>
        Task.FromResult(false);

    /// <summary>
    /// Checks whether the customer or email address has any prior non-deleted, non-cancelled orders in the active store,
    /// also excluding <paramref name="excludeInvoiceId"/> when re-evaluating an existing invoice.
    /// </summary>
    Task<bool> HasPriorOrdersAsync(
        Guid? customerId,
        string? email,
        Guid? excludeBasketId,
        Guid? excludeInvoiceId,
        CancellationToken ct = default) =>
        HasPriorOrdersAsync(customerId, email, excludeBasketId, ct);
}
