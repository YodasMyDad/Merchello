using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// A bank or redirect payment can take days to confirm. Checking out again must not cancel the invoice it is for,
/// and abandoned invoices must still be cleared.
/// </summary>
[Collection("Integration Tests")]
public class InFlightPaymentProtectionTests : IClassFixture<ServiceTestFixture>
{
    private const string Email = "bank@example.com";

    private readonly ServiceTestFixture _fixture;
    private readonly ICheckoutService _checkout;
    private readonly ICheckoutSessionService _sessions;
    private readonly IInvoiceService _invoices;
    private readonly IPaymentService _payments;

    public InFlightPaymentProtectionTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _fixture.MockHttpContext.ClearSession();
        _checkout = fixture.GetService<ICheckoutService>();
        _sessions = fixture.GetService<ICheckoutSessionService>();
        _invoices = fixture.GetService<IInvoiceService>();
        _payments = fixture.GetService<IPaymentService>();
    }

    [Theory]
    [InlineData(true, 50)]
    [InlineData(true, 1)]
    [InlineData(false, 50)]
    [InlineData(false, 1)]
    public async Task CheckingOutAgain_KeepsAnInvoiceWhosePaymentIsInFlight(bool isInFlight, int stock)
    {
        var (basket, session) = await SeedCheckoutAsync(stock);
        var first = await CheckOutAsync(basket, session);
        if (isInFlight)
        {
            await _payments.MarkInvoicePendingPaymentAsync(first.Id, "stripe", "pi_bank_1");
        }

        var retry = await ChangeAndCheckOutAgainAsync(basket, session);

        retry.Success.ShouldBe(!isInFlight);
        var stored = await LoadAsync(first.Id);
        stored.IsCancelled.ShouldBe(!isInFlight);
        if (!isInFlight)
        {
            return;
        }

        retry.Messages.ShouldContain(m => m.Message!.Contains("still being processed"));
        var settled = await RecordAsync(first, "pi_bank_1");
        settled.Success.ShouldBeTrue();
        (await LoadAsync(first.Id)).Orders!.ShouldAllBe(o => o.Status != OrderStatus.OnHold && o.Status != OrderStatus.Cancelled);
    }

    [Fact]
    public async Task CheckingOutAgain_IsAllowedOnceThePaymentFailed()
    {
        var (basket, session) = await SeedCheckoutAsync(stock: 5);
        var first = await CheckOutAsync(basket, session);
        await _payments.MarkInvoicePendingPaymentAsync(first.Id, "stripe", "pi_bank_1");
        (await _payments.RecordPaymentFailureAsync(new RecordPaymentFailureParameters
        {
            InvoiceId = first.Id,
            ProviderAlias = "stripe",
            TransactionId = "pi_bank_1",
            Reason = "Declined"
        })).Success.ShouldBeTrue();

        (await ChangeAndCheckOutAgainAsync(basket, session)).Success.ShouldBeTrue();

        (await LoadAsync(first.Id)).IsCancelled.ShouldBeTrue();
    }

    [Fact]
    public async Task CheckingOutAgain_IsAllowedOnceThePendingWindowHasPassed()
    {
        var (basket, session) = await SeedCheckoutAsync(stock: 5);
        var first = await CheckOutAsync(basket, session);
        await _invoices.UpdateExtendedDataPropertyAsync(
            first.Id,
            Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc,
            DateTime.UtcNow.AddDays(-15).ToString("O"));

        (await ChangeAndCheckOutAgainAsync(basket, session)).Success.ShouldBeTrue();

        (await LoadAsync(first.Id)).IsCancelled.ShouldBeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CorrectingTheAddress_KeepsAnInvoiceWhosePaymentIsInFlight(bool isInFlight)
    {
        var (basket, session) = await SeedCheckoutAsync(stock: 5);
        var invoice = await CheckOutAsync(basket, session);
        await _sessions.SetInvoiceIdAsync(basket.Id, invoice.Id);
        if (isInFlight)
        {
            await _payments.MarkInvoicePendingPaymentAsync(invoice.Id, "stripe", "pi_bank_1");
        }

        var address = new AddressDto
        {
            Name = "Bank Buyer",
            AddressOne = "1 New Road",
            TownCity = "London",
            PostalCode = "E1 6AN",
            Country = "United Kingdom",
            CountryCode = "GB",
            Email = Email
        };
        (await _checkout.SaveAddressesAsync(new SaveAddressesParameters
        {
            Basket = basket,
            Email = Email,
            BillingAddress = address,
            ShippingAddress = address,
            ShippingSameAsBilling = true
        })).ResultObject.ShouldNotBeNull();

        var stored = await LoadAsync(invoice.Id);
        stored.IsCancelled.ShouldBe(!isInFlight);
        (await _sessions.GetSessionAsync(basket.Id)).InvoiceId.ShouldBe(isInFlight ? invoice.Id : null);
        if (isInFlight)
        {
            stored.ShippingAddress.PostalCode.ShouldNotBe("E1 6AN");
        }
    }

    private async Task<(Basket Basket, CheckoutSession Session)> SeedCheckoutAsync(int stock)
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main", "GB");
        builder.AddServiceRegion(warehouse, "GB");
        builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var root = builder.CreateProductRoot("Jacket", builder.CreateTaxGroup("Zero", 0m));
        var product = builder.CreateProduct("Jacket", root, 100m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: stock, trackStock: true);
        await builder.SaveChangesAsync();

        var basket = _checkout.CreateBasket("USD", "$");
        basket.BillingAddress = builder.CreateTestAddress(email: Email, countryCode: "GB");
        basket.ShippingAddress = builder.CreateTestAddress(email: Email, countryCode: "GB");
        await _checkout.AddToBasketAsync(basket, _checkout.CreateLineItem(product, 1), "GB");
        await _checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        var initialized = await _checkout.InitializeCheckoutAsync(new InitializeCheckoutParameters
        {
            Basket = basket,
            CountryCode = "GB",
            AutoSelectShipping = true,
            Email = Email
        });
        initialized.Success.ShouldBeTrue();
        var ready = initialized.ResultObject!.Basket;
        _fixture.DbContext.ChangeTracker.Clear();
        return (ready, new CheckoutSession
        {
            BasketId = ready.Id,
            BillingAddress = ready.BillingAddress,
            ShippingAddress = ready.ShippingAddress,
            SelectedShippingOptions = initialized.ResultObject.GroupingResult.Groups.ToDictionary(
                g => g.GroupId,
                g => g.AvailableShippingOptions.First().SelectionKey)
        });
    }

    private async Task<Invoice> CheckOutAsync(Basket basket, CheckoutSession session)
    {
        var result = await _invoices.CreateOrderFromBasketAsync(basket, session, suppressNotifications: true);
        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        _fixture.DbContext.ChangeTracker.Clear();
        return result.ResultObject!;
    }

    private async Task<CrudResult<Invoice>> ChangeAndCheckOutAgainAsync(Basket basket, CheckoutSession session)
    {
        basket.DateUpdated = DateTime.UtcNow.AddMinutes(1);
        await _checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        var result = await _invoices.CreateOrderFromBasketAsync(basket, session, suppressNotifications: true);
        _fixture.DbContext.ChangeTracker.Clear();
        return result;
    }

    private Task<CrudResult<Payment>> RecordAsync(Invoice invoice, string transactionId) =>
        _payments.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "stripe",
            TransactionId = transactionId,
            Amount = invoice.Total,
            CurrencyCode = invoice.CurrencyCode,
            AllowRecordOnExpiredInvoice = true
        });

    private async Task<Invoice> LoadAsync(Guid invoiceId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Invoices
            .AsNoTracking()
            .Include(i => i.Orders)
            .SingleAsync(i => i.Id == invoiceId);
    }
}
