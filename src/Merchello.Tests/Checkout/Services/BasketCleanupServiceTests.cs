using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout.Services;

[Collection("Integration Tests")]
public class BasketCleanupServiceTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IBasketCleanupService _cleanupService;

    public BasketCleanupServiceTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _cleanupService = fixture.GetService<IBasketCleanupService>();
    }

    [Fact]
    public async Task CleanupExpiredAnonymousBasketsAsync_DeletesStaleAnonymousAndPreservesProtectedBaskets()
    {
        // Arrange
        var dataBuilder = _fixture.CreateDataBuilder();
        var customer = dataBuilder.CreateCustomer(email: "member@example.com");

        // 1. Stale anonymous basket -> SHOULD BE DELETED
        var staleAnon = dataBuilder.CreateBasket(customerId: null);
        staleAnon.DateUpdated = DateTime.UtcNow.AddDays(-45);

        // 2. Fresh anonymous basket -> SHOULD BE PRESERVED
        var freshAnon = dataBuilder.CreateBasket(customerId: null);
        freshAnon.DateUpdated = DateTime.UtcNow.AddDays(-5);

        // 3. Stale authenticated customer basket -> SHOULD BE PRESERVED
        var staleCustomerBasket = dataBuilder.CreateBasket(customerId: customer.Id);
        staleCustomerBasket.DateUpdated = DateTime.UtcNow.AddDays(-60);

        // 4. Stale anonymous basket linked to an ACTIVE abandoned checkout -> SHOULD BE PRESERVED
        var activeAbandonedBasket = dataBuilder.CreateBasket(customerId: null);
        activeAbandonedBasket.DateUpdated = DateTime.UtcNow.AddDays(-45);

        // 5. Stale anonymous basket linked to an EXPIRED abandoned checkout -> SHOULD BE DETACHED AND DELETED
        var expiredAbandonedBasket = dataBuilder.CreateBasket(customerId: null);
        expiredAbandonedBasket.DateUpdated = DateTime.UtcNow.AddDays(-45);

        // 6. Stale anonymous basket referenced by a live unpaid invoice -> SHOULD BE PRESERVED
        var invoicedBasket = dataBuilder.CreateBasket(customerId: null);
        invoicedBasket.DateUpdated = DateTime.UtcNow.AddDays(-45);
        var liveInvoice = dataBuilder.CreateInvoice(total: 50m, customer: customer);
        liveInvoice.BasketId = invoicedBasket.Id;

        _fixture.DbContext.Baskets.AddRange(
            staleAnon,
            freshAnon,
            staleCustomerBasket,
            activeAbandonedBasket,
            expiredAbandonedBasket,
            invoicedBasket);

        await dataBuilder.SaveChangesAsync();

        var expiredAbandonedRecord = new AbandonedCheckout
        {
            BasketId = expiredAbandonedBasket.Id,
            Email = "abandoned-expired@example.com",
            Status = AbandonedCheckoutStatus.Expired,
            DateAbandoned = DateTime.UtcNow.AddDays(-44)
        };
        _fixture.DbContext.AbandonedCheckouts.Add(new AbandonedCheckout
        {
            BasketId = activeAbandonedBasket.Id,
            Email = "abandoned-active@example.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            DateAbandoned = DateTime.UtcNow.AddDays(-44)
        });
        _fixture.DbContext.AbandonedCheckouts.Add(expiredAbandonedRecord);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Act
        var deletedCount = await _cleanupService.CleanupExpiredAnonymousBasketsAsync(TimeSpan.FromDays(30));

        // Assert
        deletedCount.ShouldBe(2);

        var remainingBasketIds = await _fixture.DbContext.Baskets
            .AsNoTracking()
            .Select(b => b.Id)
            .ToListAsync();

        remainingBasketIds.ShouldNotContain(staleAnon.Id);
        remainingBasketIds.ShouldNotContain(expiredAbandonedBasket.Id);
        remainingBasketIds.ShouldContain(freshAnon.Id);
        remainingBasketIds.ShouldContain(staleCustomerBasket.Id);
        remainingBasketIds.ShouldContain(activeAbandonedBasket.Id);
        remainingBasketIds.ShouldContain(invoicedBasket.Id);

        // Expired abandoned checkout record should be preserved with BasketId nulled out cleanly
        var reloadedExpiredAbandoned = await _fixture.DbContext.AbandonedCheckouts
            .AsNoTracking()
            .FirstAsync(ac => ac.Id == expiredAbandonedRecord.Id);
        reloadedExpiredAbandoned.BasketId.ShouldBeNull();
    }

    [Fact]
    public async Task CleanupExpiredAnonymousBasketsAsync_WhenMaxAgeIsZeroOrNegative_ReturnsZero()
    {
        var deleted = await _cleanupService.CleanupExpiredAnonymousBasketsAsync(TimeSpan.Zero);
        deleted.ShouldBe(0);
    }
}
