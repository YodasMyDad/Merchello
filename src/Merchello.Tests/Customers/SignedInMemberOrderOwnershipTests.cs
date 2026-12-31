using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Models;
using Merchello.Core.Locality.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Customers;

/// <summary>
/// An order belongs to the member who is signed in, whatever email they type at checkout. Typing somebody else's email
/// never gives a shopper that customer's tax exemption.
/// </summary>
[Collection("Integration Tests")]
public class SignedInMemberOrderOwnershipTests : IClassFixture<ServiceTestFixture>
{
    private const string AccountEmail = "accounts@acme.example";
    private readonly ServiceTestFixture _fixture;
    private readonly ICheckoutService _checkout;
    private readonly IInvoiceService _invoices;

    public SignedInMemberOrderOwnershipTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _checkout = fixture.GetService<ICheckoutService>();
        _invoices = fixture.GetService<IInvoiceService>();
    }

    [Theory]
    [InlineData("jo@acme.example")]
    [InlineData(AccountEmail)]
    public async Task ExemptMember_KeepsExemptionAndOrder_WhateverEmailIsTyped(string typedEmail)
    {
        var (customer, basket) = await SeedAsync(typedEmail, isSignedIn: true);
        var quotedTotal = basket.Total;

        var invoice = await CreateInvoiceAsync(basket);

        quotedTotal.ShouldBe(100m);
        invoice.Total.ShouldBe(100m);
        invoice.Tax.ShouldBe(0m);
        invoice.CustomerId.ShouldBe(customer.Id);
        basket.CustomerId.ShouldBe(customer.Id);
        await using var db = _fixture.CreateDbContext();
        (await db.Customers.CountAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task ExemptMember_WhoTypesAnotherCustomersEmail_StillOwnsTheOrder()
    {
        var (customer, basket) = await SeedAsync("other@shop.example", isSignedIn: true, otherCustomerEmail: "other@shop.example");

        var invoice = await CreateInvoiceAsync(basket);

        invoice.CustomerId.ShouldBe(customer.Id);
        invoice.Total.ShouldBe(100m);
    }

    [Fact]
    public async Task TaxableMember_WhoTypesAnExemptCustomersEmail_PaysTax()
    {
        var (customer, basket) = await SeedAsync("exempt@shop.example", isSignedIn: true, isExempt: false, otherCustomerEmail: "exempt@shop.example");

        var invoice = await CreateInvoiceAsync(basket);

        invoice.CustomerId.ShouldBe(customer.Id);
        invoice.Total.ShouldBe(120m);
    }

    [Fact]
    public async Task Guest_WhoTypesAnExemptMembersEmail_PaysTax_HoweverOftenTheyTry()
    {
        var (_, basket) = await SeedAsync(AccountEmail, isSignedIn: false);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            (await CreateInvoiceAsync(basket)).Total.ShouldBe(120m);
            basket.CustomerId.ShouldBeNull();
            await _checkout.CalculateBasketAsync(new CalculateBasketParameters { Basket = basket, CountryCode = "GB" });
            basket.Total.ShouldBe(120m);
        }
    }

    [Theory]
    [InlineData(false, false)] // no login is linked to the customer
    [InlineData(true, true)]   // the customer was erased
    public async Task CustomerWithoutAUsableLogin_IsMatchedByEmail_AndPaysTax(bool hasLogin, bool isAnonymized)
    {
        var (customer, basket) = await SeedAsync("jo@acme.example", isSignedIn: true, hasLogin: hasLogin, isAnonymized: isAnonymized);

        var invoice = await CreateInvoiceAsync(basket);

        invoice.CustomerId.ShouldNotBe(customer.Id);
        invoice.Tax.ShouldBe(20m);
    }

    [Fact]
    public async Task GuestOnlyCheckout_IgnoresTheSignedInMember()
    {
        var settings = (await _fixture.GetService<IMerchelloStoreSettingsService>().GetRuntimeSettingsAsync()).Checkout;
        var previous = settings.GuestCheckoutPolicy;
        try
        {
            settings.GuestCheckoutPolicy = GuestCheckoutPolicy.GuestOnly;
            var (customer, basket) = await SeedAsync("jo@acme.example", isSignedIn: true);

            var invoice = await CreateInvoiceAsync(basket);

            invoice.CustomerId.ShouldNotBe(customer.Id);
            invoice.Tax.ShouldBe(20m);
        }
        finally
        {
            settings.GuestCheckoutPolicy = previous;
        }
    }

    private async Task<(Customer Customer, Basket Basket)> SeedAsync(
        string typedEmail,
        bool isSignedIn,
        bool isExempt = true,
        bool hasLogin = true,
        bool isAnonymized = false,
        string? otherCustomerEmail = null)
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main", "GB");
        builder.AddServiceRegion(warehouse, "GB");
        builder.CreateShippingOption("Free", warehouse, fixedCost: 0m);
        var root = builder.CreateProductRoot("Widget", builder.CreateTaxGroup("VAT", 20m));
        var product = builder.CreateProduct("Widget", root, 100m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 10);
        var customer = builder.CreateCustomer(AccountEmail);
        customer.MemberKey = hasLogin ? Guid.NewGuid() : null;
        customer.TaxExempt = isExempt;
        customer.IsAnonymized = isAnonymized;
        if (otherCustomerEmail != null)
        {
            var other = builder.CreateCustomer(otherCustomerEmail);
            other.MemberKey = Guid.NewGuid();
            other.TaxExempt = !isExempt;
        }

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var storeCurrency = (await _fixture.GetService<IMerchelloStoreSettingsService>().GetRuntimeSettingsAsync()).Merchello.StoreCurrencyCode;
        var basket = _checkout.CreateBasket(storeCurrency);
        basket.CustomerId = isSignedIn ? customer.Id : null;
        basket.BillingAddress = CreateAddress(typedEmail);
        basket.ShippingAddress = CreateAddress(typedEmail);
        await _checkout.AddToBasketAsync(basket, _checkout.CreateLineItem(product, 1), "GB");
        await _checkout.CalculateBasketAsync(new CalculateBasketParameters { Basket = basket, CountryCode = "GB" });
        return (customer, basket);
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

    private static Address CreateAddress(string email) => new()
    {
        Name = "Jo Buyer",
        Email = email,
        AddressOne = "1 High Street",
        TownCity = "London",
        PostalCode = "N1 1AA",
        Country = "United Kingdom",
        CountryCode = "GB"
    };
}
