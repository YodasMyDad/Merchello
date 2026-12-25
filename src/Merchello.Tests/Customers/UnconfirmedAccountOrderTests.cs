using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.DataSync;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Customers;

/// <summary>
/// Anybody can register somebody else's email address. An order that is matched to such an account by address only is
/// marked, and the account shows it after its holder proved that the address is theirs.
/// </summary>
[Collection("Integration Tests")]
public class UnconfirmedAccountOrderTests : IClassFixture<ServiceTestFixture>
{
    private const string Email = "jo@shop.example";
    private readonly ServiceTestFixture _fixture;
    private readonly ICheckoutService _checkout;
    private readonly IInvoiceService _invoices;
    private readonly FakeConfirmedAddresses _members = new();

    public UnconfirmedAccountOrderTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _checkout = fixture.GetService<ICheckoutService>();
        _invoices = fixture.GetService<IInvoiceService>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GuestOrder_IsHiddenUntilTheAddressIsConfirmed(bool isSignedIn)
    {
        var shop = await SeedAsync();

        var invoice = await CheckOutAsync(shop, isSignedIn);

        invoice.CustomerId.ShouldBe(shop.Customer.Id);
        (await IsHiddenAsync(invoice.Id)).ShouldBe(!isSignedIn);
        _members.IsConfirmed = true;
        (await IsHiddenAsync(invoice.Id)).ShouldBeFalse();
    }

    [Fact]
    public async Task GuestOrder_OfACustomerWithoutAnAccount_IsNotMarked()
    {
        var shop = await SeedAsync(hasAccount: false);

        var invoice = await CheckOutAsync(shop, isSignedIn: false);

        await using var db = _fixture.CreateDbContext();
        OrderPlacedWithoutAccount.IsMarked(await db.Invoices.SingleAsync(i => i.Id == invoice.Id)).ShouldBeFalse();
    }

    [Fact]
    public async Task OrderFromBeforeTheMark_StaysVisible()
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer(Email);
        customer.MemberKey = Guid.NewGuid();
        var invoice = builder.CreateInvoice(customer: customer);
        await builder.SaveChangesAsync();

