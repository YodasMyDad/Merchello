using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.DigitalProducts.Extensions;
using Merchello.Core.DigitalProducts.Models;
using Merchello.Core.DigitalProducts.Services.Interfaces;
using Merchello.Core.DigitalProducts.Services.Parameters;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Email.Services.Parameters;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DigitalProducts;

/// <summary>
/// A buyer gets the digital parts of a bundle the way they get a digital product bought alone.
/// </summary>
[Collection("Integration Tests")]
public class BundleDownloadTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IDigitalProductService _downloads;
    private readonly ICheckoutService _checkout;
    private readonly string _file = Guid.NewGuid().ToString();
    private Product _mug = null!;
    private Product _book = null!;
    private Product _set = null!;

    public BundleDownloadTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _downloads = fixture.GetService<IDigitalProductService>();
        _checkout = fixture.GetService<ICheckoutService>();
    }

    [Theory]
    [InlineData(BundleFulfilmentMode.ExplodeComponents)]
    [InlineData(BundleFulfilmentMode.PrePacked)]
    public async Task Payment_GivesTheDownloadWithTheLimitsOfThePart_AndEmailsItOnce(BundleFulfilmentMode mode)
    {
        await ConfigureEmailAsync();
        await SeedCatalogAsync();
        await SaveSetAsync(mode, (_mug, 2, false), (_book, 1, false));
        var order = await CreateOrderAsync();

        await PayAsync(order, order.Invoice!.Total / 2);
        (await GetLinksAsync(order)).ShouldBeEmpty();
        await PayAsync(order, order.Invoice.Total / 2);

        var link = (await GetLinksAsync(order)).ShouldHaveSingleItem();
        (link.LineItemId, link.CustomerId, link.MediaId, link.MaxDownloads)
            .ShouldBe((order.LineItems!.Single().Id, order.Invoice.CustomerId, _file, 3));
        (link.ExpiresUtc!.Value - DateTime.UtcNow).ShouldBe(TimeSpan.FromDays(5), TimeSpan.FromMinutes(2));
        (await IsUsableAsync(link)).ShouldBeTrue();
        (await CountEmailsAsync()).ShouldBe(1);
        (await _fixture.DbContext.Orders.AsNoTracking().SingleAsync()).Status
            .ShouldNotBe(OrderStatus.Completed, "the mugs still have to be sent");

        // A second run finds everything delivered.
        var again = await _downloads.CreateDownloadLinksWithStatusAsync(new CreateDownloadLinksParameters { InvoiceId = order.InvoiceId });
        again.ResultObject!.CreatedNewLinks.ShouldBeFalse();
        again.ResultObject.Links.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task OrderOnHold_DeliversWhenTheHoldEnds()
    {
        await ConfigureEmailAsync();
        await SeedCatalogAsync();
        await SaveSetAsync(BundleFulfilmentMode.ExplodeComponents, (_mug, 1, false), (_book, 1, false));
        var order = await CreateOrderAsync();
        await SetStatusAsync(order, OrderStatus.OnHold);

        await PayAsync(order, order.Invoice!.Total);
        (await GetLinksAsync(order)).ShouldBeEmpty();
        (await CountEmailsAsync()).ShouldBe(0);

        await SetStatusAsync(order, OrderStatus.ReadyToFulfill);
        var link = (await GetLinksAsync(order)).ShouldHaveSingleItem();
        (await IsUsableAsync(link)).ShouldBeTrue();
        (await CountEmailsAsync()).ShouldBe(1);

        await SetStatusAsync(order, OrderStatus.OnHold);
        (await IsUsableAsync(link)).ShouldBeFalse();
    }

    [Fact]
    public async Task RefundedOrder_StopsTheDownload_AndStaffCannotSendItAgain()
    {
        await SeedCatalogAsync();
        await SaveSetAsync(BundleFulfilmentMode.ExplodeComponents, (_mug, 1, false), (_book, 1, false));
        var order = await CreateOrderAsync();
        await PayAsync(order, order.Invoice!.Total);
        var link = (await GetLinksAsync(order)).ShouldHaveSingleItem();
        var payment = await _fixture.DbContext.Payments.AsNoTracking().SingleAsync();

        (await Payments.RecordManualRefundAsync(new RecordManualRefundParameters
        {
            PaymentId = payment.Id,
            Amount = payment.Amount,
            Reason = "Returned"
        })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();

        (await IsUsableAsync(link)).ShouldBeFalse();
        (await _downloads.RegenerateDownloadLinksAsync(new RegenerateDownloadLinksParameters { InvoiceId = order.InvoiceId })).Success.ShouldBeFalse();
    }

    [Fact]
    public async Task StaffResend_ReplacesTheLinkOfThePart()
    {
        await SeedCatalogAsync();
        await SaveSetAsync(BundleFulfilmentMode.ExplodeComponents, (_mug, 1, false), (_book, 1, false));
        var order = await CreateOrderAsync();
        await PayAsync(order, order.Invoice!.Total);

        // The first run is an order from before bundles gave downloads.
        await _fixture.DbContext.DownloadLinks.ExecuteDeleteAsync();
        var first = await ResendAsync();
        var second = await ResendAsync();

        second.Id.ShouldNotBe(first.Id);
        (await GetLinksAsync(order)).ShouldHaveSingleItem().Id.ShouldBe(second.Id);
        (await IsUsableAsync(first)).ShouldBeFalse();
        (await IsUsableAsync(second)).ShouldBeTrue();

        async Task<DownloadLink> ResendAsync()
        {
            var result = await _downloads.RegenerateDownloadLinksAsync(
                new RegenerateDownloadLinksParameters { InvoiceId = order.InvoiceId, NewExpiryDays = 9 });
            var link = result.ResultObject!.ShouldHaveSingleItem();
            (link.ExpiresUtc!.Value - DateTime.UtcNow).ShouldBe(TimeSpan.FromDays(9), TimeSpan.FromMinutes(2));
            return link;
        }
    }

    [Fact]
    public async Task PartsOfABundleInABundle_AreDelivered_OptionalPartsAreNot_AndAFileComesOnce()
    {
        await SeedCatalogAsync();
        var builder = _fixture.CreateDataBuilder();
        var tax = builder.CreateTaxGroup("Zero", 0m);
        var otherFile = Guid.NewGuid().ToString();
        var album = AddDigitalProduct(builder, tax, "Album", _file, otherFile);
        var extra = AddDigitalProduct(builder, tax, "Extra", Guid.NewGuid().ToString());
        var box = builder.CreateProduct("Box", builder.CreateProductRoot("Box", tax), price: 20m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        await new BundleTestCatalog(_fixture).SaveBundleAsync(box, BundleFulfilmentMode.PrePacked, (_mug, 1, false), (_book, 1, false));
        await SaveSetAsync(BundleFulfilmentMode.ExplodeComponents, (box, 1, false), (album, 1, false), (extra, 1, true));
        var order = await CreateOrderAsync();

        await PayAsync(order, order.Invoice!.Total);

        (await GetLinksAsync(order)).Select(l => l.MediaId).ShouldBe([_file, otherFile], ignoreOrder: true);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)] // An optional part is not in the box
    public async Task Basket_NeedsAnAccountForTheDigitalPart_AndStillHasSomethingToSend(bool isOptional, bool needsAccount)
    {
        await SeedCatalogAsync();
        await SaveSetAsync(BundleFulfilmentMode.ExplodeComponents, (_mug, 1, false), (_book, 1, isOptional));
        var basket = _checkout.CreateBasket("GBP");
        basket.LineItems.Add(_checkout.CreateLineItem(await LoadSetAsync()));

        (await _checkout.BasketHasDigitalProductsAsync(new BasketHasDigitalProductsParameters { Basket = basket })).ShouldBe(needsAccount);

        var line = basket.LineItems.Single();
        line.ExtendedData[Constants.ExtendedDataKeys.IsDigital].ShouldBe(false);
        line.ExtendedData[Constants.ExtendedDataKeys.IsPhysicalProduct].ShouldBe(true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GuestOnlyShop_ASignedInMemberOwnsAnOrderWithADigitalPart(bool hasDigitalPart)
    {
        var settings = (await _fixture.GetService<IMerchelloStoreSettingsService>().GetRuntimeSettingsAsync()).Checkout;
        var previous = settings.GuestCheckoutPolicy;
        try
        {
            settings.GuestCheckoutPolicy = GuestCheckoutPolicy.GuestOnly;
            await SeedCatalogAsync();
            (Product, int, bool)[] parts = hasDigitalPart ? [(_mug, 1, false), (_book, 1, false)] : [(_mug, 1, false)];
            await SaveSetAsync(BundleFulfilmentMode.PrePacked, parts);
            var builder = _fixture.CreateDataBuilder();
            var member = builder.CreateCustomer("member@example.com");
            member.MemberKey = Guid.NewGuid();
            await builder.SaveChangesAsync();
            _fixture.DbContext.ChangeTracker.Clear();
            var basket = _checkout.CreateBasket("USD");
            basket.CustomerId = member.Id;
            basket.BillingAddress = builder.CreateTestAddress(email: "typed@example.com", countryCode: "GB");
            basket.ShippingAddress = builder.CreateTestAddress(email: "typed@example.com", countryCode: "GB");
            await _checkout.AddToBasketAsync(basket, _checkout.CreateLineItem(await LoadSetAsync()), "GB");

            var result = await Invoices.CreateOrderFromBasketAsync(basket, new CheckoutSession
            {
                BasketId = basket.Id,
                BillingAddress = basket.BillingAddress,
                ShippingAddress = basket.ShippingAddress
            });

            result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
            (result.ResultObject!.CustomerId == member.Id).ShouldBe(hasDigitalPart);
        }
        finally
        {
            settings.GuestCheckoutPolicy = previous;
        }
    }

    private IInvoiceService Invoices => _fixture.GetService<IInvoiceService>();

    private IPaymentService Payments => _fixture.GetService<IPaymentService>();

    /// <summary>A mug, an e-book with one file (5 days, 3 downloads) and a set that has no parts yet.</summary>
    private async Task SeedCatalogAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var tax = builder.CreateTaxGroup("Zero", 0m);
        var warehouse = builder.CreateWarehouse("Main", "GB");
        builder.AddServiceRegion(warehouse, "GB");
        builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        _mug = builder.CreateProduct("Mug", builder.CreateProductRoot("Mug", tax), price: 10m);
        builder.CreateProductWarehouse(_mug, warehouse, stock: 10);
        _book = AddDigitalProduct(builder, tax, "E-book", _file);
        var setRoot = builder.CreateProductRoot("Set", tax);
        builder.AddWarehouseToProductRoot(setRoot, warehouse);
        _set = builder.CreateProduct("Set", setRoot, price: 30m);
        builder.CreateProductWarehouse(_set, warehouse, stock: 10);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private static Product AddDigitalProduct(TestDataBuilder builder, TaxGroup tax, string name, params string[] files)
    {
        var root = builder.CreateProductRoot(name, tax);
        root.IsDigitalProduct = true;
        root.SetDigitalFileIds([.. files]);
        root.SetDownloadLinkExpiryDays(5);
        root.SetMaxDownloadsPerLink(3);
        return builder.CreateProduct(name, root, price: 10m);
    }

    private async Task SaveSetAsync(BundleFulfilmentMode mode, params (Product, int, bool)[] parts)
    {
        await new BundleTestCatalog(_fixture).SaveBundleAsync(_set, mode, parts);
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private Task<Product> LoadSetAsync() =>
        _fixture.DbContext.Products.AsNoTracking().Include(p => p.ProductRoot).SingleAsync(p => p.Id == _set.Id);

    /// <summary>An unpaid order for one set.</summary>
    private async Task<Order> CreateOrderAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(customer: builder.CreateCustomer(email: "buyer@example.com"), total: 30m);
        (invoice.SubTotal, invoice.Tax, invoice.Total) = (30m, 0m, 30m);
        var order = builder.CreateOrder(
            invoice,
            await _fixture.DbContext.Warehouses.SingleAsync(),
            await _fixture.DbContext.ShippingOptions.SingleAsync(),
            OrderStatus.Pending);
        builder.CreateLineItem(order, product: await _fixture.DbContext.Products.Include(p => p.ProductRoot).SingleAsync(p => p.Id == _set.Id), quantity: 1, amount: 30m, taxRate: 0m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return await _fixture.DbContext.Orders.AsNoTracking().Include(o => o.LineItems).Include(o => o.Invoice).SingleAsync(o => o.Id == order.Id);
    }

    private async Task PayAsync(Order order, decimal amount)
    {
        (await Payments.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = order.InvoiceId,
            ProviderAlias = "manual",
            TransactionId = $"txn-{Guid.NewGuid():N}",
            Amount = amount
        })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task SetStatusAsync(Order order, OrderStatus status)
    {
        (await Invoices.UpdateOrderStatusAsync(new UpdateOrderStatusParameters { OrderId = order.Id, NewStatus = status })).ResultObject.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private Task<List<DownloadLink>> GetLinksAsync(Order order) => _downloads.GetInvoiceDownloadsAsync(order.InvoiceId);

    private async Task<bool> IsUsableAsync(DownloadLink link) =>
        (await _downloads.ValidateDownloadTokenAsync(new ValidateDownloadTokenParameters { Token = link.Token, CustomerId = link.CustomerId })).Success;

    private Task<int> CountEmailsAsync() =>
        _fixture.DbContext.OutboundDeliveries.CountAsync(d => d.Topic == Constants.EmailTopics.DigitalProductDelivered);

    private async Task ConfigureEmailAsync() =>
        (await _fixture.GetService<IEmailConfigurationService>().CreateAsync(new CreateEmailConfigurationParameters
        {
            Name = "Digital Delivery",
            Topic = Constants.EmailTopics.DigitalProductDelivered,
            TemplatePath = "/Views/Emails/DigitalDelivery.cshtml",
            ToExpression = "customer@example.com",
            SubjectExpression = "Your downloads are ready",
            Enabled = true
        })).Success.ShouldBeTrue();
}
