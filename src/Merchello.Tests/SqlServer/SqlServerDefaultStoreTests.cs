using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Returns.Models;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Factories;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Tests.Settings;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.SqlServer;

/// <summary>
/// See <see cref="StorelessRecordsTests"/>: here for the statements that SQL Server gets.
/// </summary>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", SqlServerTestCollection.Category)]
public class SqlServerDefaultStoreTests(SqlServerFixture server)
{
    [SqlServerFact]
    public async Task AnotherDefaultStore_LeavesTheRecordsWithTheFirstStore()
    {
        var fixture = server.ResetServices();
        var stores = new MerchelloStoreFactory();
        var first = stores.CreateStore("default", "First", "GBP", "GB", isDefault: true);
        var uk = stores.CreateStore("uk", "UK", "GBP", "GB", sortOrder: 1);
        var data = fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Main", "GB");
        var customer = data.CreateCustomer("ann@example.com");
        var product = data.CreateProductRoot("Mug");
        var invoice = data.CreateInvoice(total: 20m);
        data.CreateOrder(invoice, warehouse, data.CreateShippingOption("Free", warehouse, fixedCost: 0m));
        var secondInvoice = data.CreateInvoice(total: 20m);
        (secondInvoice.StoreId, secondInvoice.InvoiceNumber) = (first.Id, invoice.InvoiceNumber);
        var reason = new ReturnReason { Name = "Other", StoreId = first.Id };
        var oldReason = new ReturnReason { Name = "Other" };
        var secondOverride = new ShippingTaxOverride { CountryCode = "GB", StoreId = first.Id };
        fixture.DbContext.AddRange(
            first,
            uk,
            new ShippingTaxOverride { CountryCode = "GB" },
            secondOverride,
            new ShippingTaxOverride { CountryCode = "US", RegionCode = "CA" },
            reason,
            oldReason,
            new Return
            {
                InvoiceId = invoice.Id, CustomerId = invoice.CustomerId, RmaNumber = "RMA-1", LineItems = [new ReturnLineItem { ReturnReasonId = oldReason.Id }]
            },
            NewDraft(null),
            NewDraft(first.Id),
            NewReview(product.Id, customer.Id, null),
            NewReview(product.Id, customer.Id, first.Id));
        await data.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();

        var refused = await MakeDefaultAsync(fixture, uk.Id);

        refused.ShouldHaveSingleItem().ShouldContain("shipping tax override \"GB\"");
        await fixture.DbContext.ShippingTaxOverrides.Where(o => o.Id == secondOverride.Id).ExecuteDeleteAsync();

        (await MakeDefaultAsync(fixture, uk.Id)).ShouldBeEmpty();

        var db = fixture.DbContext;
        (await db.MerchelloStores.AsNoTracking().SingleAsync(s => s.IsDefault)).Id.ShouldBe(uk.Id);
        (await db.Invoices.AsNoTracking().Where(i => i.StoreId == first.Id).Select(i => i.InvoiceNumber).ToListAsync())
            .ShouldBe([invoice.InvoiceNumber, $"{invoice.InvoiceNumber}-1"], ignoreOrder: true);
        (await db.ReturnReasons.AsNoTracking().SingleAsync()).Id.ShouldBe(reason.Id);
        (await db.Set<ReturnLineItem>().AsNoTracking().SingleAsync()).ReturnReasonId.ShouldBe(reason.Id);
        (await db.Orders.AsNoTracking().SingleAsync()).StoreId.ShouldBe(first.Id);
        (await db.ShippingTaxOverrides.AsNoTracking().CountAsync(o => o.StoreId == first.Id)).ShouldBe(2);
        (await db.DraftOrders.AsNoTracking().Where(d => d.StoreId == first.Id).Select(d => d.DraftNumber).ToListAsync())
            .ShouldBe(["DRF-0001", "DRF-0001-1"], ignoreOrder: true);
        (await db.ProductReviews.AsNoTracking().Where(r => r.StoreId == first.Id).Select(r => r.CustomerId).ToListAsync())
            .ShouldBe([customer.Id, null], ignoreOrder: true);
    }

    private static async Task<List<string>> MakeDefaultAsync(ServiceTestFixture fixture, Guid storeId)
    {
        var service = new MerchelloMultiStoreService(
            InterceptedScopeProviderFactory.Create(fixture),
            new MerchelloStoreFactory(),
            new StoreSettingsTestServer(fixture, "unused").Cache,
            Mock.Of<IOptionsMonitor<MerchelloSettings>>(x => x.CurrentValue == new MerchelloSettings()),
            NullLogger<MerchelloMultiStoreService>.Instance);
        var result = await service.ChangeStoreMetadataAsync(new ChangeStoreMetadataParameters
        {
            StoreId = storeId,
            Changes = [new StoreSettingChangeDto { Field = "isDefault", Value = JsonSerializer.SerializeToElement(true) }],
            CanChangeAdministratorFields = true
        });
        return [.. result.Messages.Select(m => m.Message ?? "")];
    }

    private static DraftOrder NewDraft(Guid? storeId) =>
        new() { Id = Guid.NewGuid(), DraftNumber = "DRF-0001", StoreId = storeId, PaymentLinkToken = Guid.NewGuid().ToString("N") };

    private static ProductReview NewReview(Guid productRootId, Guid customerId, Guid? storeId) =>
        new() { ProductRootId = productRootId, CustomerId = customerId, StoreId = storeId, AuthorName = "Ann", Body = "Good mug", Rating = 5 };
}