        (await IsHiddenAsync(invoice.Id)).ShouldBeFalse();
    }

    [Fact]
    public async Task ShopperWhoSignsInBeforePaying_GetsAnInvoiceOfTheAccount()
    {
        var shop = await SeedAsync();
        var basket = await CreateBasketAsync(shop, isSignedIn: false);
        await _checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        var first = await CreateInvoiceAsync(basket);
        (await _invoices.GetUnpaidInvoiceForBasketAsync(basket.Id)).ShouldNotBeNull().Id.ShouldBe(first.Id);

        // Signs in.
        await using (var db = _fixture.CreateDbContext())
        {
            await db.Baskets.Where(b => b.Id == basket.Id).ExecuteUpdateAsync(s => s.SetProperty(b => b.CustomerId, shop.Customer.Id));
        }

        _fixture.DbContext.ChangeTracker.Clear();
        (await _invoices.GetUnpaidInvoiceForBasketAsync(basket.Id)).ShouldBeNull();
        basket.CustomerId = shop.Customer.Id;
        var second = await CreateInvoiceAsync(basket);
        (await IsHiddenAsync(first.Id)).ShouldBeTrue();
        (await IsHiddenAsync(second.Id)).ShouldBeFalse();
    }

    [Fact]
    public async Task OrderEnteredByStaff_IsHiddenUntilTheAddressIsConfirmed()
    {
        await SeedAsync();

        var created = await _invoices.CreateManualOrderAsync(
            new CreateManualOrderDto { BillingAddress = CreateAddressDto() }, authorId: null, authorName: "Staff");

        created.Success.ShouldBeTrue(created.ErrorMessage);
        (await IsHiddenAsync(created.Data!.InvoiceId!.Value)).ShouldBeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DraftOrder_IsHiddenUntilTheAddressIsConfirmed(bool staffChoseTheCustomer)
    {
        var shop = await SeedAsync();
        var drafts = _fixture.GetService<IDraftOrderService>();
        var draft = await drafts.CreateAsync(new CreateDraftOrderDto
        {
            CustomerId = staffChoseTheCustomer ? shop.Customer.Id : null,
            CustomerEmail = Email,
            CurrencyCode = await GetStoreCurrencyAsync(),
            BillingAddress = CreateAddressDto("accounts@shop.example"),
            ShippingSameAsBilling = true,
            LineItems =
            [
                new CreateDraftOrderLineItemDto
                {
                    ProductId = shop.Product.Id, WarehouseId = shop.Warehouse.Id, Sku = shop.Product.Sku, Name = "Widget", Quantity = 1, UnitPrice = 100m
                }
            ]
        });
        draft.Success.ShouldBeTrue(string.Join("; ", draft.Messages.Select(m => m.Message)));

        var converted = await drafts.ConvertToInvoiceAsync(new ConvertDraftOrderParameters { DraftOrderId = draft.ResultObject!.Id, PerformedBy = "Staff" });

        converted.Success.ShouldBeTrue(string.Join("; ", converted.Messages.Select(m => m.Message)));
        converted.ResultObject!.CustomerId.ShouldBe(shop.Customer.Id);
        (await IsHiddenAsync(converted.ResultObject.Id)).ShouldBeTrue();

        // Staff gave it to this customer, so the billing address may be another one.
        _members.IsConfirmed = true;
        (await IsHiddenAsync(converted.ResultObject.Id)).ShouldBeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ImportedOrder_IsHiddenOnlyWhenTheCustomerHasAnAccount(bool hasAccount)
    {
        var builder = _fixture.CreateDataBuilder();
        var source = builder.CreateCustomer(Email);
        source.MemberKey = hasAccount ? Guid.NewGuid() : null;
        var exported = builder.CreateInvoiceWithOrders();
        await builder.SaveChangesAsync();
        var number = exported.InvoiceNumber;
        var runner = new DataSyncTestRunner(_fixture);
        var csv = (await runner.ExportAsync(DataSyncEntityType.Orders)).Replace(number, "OLD-1");
        await using (var db = _fixture.CreateDbContext())
        {
            var exportedEmail = (await db.Customers.SingleAsync(c => c.Id == exported.CustomerId)).Email;
            csv = csv.Replace(exportedEmail, Email);
        }

        (await runner.ImportAsync(DataSyncEntityType.Orders, csv)).ItemsCreated.ShouldBe(1);

        await using var result = _fixture.CreateDbContext();
        var imported = await result.Invoices.SingleAsync(i => i.InvoiceNumber == "OLD-1");
        imported.CustomerId.ShouldBe(source.Id);
        (await IsHiddenAsync(imported.Id)).ShouldBe(hasAccount);
    }

    /// <summary>
    /// A new address on the customer, and its confirmation, prove nothing about the orders of the old one.
    /// </summary>
    [Fact]
    public async Task GuestOrder_StaysHiddenWhenTheAccountConfirmsAnotherAddress()
    {
        var shop = await SeedAsync();
        var invoice = await CheckOutAsync(shop, isSignedIn: false);
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Customers.SingleAsync(c => c.Id == shop.Customer.Id)).Email = "new@shop.example";
            await db.SaveChangesAsync();
        }

        _members.IsConfirmed = true;

        (await IsHiddenAsync(invoice.Id)).ShouldBeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OrderOfAMergedCustomer_IsShownToTheKeptAccountOnceItsAddressIsConfirmed(bool isConfirmed)
    {
        var shop = await SeedAsync();
        var invoice = await CheckOutAsync(shop, isSignedIn: false);
        var builder = _fixture.CreateDataBuilder();
        var kept = builder.CreateCustomer("kept@shop.example");
        kept.MemberKey = Guid.NewGuid();
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var merged = await _fixture.GetService<ICustomerMergeService>().MergeAsync(new MergeCustomersParameters
        {
            SourceCustomerId = shop.Customer.Id,
            TargetCustomerId = kept.Id,
            MemberKeyStrategy = MergeMemberKeyStrategy.KeepTarget
        });

        merged.Success.ShouldBeTrue(string.Join("; ", merged.Messages.Select(m => m.Message)));
        _fixture.DbContext.ChangeTracker.Clear();
        _members.IsConfirmed = isConfirmed;
        (await IsHiddenAsync(invoice.Id)).ShouldBe(!isConfirmed);
    }

    [Fact]
    public async Task GuestName_IsNotCopiedToAnotherPersonsAccount()
    {
        var shop = await SeedAsync(firstName: null);

        await CheckOutAsync(shop, isSignedIn: false);
        (await GetFirstNameAsync()).ShouldBeNull();

        await CheckOutAsync(shop, isSignedIn: true);
        (await GetFirstNameAsync()).ShouldBe("Jo");

        async Task<string?> GetFirstNameAsync()
        {
            await using var db = _fixture.CreateDbContext();
            return (await db.Customers.SingleAsync(c => c.Id == shop.Customer.Id)).FirstName;
        }
    }

    private async Task<bool> IsHiddenAsync(Guid invoiceId)
    {
        var visibility = new CustomerOrderVisibilityService(
            _fixture.CreateScopeProvider(),
            _fixture.GetService<ICustomerService>(),
            _members);
        await using var db = _fixture.CreateDbContext();
        var invoice = await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoiceId);
        var isHidden = await visibility.IsHiddenAsync(invoice);
        (await visibility.GetHiddenInvoiceIdsAsync(invoice.CustomerId)).Contains(invoiceId).ShouldBe(isHidden);
        return isHidden;
    }

    private async Task<Shop> SeedAsync(bool hasAccount = true, string? firstName = "Known")
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main", "GB");
        builder.AddServiceRegion(warehouse, "GB");
        builder.CreateShippingOption("Free", warehouse, fixedCost: 0m);
        var root = builder.CreateProductRoot("Widget", builder.CreateTaxGroup("VAT", 20m));
        var product = builder.CreateProduct("Widget", root, 100m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 10);
        var customer = builder.CreateCustomer(Email);
        customer.FirstName = firstName;
        customer.LastName = null;
        customer.MemberKey = hasAccount ? Guid.NewGuid() : null;
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return new Shop(customer, product, warehouse);
    }

    private async Task<Invoice> CheckOutAsync(Shop shop, bool isSignedIn) =>
        await CreateInvoiceAsync(await CreateBasketAsync(shop, isSignedIn));

    private async Task<Basket> CreateBasketAsync(Shop shop, bool isSignedIn)
    {
        var basket = _checkout.CreateBasket(await GetStoreCurrencyAsync());
        basket.CustomerId = isSignedIn ? shop.Customer.Id : null;
        basket.BillingAddress = CreateAddress();
        basket.ShippingAddress = CreateAddress();
        await _checkout.AddToBasketAsync(basket, _checkout.CreateLineItem(shop.Product, 1), "GB");
        await _checkout.CalculateBasketAsync(new CalculateBasketParameters { Basket = basket, CountryCode = "GB" });
        return basket;
    }

    private async Task<Invoice> CreateInvoiceAsync(Basket basket)
    {
        var result = await _invoices.CreateOrderFromBasketAsync(basket, new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = basket.BillingAddress,
            ShippingAddress = basket.ShippingAddress
        });
        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        _fixture.DbContext.ChangeTracker.Clear();
        return result.ResultObject!;
    }

    private async Task<string> GetStoreCurrencyAsync() =>
        (await _fixture.GetService<IMerchelloStoreSettingsService>().GetRuntimeSettingsAsync()).Merchello.StoreCurrencyCode;

    private static Address CreateAddress() => new()
    {
        Name = "Jo Buyer",
        Email = Email,
        AddressOne = "1 High Street",
        TownCity = "London",
        PostalCode = "N1 1AA",
        Country = "United Kingdom",
        CountryCode = "GB"
    };

    private static AddressDto CreateAddressDto(string email = Email) => new()
    {
        Name = "Jo Buyer",
        Email = email,
        AddressOne = "1 High Street",
        TownCity = "London",
        PostalCode = "N1 1AA",
        CountryCode = "GB"
    };

    private sealed record Shop(Customer Customer, Product Product, Warehouse Warehouse);
}
