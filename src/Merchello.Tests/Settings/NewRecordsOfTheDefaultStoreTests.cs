using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.Reviews.Dtos;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Services.Interfaces;
using Merchello.Core.Reviews.Services.Parameters;
using Merchello.Core.Settings.Factories;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Tests.DataSync;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Settings;

/// <summary>
/// What is saved in the default store has the ID of that store, so that it stays there when another store becomes the default.
/// </summary>
[Collection("Integration Tests")]
public class NewRecordsOfTheDefaultStoreTests : IClassFixture<ServiceTestFixture>, IDisposable
{
    private readonly ServiceTestFixture _fixture;
    private readonly MerchelloStore _store = new MerchelloStoreFactory().CreateStore("default", "Shop", "GBP", "GB", isDefault: true);
    private readonly IDisposable _scope;

    public NewRecordsOfTheDefaultStoreTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _fixture.DbContext.MerchelloStores.Add(_store);
        _fixture.DbContext.SaveChanges();
        _scope = _fixture.GetService<IStoreContext>().BeginScope(_store.Id, _store.StoreKey, isDefaultStore: true, isMultiStoreActive: true);
    }

    public void Dispose() => _scope.Dispose();

    [Fact]
    public async Task AReview_HasTheStore()
    {
        var (productRootId, customerId) = await AddProductAndCustomerAsync();

        (await SubmitReviewAsync(productRootId, customerId)).Success.ShouldBeTrue();

        (await _fixture.DbContext.ProductReviews.AsNoTracking().SingleAsync()).StoreId.ShouldBe(_store.Id);
    }

    [Fact]
    public async Task ASecondReview_IsRefused_AlsoWhenTheFirstHasNoStore()
    {
        var (productRootId, customerId) = await AddProductAndCustomerAsync();
        await AddOldReviewAsync(productRootId, customerId);

        var second = await SubmitReviewAsync(productRootId, customerId);

        second.Messages.ShouldHaveSingleItem().Message.ShouldBe("You have already submitted a review for this product.");
        (await _fixture.DbContext.ProductReviews.AsNoTracking().CountAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task AnImportedReview_HasTheStore()
    {
        await AddProductAndCustomerAsync();

        var run = await ImportReviewAsync();

        run.ItemsCreated.ShouldBe(1);
        (await _fixture.DbContext.ProductReviews.AsNoTracking().SingleAsync()).StoreId.ShouldBe(_store.Id);
    }

    [Fact]
    public async Task AnImportedSecondReview_IsLeftOut_AlsoWhenTheFirstHasNoStore()
    {
        var (productRootId, customerId) = await AddProductAndCustomerAsync();
        await AddOldReviewAsync(productRootId, customerId);

        var run = await ImportReviewAsync();

        (run.ItemsCreated, run.ItemsSkipped).ShouldBe((0, 1));
        (await _fixture.DbContext.ProductReviews.AsNoTracking().CountAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task AnImportedOrder_HasTheStoreOfItsInvoice()
    {
        var data = _fixture.CreateDataBuilder();
        data.CreateWarehouse("Main");
        await data.SaveChangesAsync();

        await new DataSyncTestRunner(_fixture).ImportAsync(DataSyncEntityType.Orders,
            "Name,Email,Financial Status,Currency,Subtotal,Shipping,Taxes,Total,Created at,Lineitem quantity,Lineitem name,Lineitem price\n" +
            "#1,ann@example.com,paid,GBP,10.00,0.00,0.00,10.00,2026-10-10 10:00:00 +0000,1,Mug,10.00\n");

        var invoice = await _fixture.DbContext.Invoices.AsNoTracking().Include(i => i.Orders).SingleAsync();
        invoice.StoreId.ShouldBe(_store.Id);
        invoice.Orders!.Single().StoreId.ShouldBe(_store.Id);
    }

    [Fact]
    public async Task ADraftOrder_GetsANumberThatNoOlderOneHas()
    {
        _fixture.DbContext.DraftOrders.Add(new DraftOrder { Id = Guid.NewGuid(), DraftNumber = "DRF-0007", PaymentLinkToken = "a" });
        await _fixture.DbContext.SaveChangesAsync();

        var created = await _fixture.GetService<IDraftOrderService>().CreateAsync(new CreateDraftOrderDto { CustomerEmail = "ann@example.com" });

        created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(m => m.Message)));
        created.ResultObject!.StoreId.ShouldBe(_store.Id);
        created.ResultObject.DraftNumber.ShouldBe("DRF-0008");
    }

    private async Task<(Guid ProductRootId, Guid CustomerId)> AddProductAndCustomerAsync()
    {
        var data = _fixture.CreateDataBuilder();
        var root = data.CreateProductRoot("Mug");
        root.RootUrl = "mug";
        data.CreateProduct("Mug", root, 10m);
        var customer = data.CreateCustomer("ann@example.com");
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return (root.Id, customer.Id);
    }

    private async Task AddOldReviewAsync(Guid productRootId, Guid customerId)
    {
        _fixture.DbContext.ProductReviews.Add(new ProductReview
        {
            ProductRootId = productRootId, CustomerId = customerId, AuthorName = "Ann", AuthorEmail = "ann@example.com", Body = "Good", Rating = 5
        });
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private Task<CrudResult<ProductReviewDto>> SubmitReviewAsync(Guid productRootId, Guid customerId) =>
        _fixture.GetService<IReviewService>().SubmitReviewAsync(new SubmitReviewParameters
        {
            ProductRootId = productRootId,
            AuthenticatedCustomerId = customerId,
            AuthenticatedCustomerEmail = "ann@example.com",
            AuthorName = "Ann",
            AuthorEmail = "ann@example.com",
            Rating = 4,
            Body = "Still a good mug."
        });

    private Task<DataSyncRunDto> ImportReviewAsync() =>
        new DataSyncTestRunner(_fixture).ImportAsync(DataSyncEntityType.Reviews,
            "title,body,rating,review_date,reviewer_name,reviewer_email,product_id,product_handle,reply,reply_date,picture_urls,ip_address,location,curated,verified_buyer,source,id\n" +
            "\"Mug\",\"Good mug\",5,\"2026-10-20 14:30:00 UTC\",\"Ann\",\"ann@example.com\",1001,\"mug\",\"\",\"\",\"\",192.0.2.1,\"\",ok,false,web,jm-1\n");
}
