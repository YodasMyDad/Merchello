using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.DigitalProducts.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Subscriptions;

/// <summary>
/// A subscription box can have a digital part. Every paid period gives its download again, like a digital subscription.
/// </summary>
[Collection("Integration Tests")]
public class BundleSubscriptionDownloadTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public BundleSubscriptionDownloadTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Renewal_MakesTheDownloadsOfABundle(bool isBundle)
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await site.SubscribeAsync(await site.CreateOrderAsync(price: 10m, deliveryCost: 4m));
        await using (var db = _fixture.CreateDbContext())
        {
            await db.Products.ExecuteUpdateAsync(set => set.SetProperty(p => p.IsBundle, isBundle));
        }

        var renewal = await site.RenewAsync(subscription, amount: 14m, isRegularRenewal: true);

        renewal.Orders!.ShouldHaveSingleItem();
        site.DigitalProducts.Verify(
            d => d.CreateDownloadLinksWithStatusAsync(
                It.Is<CreateDownloadLinksParameters>(p => p.InvoiceId == renewal.Id), It.IsAny<CancellationToken>()),
            isBundle ? Times.Once : Times.Never);
    }
    [Fact]
    public async Task Renewal_RecordsTheDigitalPartsOfTheBundleAtThatTime()
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await site.SubscribeAsync(await site.CreateOrderAsync(price: 10m, deliveryCost: 4m));
        var catalog = new BundleTestCatalog(_fixture);
        var book = await catalog.CreateProductAsync("Book of this month");
        await _fixture.DbContext.RootProducts
            .Where(r => r.Id == book.ProductRootId)
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.IsDigitalProduct, true));
        var box = await _fixture.DbContext.Products.AsNoTracking().SingleAsync(p => p.Id == subscription.ProductId);
        // The first box is sent before it becomes a bundle
        await _fixture.DbContext.Orders.ExecuteUpdateAsync(set => set.SetProperty(order => order.Status, OrderStatus.Completed));
        await catalog.SaveBundleAsync(box, (book, 1));

        var renewal = await site.RenewAsync(subscription, amount: 14m, isRegularRenewal: true);

        var line = (await site.LoadInvoiceAsync(renewal.Id)).Orders!.Single().LineItems!.Single();
        line.ExtendedData[Constants.ExtendedDataKeys.DigitalPartIds].UnwrapJsonElement()!.ToString().ShouldBe($"[\"{book.ProductRootId}\"]");
        line.ExtendedData[Constants.ExtendedDataKeys.HasDigitalPart].UnwrapJsonElement().ShouldBe(true);
    }
}
