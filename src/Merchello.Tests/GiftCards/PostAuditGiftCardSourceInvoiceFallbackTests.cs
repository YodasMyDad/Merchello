using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Shared.Models;
using Shouldly;
using Xunit;

namespace Merchello.Tests.GiftCards;

/// <summary>
/// Post-audit API-03: the default <see cref="IGiftCardService.GetGiftCardsBySourceInvoiceAsync"/> body must not
/// trust a replacement/decorated service to honour the newer <see cref="GiftCardQueryParameters.SourceInvoiceId"/>
/// filter, because the refund clawback handler cancels or suspends every card it returns.
/// </summary>
public class PostAuditGiftCardSourceInvoiceFallbackTests
{
    [Fact]
    public async Task API03_DefaultGetGiftCardsBySourceInvoiceAsync_ReturnsOnlyMatchingCards_WhenReplacementServiceIgnoresTheFilter()
    {
        var refundedInvoiceId = Guid.NewGuid();
        var otherInvoiceId = Guid.NewGuid();

        var matchingA = CreateCard("GC-MATCH-A", refundedInvoiceId);
        var matchingB = CreateCard("GC-MATCH-B", refundedInvoiceId);
        var service = new FilterIgnoringGiftCardService(
        [
            CreateCard("GC-MANUAL-1", sourceInvoiceId: null),
            matchingA,
            CreateCard("GC-OTHER-INVOICE", otherInvoiceId),
            matchingB,
            CreateCard("GC-MANUAL-2", sourceInvoiceId: null)
        ]);

        // Calls the interface's default implementation: the fake does not implement the member.
        IGiftCardService giftCardService = service;
        var cards = await giftCardService.GetGiftCardsBySourceInvoiceAsync(refundedInvoiceId);

        service.LastQuery.ShouldNotBeNull();
        service.LastQuery!.SourceInvoiceId.ShouldBe(refundedInvoiceId);
        cards.Select(c => c.Id).ShouldBe([matchingA.Id, matchingB.Id]);

        // An invoice that issued no cards must not pick up the store's unrelated cards either.
        (await giftCardService.GetGiftCardsBySourceInvoiceAsync(Guid.NewGuid())).ShouldBeEmpty();
    }

    private static GiftCard CreateCard(string code, Guid? sourceInvoiceId) => new()
    {
        Code = code,
        CurrencyCode = "USD",
        InitialBalance = 50m,
        CurrentBalance = 50m,
        SourceInvoiceId = sourceInvoiceId
    };

    /// <summary>
    /// Stands in for a replacement <see cref="IGiftCardService"/> compiled against the previous package version:
    /// it implements only the required members and its query knows nothing about <c>SourceInvoiceId</c>.
    /// </summary>
    private sealed class FilterIgnoringGiftCardService(IReadOnlyList<GiftCard> storeCards) : IGiftCardService
    {
        public GiftCardQueryParameters? LastQuery { get; private set; }

        public Task<PaginatedList<GiftCard>> QueryGiftCardsAsync(
            GiftCardQueryParameters parameters,
            CancellationToken cancellationToken = default)
        {
            LastQuery = parameters;
            var page = storeCards
                .Skip((parameters.Page - 1) * parameters.PageSize)
                .Take(parameters.PageSize)
                .ToList();
            return Task.FromResult(new PaginatedList<GiftCard>(page, storeCards.Count, parameters.Page, parameters.PageSize));
        }

        public Task<CrudResult<GiftCard>> CreateGiftCardAsync(CreateGiftCardParameters parameters, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CrudResult<List<GiftCard>>> BulkGenerateAsync(BulkGenerateGiftCardsParameters parameters, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CrudResult<GiftCard>> ActivateGiftCardAsync(Guid giftCardId, string? performedBy = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CrudResult<GiftCard>> SuspendGiftCardAsync(Guid giftCardId, string? reason, string? performedBy = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CrudResult<GiftCard>> CancelGiftCardAsync(Guid giftCardId, string? reason, string? performedBy = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<GiftCardRedemptionResult> RedeemAsync(RedeemGiftCardParameters parameters, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CrudResult<GiftCard>> ReloadAsync(ReloadGiftCardParameters parameters, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CrudResult<GiftCard>> RefundToGiftCardAsync(RefundToGiftCardParameters parameters, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CrudResult<GiftCard>> AdjustBalanceAsync(AdjustGiftCardBalanceParameters parameters, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CheckGiftCardBalanceResult> CheckBalanceAsync(string code, string? pin = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<GiftCard?> GetGiftCardAsync(Guid id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<GiftCard?> GetGiftCardByCodeAsync(string code, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<List<GiftCard>> GetGiftCardsForCustomerAsync(Guid customerId, string? customerEmail = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<List<GiftCardTransaction>> GetTransactionsAsync(Guid giftCardId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<int> ProcessExpirationsAsync(int expiringWarningDays = 7, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public string GenerateCode(string prefix = "GC-") => throw new NotSupportedException();

        public string GeneratePin() => throw new NotSupportedException();

        public string MaskCode(string code) => throw new NotSupportedException();

        public Task<bool> ValidateCodeAsync(string code, string? pin = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
