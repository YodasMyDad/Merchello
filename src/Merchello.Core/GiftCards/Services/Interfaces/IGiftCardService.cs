using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.GiftCards.Services.Interfaces;

public interface IGiftCardService
{
    Task<CrudResult<GiftCard>> CreateGiftCardAsync(CreateGiftCardParameters parameters, CancellationToken cancellationToken = default);
    Task<CrudResult<List<GiftCard>>> BulkGenerateAsync(BulkGenerateGiftCardsParameters parameters, CancellationToken cancellationToken = default);
    Task<CrudResult<GiftCard>> ActivateGiftCardAsync(Guid giftCardId, string? performedBy = null, CancellationToken cancellationToken = default);
    Task<CrudResult<GiftCard>> SuspendGiftCardAsync(Guid giftCardId, string? reason, string? performedBy = null, CancellationToken cancellationToken = default);
    Task<CrudResult<GiftCard>> CancelGiftCardAsync(Guid giftCardId, string? reason, string? performedBy = null, CancellationToken cancellationToken = default);

    Task<GiftCardRedemptionResult> RedeemAsync(RedeemGiftCardParameters parameters, CancellationToken cancellationToken = default);
    Task<CrudResult<GiftCard>> ReloadAsync(ReloadGiftCardParameters parameters, CancellationToken cancellationToken = default);
    Task<CrudResult<GiftCard>> RefundToGiftCardAsync(RefundToGiftCardParameters parameters, CancellationToken cancellationToken = default);
    Task<CrudResult<GiftCard>> AdjustBalanceAsync(AdjustGiftCardBalanceParameters parameters, CancellationToken cancellationToken = default);

    Task<CheckGiftCardBalanceResult> CheckBalanceAsync(string code, string? pin = null, CancellationToken cancellationToken = default);
    Task<GiftCard?> GetGiftCardAsync(Guid id, CancellationToken cancellationToken = default);
    Task<GiftCard?> GetGiftCardByCodeAsync(string code, CancellationToken cancellationToken = default);
    Task<List<GiftCard>> GetGiftCardsForCustomerAsync(Guid customerId, string? customerEmail = null, CancellationToken cancellationToken = default);
    Task<PaginatedList<GiftCard>> QueryGiftCardsAsync(GiftCardQueryParameters parameters, CancellationToken cancellationToken = default);
    Task<List<GiftCard>> GetGiftCardsBySourceInvoiceAsync(Guid sourceInvoiceId, CancellationToken cancellationToken = default) =>
        GetGiftCardsBySourceInvoiceFallbackAsync(sourceInvoiceId, cancellationToken);

    private async Task<List<GiftCard>> GetGiftCardsBySourceInvoiceFallbackAsync(Guid sourceInvoiceId, CancellationToken cancellationToken)
    {
        var page = await QueryGiftCardsAsync(new GiftCardQueryParameters
        {
            SourceInvoiceId = sourceInvoiceId,
            Page = 1,
            PageSize = 200
        }, cancellationToken);

        // SourceInvoiceId is a newer query property: a replacement or decorated service compiled against an earlier
        // version ignores it and returns the store's first page of cards. Callers act on every card returned here
        // (e.g. refund clawback cancels/suspends them), so only cards that really match may be returned.
        return page.Items.Where(c => c.SourceInvoiceId == sourceInvoiceId).ToList();
    }
    Task<List<GiftCardTransaction>> GetTransactionsAsync(Guid giftCardId, CancellationToken cancellationToken = default);

    Task<int> ProcessExpirationsAsync(int expiringWarningDays = 7, CancellationToken cancellationToken = default);

    string GenerateCode(string prefix = "GC-");
    string GeneratePin();
    string MaskCode(string code);
    Task<bool> ValidateCodeAsync(string code, string? pin = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns true if the active store has at least one active, non-expired gift card.
    /// Used by checkout when HideGiftCardInputWhenUnused is enabled.
    /// </summary>
    Task<bool> HasActiveGiftCardsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    /// <summary>
    /// Returns active, redeemable, PIN-free <see cref="GiftCardType.StoreCredit"/> cards owned directly by
    /// <paramref name="customerId"/> matching <paramref name="currencyCode"/> within the active store,
    /// ordered FIFO by earliest expiration date so expiring credit is consumed first.
    /// </summary>
    Task<List<GiftCard>> GetAvailableStoreCreditForCustomerAsync(
        Guid customerId,
        string currencyCode,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<List<GiftCard>>([]);
}
