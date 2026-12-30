using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.ApiKeys.Models;
using Merchello.Core.Auditing.Models;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Returns.Factories;
using Merchello.Core.Returns.Models;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Factories;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Settings;

/// <summary>
/// A record without a store belongs to the default store. It stays with that store when another one becomes the default.
/// </summary>
[Collection("Integration Tests")]
public class StorelessRecordsTests : IClassFixture<ServiceTestFixture>
{
    /// <summary>Without a store these are for all stores.</summary>
    private static readonly HashSet<Type> SharedByAllStores =
        [typeof(CommerceApiKey), typeof(SavedPaymentMethod), typeof(ProtocolIdempotencyRecord)];

    private readonly ServiceTestFixture _fixture;
    private readonly StoreSettingsTestServer _server;
    private readonly MerchelloStore _first = NewStore("default", isDefault: true, sortOrder: 0);
    private readonly MerchelloStore _uk = NewStore("uk", isDefault: false, sortOrder: 1);
    private readonly MerchelloStore _us = NewStore("us", isDefault: false, sortOrder: 2);

    public StorelessRecordsTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.DbContext.MerchelloStores.AddRange(_first, _uk, _us);
        _fixture.DbContext.SaveChanges();
        _fixture.DbContext.ChangeTracker.Clear();
        _server = new StoreSettingsTestServer(_fixture, "unused");
    }

    [Fact]
    public async Task AnOrderFromBeforeThereWereSeveralStores_StaysInItsStore()
    {
        var invoice = await AddInvoiceAsync(null);

        (await MakeDefaultAsync(_uk)).ShouldBeEmpty();

        (await InvoicesOfAsync(_first)).ShouldBe([invoice.Id]);
        (await InvoicesOfAsync(_uk)).ShouldBeEmpty();
        (await _fixture.DbContext.Orders.AsNoTracking().SingleAsync()).StoreId.ShouldBe(_first.Id);
    }

    [Fact]
    public async Task AnOrderWithoutAStore_FollowsItsInvoice()
    {
        await AddInvoiceAsync(_uk.Id);

        (await MakeDefaultAsync(_us)).ShouldBeEmpty();

        (await _fixture.DbContext.Orders.AsNoTracking().SingleAsync()).StoreId.ShouldBe(_uk.Id);
    }

    [Fact]
    public async Task EveryKindOfRecord_GoesToTheOldDefaultStore_OrIsForAllStores()
    {
        var kinds = _fixture.DbContext.Model.GetEntityTypes()
            .Where(t => t.FindProperty("StoreId")?.ClrType == typeof(Guid?) && !typeof(ProviderConfiguration).IsAssignableFrom(t.ClrType))
            .ToList();
        kinds.Count.ShouldBeGreaterThan(30);
        await SaveWithoutForeignKeysAsync(kinds.Select(NewRecord));

        (await MakeDefaultAsync(_uk)).ShouldBeEmpty();

        var stores = new Dictionary<string, Guid?>();
        foreach (var kind in kinds)
        {
            stores[kind.ClrType.Name] = await StoreOfAsync((dynamic)Activator.CreateInstance(kind.ClrType, nonPublic: true)!);
        }

        // An order follows its invoice, which does not exist here
        stores.Where(s => s.Value == null).Select(s => s.Key).ShouldBe(
            [.. SharedByAllStores.Select(t => t.Name), nameof(Order)],
            ignoreOrder: true,
            "decide in StorelessRecords what happens to a new kind of record");
        stores.Values.OfType<Guid>().Distinct().ShouldBe([_first.Id]);
    }

    [Fact]
    public async Task ProviderAccounts_StayForAllStores()
    {
        var data = _fixture.CreateDataBuilder();
        data.CreateFulfilmentProviderConfiguration();
        await data.SaveChangesAsync();

        (await MakeDefaultAsync(_uk)).ShouldBeEmpty();

        (await _fixture.DbContext.Set<ProviderConfiguration>().AsNoTracking().SingleAsync()).StoreId.ShouldBeNull();
    }

    [Fact]
    public async Task TheHistoryOfAnApiKeyForAllStores_StaysForAllStores()
    {
        _fixture.DbContext.AuditTrailEntries.AddRange(
            new AuditTrailEntry { EntityType = "CommerceApiKey", ActionDescription = "Key made" },
            new AuditTrailEntry { EntityType = "Invoice", ActionDescription = "Order changed" });
        await _fixture.DbContext.SaveChangesAsync();

        (await MakeDefaultAsync(_uk)).ShouldBeEmpty();

        var entries = await _fixture.DbContext.AuditTrailEntries.AsNoTracking().ToListAsync();
        entries.Single(e => e.EntityType == "CommerceApiKey").StoreId.ShouldBeNull();
        entries.Single(e => e.EntityType == "Invoice").StoreId.ShouldBe(_first.Id);
    }

    [Fact]
    public async Task AShopThatChangedItsDefaultStoreEarlier_GivesTheRecordsToItsFirstStore()
    {
        var invoice = await AddInvoiceAsync(null);
        await _fixture.DbContext.MerchelloStores.ExecuteUpdateAsync(s => s.SetProperty(x => x.IsDefault, x => x.Id == _uk.Id));

        (await MakeDefaultAsync(_us)).ShouldBeEmpty();

        (await InvoicesOfAsync(_first)).ShouldBe([invoice.Id]);
        (await InvoicesOfAsync(_uk)).ShouldBeEmpty();
    }

    [Fact]
    public async Task ChoosingOneOfTwoDefaultStores_GivesTheRecordsToTheFirstStore()
    {
        var invoice = await AddInvoiceAsync(null);
        await _fixture.DbContext.MerchelloStores.ExecuteUpdateAsync(s => s.SetProperty(x => x.IsDefault, x => x.Id != _us.Id));

        (await MakeDefaultAsync(_uk)).ShouldBeEmpty();

        (await InvoicesOfAsync(_first)).ShouldBe([invoice.Id]);
        (await InvoicesOfAsync(_uk)).ShouldBeEmpty();
    }

    [Fact]
    public async Task ChoosingTheFirstStoreAgain_KeepsItsRecords()
    {
        var invoice = await AddInvoiceAsync(null);
        await _fixture.DbContext.MerchelloStores.ExecuteUpdateAsync(s => s.SetProperty(x => x.IsDefault, x => x.Id == _uk.Id));

        (await MakeDefaultAsync(_first)).ShouldBeEmpty();

        (await InvoicesOfAsync(_first)).ShouldBe([invoice.Id]);
        (await InvoicesOfAsync(_uk)).ShouldBeEmpty();
    }

    [Fact]
    public async Task WithoutTheFirstStore_TheRecordsGoToTheStoreThatWasTheDefault()
    {
        var invoice = await AddInvoiceAsync(null);
        await _fixture.DbContext.MerchelloStores.Where(s => s.Id == _first.Id).ExecuteDeleteAsync();
        await _fixture.DbContext.MerchelloStores.ExecuteUpdateAsync(s => s.SetProperty(x => x.IsDefault, x => x.Id == _uk.Id));

        (await MakeDefaultAsync(_us)).ShouldBeEmpty();

        (await InvoicesOfAsync(_uk)).ShouldBe([invoice.Id]);
        (await InvoicesOfAsync(_us)).ShouldBeEmpty();
    }

    [Fact]
    public async Task TwoStatusesWithTheSameAlias_AreNamed_AndNothingChanges()
    {
        await AddInvoiceAsync(null);
        _fixture.DbContext.CustomOrderStatuses.AddRange(
            new CustomOrderStatus { Alias = "vip", Name = "VIP order" },
            new CustomOrderStatus { Alias = "vip", Name = "Very important", StoreId = _first.Id },
            new CustomOrderStatus { Alias = "gift", Name = "Gift" },
            new CustomOrderStatus { Alias = "gift", Name = "Gift", StoreId = _uk.Id });
        await _fixture.DbContext.SaveChangesAsync();

        var error = (await MakeDefaultAsync(_uk)).ShouldHaveSingleItem();

        error.ShouldContain("order status \"VIP order\"");
        error.ShouldNotContain("Gift");
        (await _fixture.DbContext.MerchelloStores.AsNoTracking().SingleAsync(s => s.IsDefault)).Id.ShouldBe(_first.Id);
        (await _fixture.DbContext.Invoices.AsNoTracking().SingleAsync()).StoreId.ShouldBeNull();
        (await _fixture.DbContext.CustomOrderStatuses.AsNoTracking().CountAsync(s => s.StoreId == null)).ShouldBe(2);
    }

    [Fact]
    public async Task ATaxOverrideForAWholeCountry_IsComparedWithoutItsRegion()
    {
        _fixture.DbContext.ShippingTaxOverrides.AddRange(
            new ShippingTaxOverride { CountryCode = "GB" },
            new ShippingTaxOverride { CountryCode = "GB", StoreId = _first.Id },
            new ShippingTaxOverride { CountryCode = "US", RegionCode = "CA" },
            new ShippingTaxOverride { CountryCode = "US", RegionCode = "NY", StoreId = _first.Id });
        await _fixture.DbContext.SaveChangesAsync();

        var error = (await MakeDefaultAsync(_uk)).ShouldHaveSingleItem();

        error.ShouldContain("\"GB\"");
        error.ShouldNotContain("US");
    }

    [Fact]
    public async Task TwoDraftOrdersWithTheSameNumber_BothStay()
    {
        var old = NewDraft("DRF-0001", null);
        _fixture.DbContext.DraftOrders.AddRange(
            old, NewDraft("DRF-0002", null), NewDraft("DRF-0001", _first.Id), NewDraft("DRF-0001-1", _first.Id), NewDraft("DRF-0002", _uk.Id));
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        (await MakeDefaultAsync(_uk)).ShouldBeEmpty();

        var drafts = await _fixture.DbContext.DraftOrders.AsNoTracking().Where(d => d.StoreId == _first.Id).ToListAsync();
        drafts.Select(d => d.DraftNumber).ShouldBe(["DRF-0001", "DRF-0001-1", "DRF-0001-2", "DRF-0002"], ignoreOrder: true);
        drafts.Single(d => d.Id == old.Id).DraftNumber.ShouldBe("DRF-0001-2");
    }

    /// <summary>
    /// A first store that was not the default for a while counted its orders from the start again. Nobody can rename an order.
    /// </summary>
    [Fact]
    public async Task TwoOrdersWithTheSameNumber_BothStay_AndTheOlderOneGetsANumberOfItsOwn()
    {
        var old = await AddInvoiceAsync(null, "INV-0001");
        var untouched = await AddInvoiceAsync(null, "INV-0002");
        var recent = await AddInvoiceAsync(_first.Id, "INV-0001");
        await AddInvoiceAsync(_first.Id, "INV-0001-1");
        await AddInvoiceAsync(_uk.Id, "INV-0002");

        (await MakeDefaultAsync(_first)).ShouldBeEmpty();
        (await MakeDefaultAsync(_uk)).ShouldBeEmpty();

        var orders = await _fixture.DbContext.Invoices.AsNoTracking().Where(i => i.StoreId == _first.Id).ToDictionaryAsync(i => i.Id);
        orders.Count.ShouldBe(4);
        orders[old.Id].InvoiceNumber.ShouldBe("INV-0001-2");
        orders[old.Id].Notes.ShouldContain(n => !n.VisibleToCustomer && n.Description!.Contains("was INV-0001."));
        orders[recent.Id].InvoiceNumber.ShouldBe("INV-0001");
        orders[recent.Id].Notes.ShouldNotContain(n => n.Description!.Contains("INV-0001"));
        orders[untouched.Id].InvoiceNumber.ShouldBe("INV-0002");
    }

    /// <summary>Every store gets the usual reasons at the first start, and one that is in use cannot be deleted.</summary>
    [Fact]
    public async Task ReturnReasonsWithTheSameName_BecomeOne()
    {
        var factory = new ReturnFactory();
        var old = factory.CreateDefaultReturnReasons();
        old.Add(new ReturnReason { Name = "Wrong engraving" });
        var recent = factory.CreateDefaultReturnReasons(_first.Id);
        var invoice = await AddInvoiceAsync(null);
        var item = new Return
        {
            InvoiceId = invoice.Id,
            CustomerId = invoice.CustomerId,
            RmaNumber = "RMA-1",
            LineItems = [new ReturnLineItem { ReturnReasonId = old[0].Id }, new ReturnLineItem { ReturnReasonId = old[^1].Id }]
        };
        _fixture.DbContext.AddRange([.. old, .. recent, item]);
        await _fixture.DbContext.SaveChangesAsync();

        (await MakeDefaultAsync(_uk)).ShouldBeEmpty();

        var reasons = await _fixture.DbContext.ReturnReasons.AsNoTracking().ToListAsync();
        reasons.ShouldAllBe(r => r.StoreId == _first.Id);
        reasons.Select(r => r.Id).ShouldBe([.. recent.Select(r => r.Id), old[^1].Id], ignoreOrder: true);
        (await _fixture.DbContext.Set<ReturnLineItem>().AsNoTracking().Select(l => l.ReturnReasonId).ToListAsync())
            .ShouldBe([recent[0].Id, old[^1].Id], ignoreOrder: true);
    }

    [Fact]
    public async Task TwoReviewsOfOneCustomerForAProduct_BothStay()
    {
        var data = _fixture.CreateDataBuilder();
        var customer = data.CreateCustomer("ann@example.com");
        var product = data.CreateProductRoot("Mug");
        await data.SaveChangesAsync();
        var old = NewReview(product.Id, customer.Id, null);
        var recent = NewReview(product.Id, customer.Id, _first.Id);
        _fixture.DbContext.ProductReviews.AddRange(old, recent);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        (await MakeDefaultAsync(_uk)).ShouldBeEmpty();

        var reviews = await _fixture.DbContext.ProductReviews.AsNoTracking().ToDictionaryAsync(r => r.Id);
        reviews.Values.ShouldAllBe(r => r.StoreId == _first.Id && r.AuthorEmail == "ann@example.com");
        reviews[recent.Id].CustomerId.ShouldBe(customer.Id);
        reviews[old.Id].CustomerId.ShouldBeNull("a customer has one review of a product in a store");
    }

    /// <summary>A record that is unique in its store must be compared before it gets a store.</summary>
    [Fact]
    public void EveryUniqueIndexOfARecordWithoutAStore_IsChecked()
    {
        var unique = _fixture.DbContext.Model.GetEntityTypes()
            .Where(t => !SharedByAllStores.Contains(t.ClrType) && !typeof(ProviderConfiguration).IsAssignableFrom(t.ClrType))
            .Where(t => t.GetIndexes().Any(i => i.IsUnique && i.Properties.Count > 1 && i.Properties[0].Name == "StoreId" && i.Properties[0].ClrType == typeof(Guid?)))
            .Select(t => t.ClrType)
            .ToList();

        unique.Count.ShouldBeGreaterThan(10);
        unique.Except(StorelessRecords.CheckedTypes).ShouldBeEmpty();
    }

    private async Task<List<string>> MakeDefaultAsync(MerchelloStore store)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        var stores = new MerchelloMultiStoreService(
            InterceptedScopeProviderFactory.Create(_fixture),
            new MerchelloStoreFactory(),
            _server.Cache,
            Mock.Of<IOptionsMonitor<MerchelloSettings>>(x => x.CurrentValue == new MerchelloSettings()),
            NullLogger<MerchelloMultiStoreService>.Instance);
        var result = await stores.ChangeStoreMetadataAsync(new ChangeStoreMetadataParameters
        {
            StoreId = store.Id,
            Changes = [new StoreSettingChangeDto { Field = "isDefault", Value = JsonSerializer.SerializeToElement(true) }],
            CanChangeAdministratorFields = true
        });
        return [.. result.Messages.Select(m => m.Message ?? "")];
    }

    /// <summary>What staff of a store see, with the store flags as they are saved now.</summary>
    private async Task<List<Guid>> InvoicesOfAsync(MerchelloStore store)
    {
        var saved = await _fixture.DbContext.MerchelloStores.AsNoTracking().SingleAsync(s => s.Id == store.Id);
        var context = new StoreContext();
        context.SetStore(saved.Id, saved.StoreKey, saved.IsDefault, isMultiStoreActive: true);
        return await _fixture.DbContext.Invoices.AsNoTracking().ApplyStoreScope(context, i => i.StoreId).Select(i => i.Id).ToListAsync();
    }

    private async Task<Invoice> AddInvoiceAsync(Guid? storeId, string? number = null)
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Main", "GB");
        var invoice = data.CreateInvoice(total: 20m);
        invoice.StoreId = storeId;
        invoice.InvoiceNumber = number ?? invoice.InvoiceNumber;
        data.CreateOrder(invoice, warehouse, data.CreateShippingOption("Free", warehouse, fixedCost: 0m)).StoreId = null;
        await data.SaveChangesAsync();
        return invoice;
    }

    /// <summary>The records point to nothing.</summary>
    private async Task SaveWithoutForeignKeysAsync(IEnumerable<object> records)
    {
        var database = _fixture.DbContext.Database;
        var (off, on) = database.IsSqlite()
            ? ("PRAGMA foreign_keys = OFF", "PRAGMA foreign_keys = ON")
            : ("EXEC sp_MSforeachtable 'ALTER TABLE ? NOCHECK CONSTRAINT ALL'", "EXEC sp_MSforeachtable 'ALTER TABLE ? CHECK CONSTRAINT ALL'");
        await database.OpenConnectionAsync();
        await database.ExecuteSqlRawAsync(off);
        try
        {
            _fixture.DbContext.AddRange(records);
            await _fixture.DbContext.SaveChangesAsync();
        }
        finally
        {
            await database.ExecuteSqlRawAsync(on);
            await database.CloseConnectionAsync();
        }
    }

    private async Task<Guid?> StoreOfAsync<T>(T _) where T : class =>
        await _fixture.DbContext.Set<T>().AsNoTracking().Select(e => EF.Property<Guid?>(e, "StoreId")).SingleAsync();

    private static object NewRecord(IEntityType kind)
    {
        var record = Activator.CreateInstance(kind.ClrType, nonPublic: true)!;
        foreach (var property in kind.GetProperties().Where(p => p.PropertyInfo is { CanWrite: true }))
        {
            var value = property.PropertyInfo!.GetValue(record);
            if (property.IsPrimaryKey() && value is Guid)
            {
                property.PropertyInfo.SetValue(record, Guid.NewGuid());
            }
            else if (property.ClrType == typeof(string) && !property.IsNullable && string.IsNullOrEmpty(value as string))
            {
                property.PropertyInfo.SetValue(record, "x");
            }
        }

        return record;
    }

    private static DraftOrder NewDraft(string number, Guid? storeId) =>
        new() { Id = Guid.NewGuid(), DraftNumber = number, StoreId = storeId, PaymentLinkToken = Guid.NewGuid().ToString("N") };

    private static ProductReview NewReview(Guid productRootId, Guid customerId, Guid? storeId) =>
        new()
        {
            ProductRootId = productRootId,
            CustomerId = customerId,
            StoreId = storeId,
            AuthorName = "Ann",
            AuthorEmail = "ann@example.com",
            Body = "Good mug",
            Rating = 5
        };

    private static MerchelloStore NewStore(string key, bool isDefault, int sortOrder) =>
        new MerchelloStoreFactory().CreateStore(key, key, "GBP", "GB", isDefault: isDefault, sortOrder: sortOrder);
}
