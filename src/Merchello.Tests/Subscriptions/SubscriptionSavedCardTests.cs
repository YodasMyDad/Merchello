using Merchello.Core;
using Merchello.Core.Payments.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Subscriptions;

/// <summary>
/// A saved card works at the provider account that saved it, in every store that uses this account.
/// </summary>
[Collection("Integration Tests")]
public class SubscriptionSavedCardTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public SubscriptionSavedCardTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData(false, false, true)] // The store uses the shared account, which saved the card
    [InlineData(true, true, true)] // The store's own account saved the card
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task ACard_CanBeUsedWithTheAccountThatSavedIt(bool storeHasAccount, bool cardIsFromStoreAccount, bool isUsable)
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var invoice = await site.CreateOrderAsync();
        var subscription = await site.SubscribeAsync(invoice);
        var storeId = (await _fixture.GetService<IMerchelloMultiStoreService>().CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Second",
            StoreKey = $"second-{Guid.NewGuid():N}"[..20],
            StoreCurrencyCode = "GBP",
            DefaultShippingCountry = "GB"
        })).ResultObject!.Id;
        var card = new SavedPaymentMethod
        {
            CustomerId = subscription.CustomerId,
            StoreId = cardIsFromStoreAccount ? storeId : null,
            ProviderAlias = SubscriptionRenewalTestHost.ProviderAlias,
            ProviderMethodId = "pm_new",
            ExpiryMonth = 12,
            ExpiryYear = DateTime.UtcNow.Year + 3,
            ExtendedData = new Dictionary<string, object> { [Constants.ExtendedDataKeys.SavedPaymentMethodStoreScopeStamped] = true }
        };
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Subscriptions.SingleAsync()).StoreId = storeId;
            db.SavedPaymentMethods.Add(card);
            await db.SaveChangesAsync();
        }

        site.ProviderSetting = new PaymentProviderSetting
        {
            ProviderAlias = SubscriptionRenewalTestHost.ProviderAlias,
            StoreId = storeHasAccount ? storeId : null
        };

        var result = await site.Subscriptions.UpdatePaymentMethodAsync(subscription.Id, card.Id);

        result.Success.ShouldBe(isUsable, string.Join("; ", result.Messages.Select(m => m.Message)));
        (await site.GetSubscriptionAsync(invoice)).SavedPaymentMethodId.ShouldBe(isUsable ? card.Id : null);
    }
}
