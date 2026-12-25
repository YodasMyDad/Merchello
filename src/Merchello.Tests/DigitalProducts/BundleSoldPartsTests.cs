using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.DigitalProducts.Extensions;
using Merchello.Core.DigitalProducts.Models;
using Merchello.Core.DigitalProducts.Services.Interfaces;
using Merchello.Core.DigitalProducts.Services.Parameters;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Email.Services.Parameters;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DigitalProducts;

/// <summary>
/// A buyer keeps the digital parts that the bundle had when they bought it, whatever the merchant does with the bundle later.
/// </summary>
[Collection("Integration Tests")]
public class BundleSoldPartsTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IDigitalProductService _downloads;
    private readonly ICheckoutService _checkout;
    private readonly string _paidFile = Guid.NewGuid().ToString();
    private readonly string _newFile = Guid.NewGuid().ToString();
    private Warehouse _warehouse = null!;
    private ShippingOption _delivery = null!;
    private Product _mug = null!;
    private Product _paidBook = null!;
    private Product _newBook = null!;
    private Product _set = null!;

    public BundleSoldPartsTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _downloads = fixture.GetService<IDigitalProductService>();
        _checkout = fixture.GetService<ICheckoutService>();
    }

    [Theory]
    [InlineData("checkout")]
    [InlineData("draft")]
    [InlineData("staff")]
    public async Task EveryWayToSellABundle_RecordsItsDigitalParts(string route)
    {
        await SeedAsync();
        await SaveSetAsync(_mug, _paidBook);

        var invoice = await SellAsync(route);

        var line = GetSetLine(invoice);
        line.ExtendedData[Constants.ExtendedDataKeys.HasDigitalPart].UnwrapJsonElement().ShouldBe(true);
        JsonSerializer.Deserialize<List<Guid>>(line.ExtendedData[Constants.ExtendedDataKeys.DigitalPartIds].UnwrapJsonElement()!.ToString()!)
            .ShouldBe([_paidBook.ProductRootId]);

        await SaveSetAsync(_mug, _newBook);
        await PayAsync(invoice);
        (await GetFilesAsync(invoice)).ShouldBe([_paidFile]);
        IsPlainSuccess(await ResendAsync(invoice)).ShouldBeTrue();
        (await GetFilesAsync(invoice)).ShouldBe([_paidFile]);
    }

    [Fact]
    public async Task BundleChangedWhileInTheBasket_SellsThePartsItHasWhenTheOrderIsMade()
    {
        await SeedAsync();
        await SaveSetAsync(_mug, _paidBook);

        var invoice = await CheckOutAsync(_set, beforeOrder: () => SaveSetAsync(_mug, _newBook));

        await PayAsync(invoice);
        (await GetFilesAsync(invoice)).ShouldBe([_newFile]);
    }

    [Fact]
    public async Task BundleWithoutADownload_ABookAddedLaterIsNotForTheOldBuyer()
    {
        await SeedAsync();
        await SaveSetAsync(_mug);
        var invoice = await CheckOutAsync(_set);
        await PayAsync(invoice);

        await SaveSetAsync(_mug, _newBook);

        IsPlainSuccess(await ResendAsync(invoice)).ShouldBeTrue();
        (await GetFilesAsync(invoice)).ShouldBeEmpty();
    }

    [Fact]
    public async Task ProductIsNoBundleAnyMore_TheBuyerStillGetsTheFileAndTheEmail()
    {
        (await _fixture.GetService<IEmailConfigurationService>().CreateAsync(new CreateEmailConfigurationParameters
        {
            Name = "Digital Delivery",
            Topic = Constants.EmailTopics.DigitalProductDelivered,
            TemplatePath = "/Views/Emails/DigitalDelivery.cshtml",
            ToExpression = "customer@example.com",
            SubjectExpression = "Your downloads are ready",
            Enabled = true
        })).Success.ShouldBeTrue();
        await SeedAsync();
        await SaveSetAsync(_mug, _paidBook);
        var invoice = await CheckOutAsync(_set);
        await _fixture.DbContext.Products.Where(p => p.Id == _set.Id).ExecuteUpdateAsync(s => s.SetProperty(p => p.IsBundle, false));

        await PayAsync(invoice);

        (await GetFilesAsync(invoice)).ShouldBe([_paidFile]);
        (await _fixture.DbContext.OutboundDeliveries.CountAsync(d => d.Topic == Constants.EmailTopics.DigitalProductDelivered)).ShouldBe(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LineWithoutARecord_KeepsTheFilesThatWereDelivered(bool stillHasADownload)
    {
        await SeedAsync();
        await SaveSetAsync(_mug, _paidBook);
        var invoice = await CheckOutAsync(_set);
        await RemoveRecordAsync(invoice);
        await PayAsync(invoice);
        (await GetFilesAsync(invoice)).ShouldBe([_paidFile], "the bundle still has the book that was sold");

        await SaveSetAsync(stillHasADownload ? [_mug, _newBook] : [_mug]);
        await _downloads.CreateDownloadLinksAsync(new CreateDownloadLinksParameters { InvoiceId = invoice.Id });
        (await GetFilesAsync(invoice)).ShouldBe([_paidFile]);

        IsPlainSuccess(await ResendAsync(invoice)).ShouldBeTrue();
        var link = (await _downloads.GetInvoiceDownloadsAsync(invoice.Id)).ShouldHaveSingleItem();
        (link.MediaId, link.MaxDownloads).ShouldBe((_paidFile, 3));
        (link.ExpiresUtc!.Value - DateTime.UtcNow).ShouldBe(TimeSpan.FromDays(5), TimeSpan.FromMinutes(2));
    }

    /// <summary>
    /// An order from before the parts of a bundle were delivered. The bundle is a digital product itself, so its own file was.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)] // Control: nothing was delivered yet
    public async Task OldOrder_BundleWithAFileOfItsOwn_StaffCanSendTheFileOfThePartToo(bool gotItsOwnFile)
    {
        await SeedAsync();
        await SaveSetAsync(_mug, _paidBook);
        var ownFile = Guid.NewGuid().ToString();
        await SetFilesAsync(_set, ownFile);
        var invoice = await CheckOutAsync(_set);
        await RemoveRecordAsync(invoice);
        await PayAsync(invoice);
        await _fixture.DbContext.DownloadLinks.Where(l => l.MediaId != ownFile || !gotItsOwnFile).ExecuteDeleteAsync();
        (await GetFilesAsync(invoice)).ShouldBe(gotItsOwnFile ? [ownFile] : []);

        IsPlainSuccess(await ResendAsync(invoice)).ShouldBeTrue();
        (await GetFilesAsync(invoice)).ShouldBe([ownFile, _paidFile], ignoreOrder: true);

        // The part is delivered now, so another book is not for this buyer. A new edition of the bundle's own file is.
        await SaveSetAsync(_mug, _newBook);
        var newEdition = Guid.NewGuid().ToString();
        await SetFilesAsync(_set, newEdition);
        await ResendAsync(invoice);
        var files = await GetFilesAsync(invoice);
        files.ShouldContain(newEdition);
        files.ShouldContain(_paidFile);
        files.ShouldNotContain(_newFile);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeletedDigitalProduct_TheBuyerKeepsTheFile(bool isInBundle)
    {
        await SeedAsync();
        await SaveSetAsync(_mug, _paidBook);
        var invoice = await CheckOutAsync(isInBundle ? _set : _paidBook);
        await PayAsync(invoice);
        (await GetFilesAsync(invoice)).ShouldBe([_paidFile]);

        await SaveSetAsync(_mug);
        await _fixture.DbContext.Products.Where(p => p.Id == _paidBook.Id).ExecuteDeleteAsync();
        await _fixture.DbContext.RootProducts.Where(r => r.Id == _paidBook.ProductRootId).ExecuteDeleteAsync();

        IsPlainSuccess(await ResendAsync(invoice)).ShouldBeTrue();
        (await GetFilesAsync(invoice)).ShouldBe([_paidFile]);
    }

    [Theory]
    [InlineData(true, false)] // Another file in its place, for example a new edition
    [InlineData(false, true)]
    public async Task ResendWithFewerFiles_SaysSo(bool isReplaced, bool isWarned)
    {
        await SeedAsync();
        await SaveSetAsync(_mug, _paidBook);
        var invoice = await CheckOutAsync(_set);
        await PayAsync(invoice);
        await SetFilesAsync(_paidBook, isReplaced ? [_newFile] : []);

        var result = await ResendAsync(invoice);

        IsPlainSuccess(result).ShouldBe(!isWarned);
        result.Messages.Any(m => m.ResultMessageType == ResultMessageType.Warning && m.Message!.Contains("1 file(s) less")).ShouldBe(isWarned);
        (await GetFilesAsync(invoice)).ShouldBe(isReplaced ? [_newFile] : []);
    }

    private async Task SetFilesAsync(Product product, params string[] files)
    {
        var root = await _fixture.DbContext.RootProducts.SingleAsync(r => r.Id == product.ProductRootId);
        root.IsDigitalProduct = true;
        root.SetDigitalFileIds([.. files]);
        _fixture.DbContext.Entry(root).Property(r => r.ExtendedData).IsModified = true;
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<Invoice> SellAsync(string route)
    {
        switch (route)
        {
            case "checkout":
                return await CheckOutAsync(_set);

            case "draft":
                var drafts = _fixture.GetService<IDraftOrderService>();
                var draft = await drafts.CreateAsync(new CreateDraftOrderDto
                {
                    CustomerEmail = "buyer@example.com",
                    CurrencyCode = "USD",
                    LineItems = [new CreateDraftOrderLineItemDto { ProductId = _set.Id, Name = "Set", UnitPrice = 30m, WarehouseId = _warehouse.Id }]
                });
                draft.Success.ShouldBeTrue(string.Join("; ", draft.Messages.Select(m => m.Message)));
                var converted = await drafts.ConvertToInvoiceAsync(new ConvertDraftOrderParameters { DraftOrderId = draft.ResultObject!.Id });
                converted.Success.ShouldBeTrue(string.Join("; ", converted.Messages.Select(m => m.Message)));
                return await LoadAsync(converted.ResultObject!.Id);

            default:
                var invoice = await CheckOutAsync(_mug);
                var edited = await _fixture.GetService<IInvoiceEditService>().EditInvoiceAsync(new EditInvoiceParameters
                {
                    InvoiceId = invoice.Id,
                    AuthorId = Guid.NewGuid(),
                    AuthorName = "Staff",
                    Request = new EditInvoiceDto
                    {
                        EditReason = "One more thing",
                        ProductsToAdd = [new AddProductToOrderDto { ProductId = _set.Id, Quantity = 1, WarehouseId = _warehouse.Id, ShippingOptionId = _delivery.Id }]
                    }
                });
                edited.Success.ShouldBeTrue(edited.ErrorMessage);
                return await LoadAsync(invoice.Id);
        }
    }

    private async Task<Invoice> CheckOutAsync(Product product, Func<Task>? beforeOrder = null)
    {
        var builder = _fixture.CreateDataBuilder();
        var basket = _checkout.CreateBasket("USD");
        basket.BillingAddress = builder.CreateTestAddress(email: "buyer@example.com", countryCode: "GB");
        basket.ShippingAddress = builder.CreateTestAddress(email: "buyer@example.com", countryCode: "GB");
        var loaded = await _fixture.DbContext.Products.AsNoTracking().Include(p => p.ProductRoot).SingleAsync(p => p.Id == product.Id);
        await _checkout.AddToBasketAsync(basket, _checkout.CreateLineItem(loaded), "GB");
        if (beforeOrder != null)
        {
            await beforeOrder();
        }

        var result = await _fixture.GetService<IInvoiceService>().CreateOrderFromBasketAsync(
            basket,
            new CheckoutSession { BasketId = basket.Id, BillingAddress = basket.BillingAddress, ShippingAddress = basket.ShippingAddress });
        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        return await LoadAsync(result.ResultObject!.Id);
    }

    private async Task PayAsync(Invoice invoice)
    {
        (await _fixture.GetService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "manual",
            TransactionId = $"txn-{Guid.NewGuid():N}",
            Amount = (await LoadAsync(invoice.Id)).Total
        })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    /// <summary>Makes the line one from before bundles were recorded, or from an import.</summary>
    private async Task RemoveRecordAsync(Invoice invoice)
    {
        var lineId = GetSetLine(invoice).Id;
        var line = await _fixture.DbContext.LineItems.SingleAsync(li => li.Id == lineId);
        line.ExtendedData = line.ExtendedData
            .Where(e => e.Key is not (Constants.ExtendedDataKeys.DigitalPartIds or Constants.ExtendedDataKeys.HasDigitalPart))
            .ToDictionary(e => e.Key, e => e.Value);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<Invoice> LoadAsync(Guid invoiceId)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        return await _fixture.DbContext.Invoices.AsNoTracking().Include(i => i.Orders)!.ThenInclude(o => o.LineItems).SingleAsync(i => i.Id == invoiceId);
    }

    private LineItem GetSetLine(Invoice invoice) =>
        invoice.Orders!.SelectMany(o => o.LineItems!).Single(li => li.ProductId == _set.Id);

    private Task<CrudResult<List<DownloadLink>>> ResendAsync(Invoice invoice) =>
        _downloads.RegenerateDownloadLinksAsync(new RegenerateDownloadLinksParameters { InvoiceId = invoice.Id });

    private static bool IsPlainSuccess(CrudResult<List<DownloadLink>> result) =>
        result.Messages.All(m => m.ResultMessageType == ResultMessageType.Success);

    private async Task<List<string>> GetFilesAsync(Invoice invoice) =>
        (await _downloads.GetInvoiceDownloadsAsync(invoice.Id)).Select(l => l.MediaId).ToList();

    private async Task SaveSetAsync(params Product[] parts)
    {
        await new BundleTestCatalog(_fixture).SaveBundleAsync(_set, parts.Select(p => (p, 1)).ToArray());
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task SeedAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var tax = builder.CreateTaxGroup("Zero", 0m);
        _warehouse = builder.CreateWarehouse("Main", "GB");
        builder.AddServiceRegion(_warehouse, "GB");
        _delivery = builder.CreateShippingOption("Standard", _warehouse, fixedCost: 0m);
        _mug = AddProduct("Mug");
        _set = AddProduct("Set");
        _paidBook = AddBook("Paid book", _paidFile);
        _newBook = AddBook("New book", _newFile);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        Product AddProduct(string name)
        {
            var root = builder.CreateProductRoot(name, tax);
            builder.AddWarehouseToProductRoot(root, _warehouse);
            var product = builder.CreateProduct(name, root, price: 10m);
            builder.CreateProductWarehouse(product, _warehouse, stock: 10);
            return product;
        }

        Product AddBook(string name, string file)
        {
            var root = builder.CreateProductRoot(name, tax);
            root.IsDigitalProduct = true;
            root.SetDigitalFileIds([file]);
            root.SetDownloadLinkExpiryDays(5);
            root.SetMaxDownloadsPerLink(3);
            builder.AddWarehouseToProductRoot(root, _warehouse);
            return builder.CreateProduct(name, root, price: 10m);
        }
    }
}
