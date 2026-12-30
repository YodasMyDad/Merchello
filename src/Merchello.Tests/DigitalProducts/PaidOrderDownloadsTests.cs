using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.DigitalProducts.Extensions;
using Merchello.Core.DigitalProducts.Models;
using Merchello.Core.DigitalProducts.Services.Interfaces;
using Merchello.Core.DigitalProducts.Services.Parameters;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Email.Services.Parameters;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Models;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DigitalProducts;

/// <summary>
/// A paid order that has downloads together with something else, and one whose downloads staff change.
/// </summary>
[Collection("Integration Tests")]
public class PaidOrderDownloadsTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IDigitalProductService _downloads;
    private Product _firstBook = null!;
    private Product _secondBook = null!;
    private Product _mug = null!;
    private Warehouse _warehouse = null!;
    private ShippingOption _shipping = null!;
    private Invoice _invoice = null!;

    public PaidOrderDownloadsTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _downloads = fixture.GetService<IDigitalProductService>();
    }

    /// <summary>Staff gave the customer the wrong book. The right one costs the same, so no payment follows.</summary>
    [Fact]
    public async Task SwappedBook_NewOneCanBeDownloaded_OldOneNoLonger_OneEmail()
    {
        await SeedAsync();
        await PayAsync();
        var before = (await GetLinksAsync()).ShouldHaveSingleItem();
        (await CountEmailsAsync()).ShouldBe(1);

        await EditAsync(remove: "First book", add: _secondBook);

        var after = (await GetLinksAsync()).ShouldHaveSingleItem();
        after.LineItemId.ShouldBe(await GetLineIdAsync("Second book"));
        (await ValidateAsync(before)).ShouldBeFalse();
        (await ValidateAsync(after)).ShouldBeTrue();
        (await CountEmailsAsync()).ShouldBe(2);
        (await GetOrderAsync()).Status.ShouldNotBe(OrderStatus.Completed);
    }

    [Fact]
    public async Task AddedAndRemovedBooks_EachChangeCounts()
    {
        await SeedAsync();
        await PayAsync();

        // The mug goes and the book takes its place, so the total stays the same
        await EditAsync(remove: "Mug", add: _secondBook);
        (await GetLinksAsync()).Count.ShouldBe(2);
        (await CountEmailsAsync()).ShouldBe(2);

        await EditAsync(remove: "First book");
        (await GetLinksAsync()).ShouldHaveSingleItem().LineItemId.ShouldBe(await GetLineIdAsync("Second book"));
        (await CountEmailsAsync()).ShouldBe(2);
    }

    /// <summary>The customer has what they bought. A file that the shop added to the book since then is not part of the edit.</summary>
    [Fact]
    public async Task OtherEdit_LeavesTheDownloadsAlone()
    {
        await SeedAsync();
        await PayAsync();
        var before = (await GetLinksAsync()).ShouldHaveSingleItem();
        await using (var db = _fixture.CreateDbContext())
        {
            var root = await db.RootProducts.SingleAsync(r => r.Id == _firstBook.ProductRootId);
            root.SetDigitalFileIds([.. root.GetDigitalFileIds(), Guid.NewGuid().ToString()]);
            await db.SaveChangesAsync();
        }

        await EditAsync(remove: "Mug");

        (await GetLinksAsync()).ShouldHaveSingleItem().Id.ShouldBe(before.Id);
        (await CountEmailsAsync()).ShouldBe(1);
        (await GetOrderAsync()).Status.ShouldNotBe(OrderStatus.Completed);
    }

    /// <summary>
    /// An order from the old shop was paid there, and the customer has the book. Only what staff add now is delivered.
    /// </summary>
    [Fact]
    public async Task PaidOrderThatNeverHadLinks_OnlyGetsThemForAnAddedBook()
    {
        await SeedAsync();
        await using (var db = _fixture.CreateDbContext())
        {
            db.Payments.Add(new Payment
            {
                InvoiceId = _invoice.Id,
                Amount = _invoice.Total,
                CurrencyCode = _invoice.CurrencyCode,
                PaymentType = PaymentType.Payment,
                PaymentSuccess = true,
                CaptureStatus = PaymentCaptureStatus.Captured,
                PaymentProviderAlias = "manual"
            });
            await db.SaveChangesAsync();
        }

        await EditAsync(remove: "Mug");
        (await GetLinksAsync()).ShouldBeEmpty();
        (await CountEmailsAsync()).ShouldBe(0);

        await EditAsync(add: _secondBook);
        (await GetLinksAsync()).ShouldHaveSingleItem().LineItemId.ShouldBe(await GetLineIdAsync("Second book"));
        (await CountEmailsAsync()).ShouldBe(1);
    }

    /// <summary>The new book costs more. The old one is off the order now, and the new one comes with the rest of the money.</summary>
    [Fact]
    public async Task DearerBook_IsDeliveredWhenTheRestIsPaid()
    {
        await SeedAsync(secondBookPrice: 40m);
        await PayAsync();

        await EditAsync(remove: "First book", add: _secondBook);
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == _invoice.Id)).Total.ShouldBe(65m);
        }

        (await GetLinksAsync()).ShouldBeEmpty();
        (await CountEmailsAsync()).ShouldBe(1);

        await PayAsync(15m);
        (await GetLinksAsync()).ShouldHaveSingleItem().LineItemId.ShouldBe(await GetLineIdAsync("Second book"));
        (await CountEmailsAsync()).ShouldBe(2);
    }

    [Fact]
    public async Task OrderOnHold_NewBookComesWhenTheHoldEnds()
    {
        await SeedAsync();
        await PayAsync();
        await SetStatusAsync(OrderStatus.OnHold);

        await EditAsync(remove: "First book", add: _secondBook);
        (await GetLinksAsync()).ShouldBeEmpty();
        (await CountEmailsAsync()).ShouldBe(1);

        await SetStatusAsync(OrderStatus.ReadyToFulfill);
        (await GetLinksAsync()).ShouldHaveSingleItem().LineItemId.ShouldBe(await GetLineIdAsync("Second book"));
        (await CountEmailsAsync()).ShouldBe(2);
    }

    /// <summary>
    /// A typed-in item has no product that says whether it has to be sent. Only its own mark does, and without one it counts
    /// as something to send.
    /// </summary>
    [Theory]
    [InlineData(null, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task BookWithTypedInItem_IsOnlyCompletedWhenNothingHasToBeSent(bool? isPhysical, bool isCompleted)
    {
        await SeedAsync(hasMug: false, addLines: (data, order) =>
        {
            var line = data.CreateLineItem(order, null, name: "Signed print", quantity: 1, amount: 40m, taxRate: 0m);
            line.LineItemType = LineItemType.Custom;
            if (isPhysical is { } value)
            {
                line.ExtendedData[Constants.ExtendedDataKeys.IsPhysicalProduct] = value;
            }
        });

        await PayAsync();

        (await GetLinksAsync()).Count.ShouldBe(1);
        (await GetOrderAsync()).Status.ShouldBe(isCompleted ? OrderStatus.Completed : OrderStatus.Pending);
    }

    /// <summary>An add-on is part of its product, so the licence of a download is not something to send.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task BookWithAddOn_FollowsTheProductOfTheAddOn(bool belongsToTheBook, bool isCompleted)
    {
        await SeedAsync(hasMug: false, addLines: (data, order) =>
        {
            var addOn = data.CreateLineItem(order, null, name: "Licence: Company", quantity: 1, amount: 40m, taxRate: 0m);
            addOn.LineItemType = LineItemType.Addon;
            if (belongsToTheBook)
            {
                addOn.ExtendedData[Constants.ExtendedDataKeys.ParentLineItemId] =
                    order.LineItems!.First(l => l.Name == "First book").Id.ToString();
            }
        });

        await PayAsync();

        (await GetOrderAsync()).Status.ShouldBe(isCompleted ? OrderStatus.Completed : OrderStatus.Pending);
    }

    [Fact]
    public async Task DraftWithBookAndTypedInItem_StaysOpenWhenItIsPaid()
    {
        await SeedAsync();
        var drafts = _fixture.GetService<IDraftOrderService>();
        var draft = (await drafts.CreateAsync(new CreateDraftOrderDto
        {
            CustomerEmail = "reader@example.com",
            CurrencyCode = _invoice.CurrencyCode,
            BillingAddress = Address(),
            ShippingSameAsBilling = true,
            SelectedShippingOptionId = _shipping.Id,
            ReserveInventory = false,
            LineItems =
            [
                new CreateDraftOrderLineItemDto { ProductId = _firstBook.Id, WarehouseId = _warehouse.Id, Name = "First book", UnitPrice = 25m, IsTaxable = false },
                new CreateDraftOrderLineItemDto
                {
                    WarehouseId = _warehouse.Id, Name = "Printed copy", UnitPrice = 40m, IsTaxable = false, LineItemType = LineItemType.Custom
                }
            ]
        })).ResultObject.ShouldNotBeNull();
        var converted = await drafts.ConvertToInvoiceAsync(new ConvertDraftOrderParameters { DraftOrderId = draft.Id });
        converted.Success.ShouldBeTrue(string.Join(" ", converted.Messages.Select(m => m.Message)));
        await using (var db = _fixture.CreateDbContext())
        {
            _invoice = await db.Invoices.AsNoTracking().OrderByDescending(i => i.DateCreated).FirstAsync(i => i.Id != _invoice.Id);
        }

        await PayAsync();

        (await GetLinksAsync()).Count.ShouldBe(1);
        (await GetOrdersAsync()).ShouldAllBe(o => o.Status != OrderStatus.Completed);

        static AddressDto Address() => new()
        {
            Name = "Reader", AddressOne = "1 High Street", TownCity = "London", PostalCode = "SW1A 1AA", CountryCode = "GB", Email = "reader@example.com"
        };
    }

    private async Task SeedAsync(
        bool hasMug = true,
        decimal secondBookPrice = 25m,
        Action<TestDataBuilder, Order>? addLines = null)
    {
        (await _fixture.GetService<IEmailConfigurationService>().CreateAsync(new CreateEmailConfigurationParameters
        {
            Name = "Delivery",
            Topic = Constants.EmailTopics.DigitalProductDelivered,
            TemplatePath = "/Views/Emails/DigitalDelivery.cshtml",
            ToExpression = "reader@example.com",
            SubjectExpression = "Your downloads are ready",
            Enabled = true
        })).Success.ShouldBeTrue();

        var data = _fixture.CreateDataBuilder();
        var noTax = data.CreateTaxGroup("None", 0m);
        _warehouse = data.CreateWarehouse("Main", "GB");
        data.AddServiceRegion(_warehouse, "GB");
        _shipping = data.CreateShippingOption("Standard", _warehouse, fixedCost: 0m);
        _firstBook = CreateBook("First book", 25m);
        _secondBook = CreateBook("Second book", secondBookPrice);
        var mugRoot = data.CreateProductRoot("Mug", noTax);
        _mug = data.CreateProduct("Mug", mugRoot, price: 25m);
        data.AddWarehouseToProductRoot(mugRoot, _warehouse);
        data.CreateProductWarehouse(_mug, _warehouse, stock: 10, reservedStock: 1);

        _invoice = data.CreateInvoice(customer: data.CreateCustomer("reader@example.com"));
        var order = data.CreateOrder(_invoice, _warehouse, _shipping, OrderStatus.Pending);
        data.CreateLineItem(order, product: _firstBook, name: "First book", quantity: 1, amount: 25m, taxRate: 0m);
        if (hasMug)
        {
            data.CreateLineItem(order, product: _mug, name: "Mug", quantity: 1, amount: 25m, taxRate: 0m);
        }

        addLines?.Invoke(data, order);
        _invoice.SubTotal = _invoice.AdjustedSubTotal = _invoice.Total = order.LineItems!.Distinct().Sum(l => l.Amount * l.Quantity);
        _invoice.Tax = 0m;
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        Product CreateBook(string name, decimal price)
        {
            var root = data.CreateProductRoot(name, noTax);
            root.IsDigitalProduct = true;
            root.SetDigitalDeliveryMethod(DigitalDeliveryMethod.InstantDownload);
            root.SetDigitalFileIds([Guid.NewGuid().ToString()]);
            data.AddWarehouseToProductRoot(root, _warehouse);
            return data.CreateProduct(name, root, price: price);
        }
    }

    private async Task PayAsync(decimal? amount = null)
    {
        var payment = await _fixture.GetService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = _invoice.Id,
            ProviderAlias = "manual",
            TransactionId = $"txn-{Guid.NewGuid():N}",
            Amount = amount ?? _invoice.Total
        });
        payment.Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task EditAsync(string? remove = null, Product? add = null)
    {
        var edit = await _fixture.GetService<IInvoiceEditService>().EditInvoiceAsync(new EditInvoiceParameters
        {
            InvoiceId = _invoice.Id,
            AuthorId = Guid.NewGuid(),
            AuthorName = "Staff",
            Request = new EditInvoiceDto
            {
                EditReason = "Wrong item",
                RemovedLineItems = remove == null ? [] : [new RemoveLineItemDto { Id = await GetLineIdAsync(remove) }],
                ProductsToAdd = add == null
                    ? []
                    : [new AddProductToOrderDto { ProductId = add.Id, WarehouseId = _warehouse.Id, ShippingOptionId = _shipping.Id }]
            }
        });
        edit.Success.ShouldBeTrue(edit.ErrorMessage);
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task SetStatusAsync(OrderStatus status)
    {
        var changed = await _fixture.GetService<IInvoiceService>().UpdateOrderStatusAsync(
            new UpdateOrderStatusParameters { OrderId = (await GetOrderAsync()).Id, NewStatus = status });
        changed.Success.ShouldBeTrue(string.Join(" ", changed.Messages.Select(m => m.Message)));
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<List<Order>> GetOrdersAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Orders.AsNoTracking().Include(o => o.LineItems).Where(o => o.InvoiceId == _invoice.Id).ToListAsync();
    }

    private async Task<Order> GetOrderAsync() => (await GetOrdersAsync()).First(o => o.Status != OrderStatus.Cancelled);

    private async Task<Guid> GetLineIdAsync(string name) =>
        (await GetOrdersAsync()).SelectMany(o => o.LineItems!).Single(l => l.Name == name).Id;

    private Task<List<DownloadLink>> GetLinksAsync() => _downloads.GetInvoiceDownloadsAsync(_invoice.Id);

    private async Task<bool> ValidateAsync(DownloadLink link) => (await _downloads.ValidateDownloadTokenAsync(
        new ValidateDownloadTokenParameters { Token = link.Token, CustomerId = _invoice.CustomerId })).Success;

    private async Task<int> CountEmailsAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.OutboundDeliveries.CountAsync(d => d.EntityId == _invoice.Id && d.Topic == Constants.EmailTopics.DigitalProductDelivered);
    }
}
