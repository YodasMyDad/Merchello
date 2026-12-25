using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.Payments.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Discounts;

/// <summary>
/// A pooled code whose last use sits on the shopper's own unpaid invoice stays valid for that basket, and for no other.
/// </summary>
[Collection("Integration Tests")]
public class PooledCodeHeldByOwnInvoiceTests : IClassFixture<ServiceTestFixture>
{
    private const string PoolCode = "THREEUSES";

    private readonly ServiceTestFixture _fixture;

    public PooledCodeHeldByOwnInvoiceTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task LastUseOnOwnUnpaidInvoice_CanBeUsedAgainByThatBasketOnly(int maxRedemptions)
    {
        var product = await SeedPoolAsync(maxRedemptions, alreadyRedeemed: maxRedemptions - 1);
        var (basket, session) = await CreateBasketWithCodeAsync("own@example.com", product);
        var first = await CreateInvoiceAsync(basket, session);
        (await LoadPoolCodeAsync()).RedemptionCount.ShouldBe(maxRedemptions);

        var discounts = _fixture.GetService<IDiscountService>();
        (await discounts.GetByCodeAsync(PoolCode, basket.Id)).ShouldNotBeNull();
        (await discounts.GetByCodeAsync(PoolCode, Guid.NewGuid())).ShouldBeNull();
        (await discounts.GetByCodeAsync(PoolCode)).ShouldBeNull();

        // Going back and forward in checkout makes a new invoice for the same basket; the discount stays on it
        basket.DateUpdated = DateTime.UtcNow.AddMinutes(1);
        await _fixture.GetService<ICheckoutService>().SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        var second = await CreateInvoiceAsync(basket, session);

        second.Id.ShouldNotBe(first.Id);
        second.Discount.ShouldBe(10m);
        (await LoadPoolCodeAsync()).RedemptionCount.ShouldBe(maxRedemptions);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task LastUseOnOwnPaidInvoice_IsSpent(int maxRedemptions)
    {
        var product = await SeedPoolAsync(maxRedemptions, alreadyRedeemed: maxRedemptions - 1);
        var (basket, session) = await CreateBasketWithCodeAsync("paid@example.com", product);
        var invoice = await CreateInvoiceAsync(basket, session);
        _fixture.DbContext.Payments.Add(new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            Amount = invoice.Total,
            CurrencyCode = invoice.CurrencyCode,
            PaymentSuccess = true,
            PaymentType = PaymentType.Payment,
            DateCreated = DateTime.UtcNow
        });
        await _fixture.DbContext.SaveChangesAsync();

        (await _fixture.GetService<IDiscountService>().GetByCodeAsync(PoolCode, basket.Id)).ShouldBeNull();
    }

    [Fact]
    public async Task LastUseOnOwnCancelledInvoice_GoesToWhoeverIsFirst()
    {
        var product = await SeedPoolAsync(maxRedemptions: 2, alreadyRedeemed: 1);
        var (basket, session) = await CreateBasketWithCodeAsync("cancelled@example.com", product);
        var invoice = await CreateInvoiceAsync(basket, session);
        (await _fixture.GetService<IInvoiceService>().CancelInvoiceAsync(
            new CancelInvoiceParameters { InvoiceId = invoice.Id, Reason = "Test" })).Success.ShouldBeTrue();

        var (other, otherSession) = await CreateBasketWithCodeAsync("other@example.com", product);
        await CreateInvoiceAsync(other, otherSession);

        // The cancelled invoice gave its use back, so it cannot count as a second one for the first basket
        var discounts = _fixture.GetService<IDiscountService>();
        (await discounts.GetByCodeAsync(PoolCode, basket.Id)).ShouldBeNull();
        (await discounts.GetByCodeAsync(PoolCode, other.Id)).ShouldNotBeNull();
    }

    [Fact]
    public async Task OwnUnpaidInvoiceBesideOverRedeemedCode_IsRefused()
    {
        // Staff lowered the limit after the code was used: the own use alone does not make room
        var product = await SeedPoolAsync(maxRedemptions: 3, alreadyRedeemed: 2);
        var (basket, session) = await CreateBasketWithCodeAsync("limit@example.com", product);
        await CreateInvoiceAsync(basket, session);
        await _fixture.DbContext.DiscountCouponCodes.ExecuteUpdateAsync(s => s.SetProperty(c => c.MaxRedemptions, 2));

        (await _fixture.GetService<IDiscountService>().GetByCodeAsync(PoolCode, basket.Id)).ShouldBeNull();
    }

