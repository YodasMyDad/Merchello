using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Tax.Models;
using Merchello.Core.Tax.Providers;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DraftOrders;

/// <summary>Every store has its own tax provider. Staff who see all stores at once must still ask the one of the draft order.</summary>
[Collection("Integration Tests")]
public class DraftOrderOwnStoreTests : IClassFixture<ServiceTestFixture>, IDisposable
{
    private readonly ServiceTestFixture _fixture;
    private readonly TaxProviderQuoteStore _store;

    public DraftOrderOwnStoreTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _store = new TaxProviderQuoteStore(fixture);
    }

    public void Dispose() => _store.Dispose();

    [Theory]
    [InlineData("save")]
    [InlineData("link")]
    [InlineData("convert")]
    [InlineData("copy")]
    public async Task AllStores_TheTaxProviderOfTheDraftsStoreIsAsked(string action)
    {
        var stores = _fixture.GetService<IStoreContext>();
        var created = await _fixture.GetService<IMerchelloMultiStoreService>().CreateStoreAsync(new CreateStoreParameters { DisplayName = "Store B", StoreKey = "store-b" });
        created.Success.ShouldBeTrue();
        var storeId = created.ResultObject!.Id;

        // Without an answer to the quote, the link and the order ask again
        _store.Provider.IsDown = true;
        var draft = await _store.Quotes.CreateQuoteAsync(false, false, "GBP", "shop rate");
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.DraftOrders.SingleAsync()).StoreId = storeId;
            await db.SaveChangesAsync();
        }

        _store.Provider.IsDown = false;
        List<Guid> asked = [];
        var registered = new RegisteredTaxProvider(
            _store.Provider, new TaxProviderSetting { ProviderKey = _store.Provider.Metadata.Alias, IsEnabled = true }, configuration: null);
        _fixture.TaxProviderManagerMock.Setup(x => x.GetActiveProviderAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            asked.Add(stores.CurrentStoreId);
            return registered;
        });
        using (stores.BeginAllStoresScope())
        {
            switch (action)
            {
                case "save": await _store.SaveAsync(draft); break;
                case "link": (await _store.CreateLinkAsync(draft)).Success.ShouldBeTrue(); break;
                default:
                    var converted = await _store.ConvertAsync(draft);
                    converted.Success.ShouldBeTrue();
                    if (action == "copy")
                    {
                        asked.Clear();
                        var copied = await _fixture.GetService<IOrderOpsService>().DuplicateOrderToDraftAsync(
                            new DuplicateOrderToDraftParameters { InvoiceId = converted.ResultObject!.Id });
                        copied.Success.ShouldBeTrue();
                        copied.ResultObject!.StoreId.ShouldBe(storeId);
                    }

                    break;
            }

            stores.IsAllStoresScope.ShouldBeTrue("staff still see all stores");
        }

        asked.ShouldNotBeEmpty();
        asked.ShouldAllBe(x => x == storeId);
    }

    /// <summary>A draft order made in "All Stores" belongs to the default store.</summary>
    [Fact]
    public async Task AllStores_NewDraft_AsksTheProviderOfTheDefaultStore()
    {
        var stores = _fixture.GetService<IStoreContext>();
        List<(Guid StoreId, bool IsAllStores)> asked = [];
        _fixture.TaxProviderManagerMock.Setup(x => x.GetActiveProviderAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            asked.Add((stores.CurrentStoreId, stores.IsAllStoresScope));
            return null;
        });
        var expected = await _fixture.GetService<IMerchelloMultiStoreService>().GetDefaultStoreAsync();

        using (stores.BeginAllStoresScope())
        {
            await _store.Quotes.CreateQuoteAsync(false, false, "GBP", "shop rate");
        }

        asked.ShouldNotBeEmpty();
        asked.Distinct().ShouldBe([(expected?.Id ?? Guid.Empty, false)]);
    }
}
