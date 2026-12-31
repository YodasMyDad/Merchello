using Merchello.Core.Accounting;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Data;
using Merchello.Core.Email;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.SqlServer;

/// <summary>
/// Concurrency tokens and money or stock changes that race, on SQL Server's locking.
/// </summary>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", SqlServerTestCollection.Category)]
public class SqlServerConcurrencyTests(SqlServerFixture fixture)
{
    [SqlServerFact]
    public async Task StaleSave_IsRejected_ForBasketsGiftCardsStockAndShipments()
    {
        var services = fixture.ResetServices();
        var data = services.CreateDataBuilder();
        var warehouse = data.CreateWarehouse();
        var product = data.CreateProduct();
        data.CreateProductWarehouse(product, warehouse, stock: 5);
        var order = data.CreateOrder(data.CreateInvoice(), warehouse, data.CreateShippingOption("Standard", warehouse));
        var shipment = data.CreateShipment(order);
        var basket = data.CreateBasket();
        services.DbContext.Baskets.Add(basket);
        await data.SaveChangesAsync();
        var giftCard = await CreateGiftCardAsync(services, 50m);

        await ShouldRejectStaleSaveAsync(db => db.Baskets.SingleAsync(x => x.Id == basket.Id), x => x.Total++);
        await ShouldRejectStaleSaveAsync(db => db.GiftCards.SingleAsync(x => x.Id == giftCard.Id), x => x.CurrentBalance--);
        await ShouldRejectStaleSaveAsync(db => db.ProductWarehouses.SingleAsync(x => x.ProductId == product.Id), x => x.Stock--);
        await ShouldRejectStaleSaveAsync(db => db.Shipments.SingleAsync(x => x.Id == shipment.Id), x => x.TrackingNumber += "1");

        async Task ShouldRejectStaleSaveAsync<TEntity>(Func<MerchelloDbContext, Task<TEntity>> load, Action<TEntity> change)
        {
            await using var first = services.CreateDbContext();
            await using var second = services.CreateDbContext();
            change(await load(first));
            change(await load(second));

            await first.SaveChangesAsync();
            await Should.ThrowAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync(), typeof(TEntity).Name);
        }
    }

    [SqlServerFact]
    public async Task StockReservations_RunningTogether_NeverOversell()
    {
        var services = fixture.ResetServices();
        var data = services.CreateDataBuilder();
        var warehouse = data.CreateWarehouse();
        var product = data.CreateProduct();
        data.CreateProductWarehouse(product, warehouse, stock: 5, trackStock: true);
        await data.SaveChangesAsync();
        var inventory = services.GetService<IInventoryService>();

        var results = await ConcurrentTestHelper.RunConcurrentlyAsync(12, _ => inventory.ReserveStockAsync(product.Id, warehouse.Id, 1));

        await using var db = services.CreateDbContext();
        var reserved = (await db.ProductWarehouses.SingleAsync(x => x.ProductId == product.Id)).ReservedStock;
        reserved.ShouldBe(results.Count(x => x.ResultObject));
        reserved.ShouldBeInRange(1, 5);
    }

    [SqlServerFact]
    public async Task GiftCardRedemptions_RunningTogether_NeverSpendMoreThanTheBalance()
    {
        var services = fixture.ResetServices();
        var giftCard = await CreateGiftCardAsync(services, 50m);
        var giftCards = services.GetService<IGiftCardService>();

        var results = await ConcurrentTestHelper.RunConcurrentlyAsync(8, i => giftCards.RedeemAsync(new RedeemGiftCardParameters
        {
            Code = giftCard.Code,
            Amount = 20m,
            CurrencyCode = giftCard.CurrencyCode,
            TransactionReference = $"race-{i}"
        }));

        results.Where(x => x.Success).Sum(x => x.AmountRedeemed).ShouldBe(50m);
        await using var db = services.CreateDbContext();
        (await db.GiftCards.SingleAsync(x => x.Id == giftCard.Id)).CurrentBalance.ShouldBe(0m);
    }

    [SqlServerFact]
    public async Task ManualRefunds_RunningTogether_NeverExceedThePayment()
    {
        var services = fixture.ResetServices();
        var data = services.CreateDataBuilder();
        var payment = data.CreatePayment(data.CreateInvoice(total: 100m));
        await data.SaveChangesAsync();
        var payments = services.GetService<IPaymentService>();

        var results = await ConcurrentTestHelper.RunConcurrentlyAsync(6, _ => payments.RecordManualRefundAsync(new RecordManualRefundParameters
        {
            PaymentId = payment.Id,
            Amount = 60m,
            Reason = "Race"
        }));

        results.Count(x => x.Success).ShouldBe(1);
        await using var db = services.CreateDbContext();
        var refunds = await db.Payments.Where(x => x.ParentPaymentId == payment.Id).ToListAsync();
        refunds.Sum(x => Math.Abs(x.Amount)).ShouldBe(60m);
    }

    /// <summary>SQLite cannot get here: its write lock is taken before the first read.</summary>
    [SqlServerFact]
    public async Task FirstSaveOfTheStoreSettings_IsRepeated_WhenAnotherServerCreatedTheStoreMeanwhile()
    {
        var services = fixture.ResetServices();
        var otherServer = new CreateStoreBeforeSave(services);
        var settings = new MerchelloStoreSettingsService(
            InterceptedScopeProviderFactory.Create(services, otherServer),
            services.GetService<ICacheService>(),
            Mock.Of<IOptionsMonitor<MerchelloSettings>>(x => x.CurrentValue == new MerchelloSettings()),
            Mock.Of<IOptionsMonitor<CheckoutSettings>>(x => x.CurrentValue == new CheckoutSettings()),
            Mock.Of<IOptionsMonitor<AbandonedCheckoutSettings>>(x => x.CurrentValue == new AbandonedCheckoutSettings()),
            Mock.Of<IOptionsMonitor<InvoiceReminderSettings>>(x => x.CurrentValue == new InvoiceReminderSettings()),
            Mock.Of<IOptionsMonitor<EmailSettings>>(x => x.CurrentValue == new EmailSettings()),
            new HttpContextAccessor(),
            Mock.Of<IMediaUrlResolver>(),
            NullLogger<MerchelloStoreSettingsService>.Instance);

        var saved = await settings.SetGettingStartedDismissedAsync(true);

        saved.Success.ShouldBeTrue();
        otherServer.StoreId.ShouldNotBeNull();
        await using var db = services.CreateDbContext();
        var store = await db.MerchelloStores.SingleAsync();
        store.Id.ShouldBe(otherServer.StoreId.Value);
        store.GettingStartedDismissed.ShouldBeTrue();
    }

    private static async Task<Core.GiftCards.Models.GiftCard> CreateGiftCardAsync(ServiceTestFixture services, decimal balance)
    {
        var created = await services.GetService<IGiftCardService>().CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = balance,
            CurrencyCode = "USD",
            ActivateImmediately = true
        });
        created.Success.ShouldBeTrue();
        return created.ResultObject!;
    }

    /// <summary>Once, just before a new store is saved: another connection commits a store with the same key.</summary>
    private sealed class CreateStoreBeforeSave(ServiceTestFixture services) : SaveChangesInterceptor
    {
        public Guid? StoreId { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            var added = eventData.Context!.ChangeTracker.Entries<MerchelloStore>().FirstOrDefault(x => x.State == EntityState.Added);
            if (StoreId is null && added is not null)
            {
                StoreId = Guid.NewGuid();
                await using var db = services.CreateDbContext();
                db.MerchelloStores.Add(new MerchelloStore { Id = StoreId.Value, StoreKey = added.Entity.StoreKey, StoreName = "Other server", IsActive = true });
                await db.SaveChangesAsync(cancellationToken);
            }

            return result;
        }
    }
}
