using Merchello.Core.Checkout.Factories;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Tests.Customers;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout.Services;

/// <summary>
/// Somebody who said no to cart emails gets none, also after the cart they said it for is gone.
/// </summary>
[Collection("Integration Tests")]
public class CartEmailOptOutTests : IClassFixture<ServiceTestFixture>
{
    private const string Email = "said-no@example.com";
    private static readonly TimeSpan Retention = TimeSpan.FromDays(90);

    private readonly ServiceTestFixture _fixture;
    private readonly EphemeralDataProtectionProvider _protection = new();
    private readonly AbandonedCheckoutService _service;

    public CartEmailOptOutTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _service = ActivatorUtilities.CreateInstance<AbandonedCheckoutService>(_fixture.CreateScope().ServiceProvider, _protection);
    }

    [Theory]
    [InlineData(AbandonedCheckoutStatus.Expired)]
    [InlineData(AbandonedCheckoutStatus.Converted)]
    public async Task Purge_KeepsTheOptOut_AndNothingElseOfTheCart(AbandonedCheckoutStatus status)
    {
        var customer = _fixture.CreateDataBuilder().CreateCustomer("account@example.com");
        var optedOut = AddOldCheckout(status, isUnsubscribed: true, customer);
        var other = AddOldCheckout(status, isUnsubscribed: false);
        await SaveAsync();

        (await _service.PurgeFinishedCheckoutsAsync(Retention)).ShouldBe(1);

        var kept = await ReadSingleAsync();
        kept.Id.ShouldBe(optedOut.Id);
        kept.Id.ShouldNotBe(other.Id);
        kept.Email.ShouldBe(Email);
        kept.IsUnsubscribed.ShouldBeTrue();
        kept.StoreId.ShouldBe(optedOut.StoreId);
        kept.DateUnsubscribedUtc.ShouldBe(optedOut.DateUnsubscribedUtc);
        kept.CustomerId.ShouldBe(customer.Id, "an erasure has to find the address, also when the account has another one by now");
        await using var db = _fixture.CreateDbContext();
        (await DatabaseText.FindColumnsContainingAsync(db, "Personal-detail")).ShouldBeEmpty();
        (kept.BasketTotal, kept.BasketTotalInStoreCurrency, kept.ItemCount).ShouldBe((0m, null, 0));
        (kept.RecoveryToken, kept.RecoveredInvoiceId, kept.Culture).ShouldBe((null, null, null));

        (await _service.PurgeFinishedCheckoutsAsync(Retention)).ShouldBe(0);
        await ShouldSuppressNextCartAsync();
    }

    [Fact]
    public async Task UnsubscribeLink_UsedAfterTheCartIsGone_StopsTheNextCart()
    {
        AddOldCheckout(AbandonedCheckoutStatus.Expired, isUnsubscribed: false);
        await SaveAsync();
        var token = CreateToken((await ReadSingleAsync()).Id);
        (await _service.PurgeFinishedCheckoutsAsync(Retention)).ShouldBe(1);

        (await _service.UnsubscribeAsync(token)).Success.ShouldBeTrue();
        (await _service.UnsubscribeAsync(token)).Success.ShouldBeTrue();

        (await ReadSingleAsync()).Email.ShouldBe(Email);
        await ShouldSuppressNextCartAsync();
    }

    /// <summary>The normal end of a cart that was never abandoned, and of one that was emptied, is that its row goes.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CartThatIsOrderedOrEmptied_KeepsTheOptOut(bool isOrdered)
    {
        var basket = new BasketFactory().Create(null, "USD", "$");
        _fixture.DbContext.Add(basket);
        _fixture.DbContext.Add(new AbandonedCheckout
        {
            BasketId = basket.Id,
            Email = Email,
            CustomerName = "Personal-detail",
            CurrencyCode = "USD",
            IsUnsubscribed = true,
            DateUnsubscribedUtc = DateTime.UtcNow,
            LastActivityUtc = DateTime.UtcNow.AddDays(-2)
        });
        await SaveAsync();

        if (isOrdered)
        {
            await _service.CompleteCheckoutForBasketAsync(basket.Id, Guid.NewGuid(), customerId: null, Email);
        }
        else
        {
            await _service.DetectAbandonedCheckoutsAsync(TimeSpan.FromHours(1));
        }

        var kept = await ReadSingleAsync();
        kept.IsUnsubscribed.ShouldBeTrue();
        kept.CustomerName.ShouldBeNull();
        kept.BasketId.ShouldBeNull();
        await ShouldSuppressNextCartAsync();
    }

    [Fact]
    public async Task OptOutWithoutACart_IsNotShownAsACart()
    {
        var customer = _fixture.CreateDataBuilder().CreateCustomer(Email);
        AddOldCheckout(AbandonedCheckoutStatus.Expired, isUnsubscribed: true, customer);
        await SaveAsync();
        await _service.PurgeFinishedCheckoutsAsync(Retention);

        (await _service.GetPagedAsync(new AbandonedCheckoutQueryParameters { CanSearchCustomerEmail = true })).TotalItems.ShouldBe(0);
        (await _service.GetStatsAsync()).TotalAbandoned.ShouldBe(0);
        var profile = await _fixture.GetService<ICustomerProfileService>().GetCustomerDetailAsync(customer.Id);
        profile.ShouldNotBeNull().AbandonedCheckouts.ShouldBeEmpty();
    }

    [Fact]
    public async Task Erasure_FindsAnOptOutUnderAnEarlierAddress()
    {
        var customer = _fixture.CreateDataBuilder().CreateCustomer("new-address@example.com");
        AddOldCheckout(AbandonedCheckoutStatus.Expired, isUnsubscribed: true, customer);
        await SaveAsync();
        await _service.PurgeFinishedCheckoutsAsync(Retention);

        (await _fixture.GetService<ICustomerPrivacyService>().EraseCustomerAsync(
            new EraseCustomerParameters { CustomerId = customer.Id, Reason = "Asked for" })).Success.ShouldBeTrue();

        await using var db = _fixture.CreateDbContext();
        (await DatabaseText.FindColumnsContainingAsync(db, Email)).ShouldBeEmpty();
    }

    private AbandonedCheckout AddOldCheckout(AbandonedCheckoutStatus status, bool isUnsubscribed, Customer? customer = null)
    {
        var old = new DateTime(DateTime.UtcNow.Year - 1, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var checkout = new AbandonedCheckout
        {
            CustomerId = customer?.Id,
            Email = Email,
            CustomerName = "Personal-detail",
            Culture = "en-GB",
            Status = status,
            IsUnsubscribed = isUnsubscribed,
            DateUnsubscribedUtc = isUnsubscribed ? old : null,
            RecoveryToken = $"Personal-detail-{Guid.NewGuid():N}",
            RecoveredInvoiceId = Guid.NewGuid(),
            RecoveryEmailsSent = 2,
            BasketTotal = 50m,
            BasketTotalInStoreCurrency = 50m,
            CurrencyCode = "USD",
            CurrencySymbol = "$",
            ItemCount = 1,
            DateCreated = old,
            LastActivityUtc = old,
            DateAbandoned = old,
            DateExpired = old,
            DateConverted = old,
            ExtendedData = new Dictionary<string, object> { ["address"] = "Personal-detail" }
        };
        _fixture.DbContext.Add(checkout);
        return checkout;
    }

    private async Task ShouldSuppressNextCartAsync()
    {
        var basket = new BasketFactory().Create(null, "USD", "$");
        _fixture.DbContext.Add(basket);
        await SaveAsync();
        await _service.TrackCheckoutActivityAsync(basket, Email);
        var checkout = (await _service.GetByBasketIdAsync(basket.Id)).ShouldNotBeNull();

        (await _service.GetEmailSuppressionReasonAsync(checkout.Id, Email)).ShouldNotBeNull().ShouldContain("unsubscribed");
    }

    private string CreateToken(Guid checkoutId) =>
        _protection.CreateProtector("Merchello.AbandonedCheckout.Unsubscribe.v1").Protect($$"""{"checkoutId":"{{checkoutId}}","email":"{{Email}}"}""");

    private async Task SaveAsync()
    {
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<AbandonedCheckout> ReadSingleAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.AbandonedCheckouts.AsNoTracking().SingleAsync();
    }
}