    [Fact]
    public async Task TwoShoppersAtOnce_OnlyOneGetsTheLastUse()
    {
        var product = await SeedPoolAsync(maxRedemptions: 3, alreadyRedeemed: 2);
        var (basketA, sessionA) = await CreateBasketWithCodeAsync("race-a@example.com", product);
        var (basketB, sessionB) = await CreateBasketWithCodeAsync("race-b@example.com", product);

        // Two web requests: each has its own services and its own ambient database scope
        async Task<CrudResult<Invoice>> PlaceAsync(Basket basket, CheckoutSession session)
        {
            using var request = _fixture.CreateScope();
            return await request.ServiceProvider.GetRequiredService<IInvoiceService>()
                .CreateOrderFromBasketAsync(basket, session);
        }

        var results = await Task.WhenAll(
            Task.Run(() => PlaceAsync(basketA, sessionA)),
            Task.Run(() => PlaceAsync(basketB, sessionB)));

        results.Count(r => r.Success && r.ResultObject!.Discount == 10m).ShouldBe(1);
        (await LoadPoolCodeAsync()).RedemptionCount.ShouldBe(3);
        (await _fixture.DbContext.DiscountUsages.AsNoTracking().CountAsync()).ShouldBe(1);
    }

    private async Task<Product> SeedPoolAsync(int maxRedemptions, int alreadyRedeemed)
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("WH", "GB");
        builder.AddServiceRegion(warehouse, "GB");
        builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var root = builder.CreateProductRoot("Sneaker", builder.CreateTaxGroup("Zero", 0m));
        var product = builder.CreateProduct("Sneaker 10", root, 100m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 50, trackStock: true);
        await builder.SaveChangesAsync();

        var discounts = _fixture.GetService<IDiscountService>();
        var created = await discounts.CreateAsync(new CreateDiscountParameters
        {
            Name = "Pool",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Code,
            Code = "POOLROOT",
            IsBulkCodePool = true,
            ValueType = DiscountValueType.FixedAmount,
            Value = 10m,
            StartsAt = DateTime.UtcNow.AddHours(-1)
        });
        created.Success.ShouldBeTrue();
        await discounts.ActivateAsync(created.ResultObject!.Id);

        _fixture.DbContext.DiscountCouponCodes.Add(new DiscountCouponCode
        {
            Id = Guid.NewGuid(),
            DiscountId = created.ResultObject.Id,
            Code = PoolCode,
            MaxRedemptions = maxRedemptions,
            RedemptionCount = alreadyRedeemed,
            DateCreated = DateTime.UtcNow
        });
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return product;
    }

    private async Task<(Basket Basket, CheckoutSession Session)> CreateBasketWithCodeAsync(string email, Product product)
    {
        var checkout = _fixture.GetService<ICheckoutService>();
        var address = _fixture.CreateDataBuilder().CreateTestAddress(email: email, countryCode: "GB");
        var basket = checkout.CreateBasket("GBP", "£");
        basket.BillingAddress = address;
        basket.ShippingAddress = address;
        basket.LineItems.Add(checkout.CreateLineItem(product, 1));
        await checkout.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket, CountryCode = "GB", ShippingAmountOverride = 0m
        });
        await checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });

        var initialized = await checkout.InitializeCheckoutAsync(new InitializeCheckoutParameters
        {
            Basket = basket, CountryCode = "GB", AutoSelectShipping = true, Email = email
        });
        initialized.Success.ShouldBeTrue();
        basket = initialized.ResultObject!.Basket;

        var applied = await _fixture.GetService<ICheckoutDiscountService>().ApplyDiscountCodeAsync(basket, PoolCode, "GB");
        applied.Success.ShouldBeTrue(string.Join("; ", applied.Messages.Select(m => m.Message)));
        await checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });

        var group = initialized.ResultObject.GroupingResult.Groups.First();
        return (basket, new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = basket.BillingAddress,
            ShippingAddress = basket.ShippingAddress,
            SelectedShippingOptions = new Dictionary<Guid, string>
            {
                [group.GroupId] = group.AvailableShippingOptions.First().SelectionKey
            }
        });
    }

    private async Task<Invoice> CreateInvoiceAsync(Basket basket, CheckoutSession session)
    {
        var created = await _fixture.GetService<IInvoiceService>().CreateOrderFromBasketAsync(basket, session);
        created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(m => m.Message)));
        _fixture.DbContext.ChangeTracker.Clear();
        return created.ResultObject!;
    }

    private Task<DiscountCouponCode> LoadPoolCodeAsync()
    {
        _fixture.DbContext.ChangeTracker.Clear();
        return _fixture.DbContext.DiscountCouponCodes.AsNoTracking().SingleAsync(c => c.Code == PoolCode);
    }
}
