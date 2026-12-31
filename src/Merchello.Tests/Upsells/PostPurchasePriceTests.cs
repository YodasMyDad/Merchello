using System.Net;
using System.Text.Encodings.Web;
using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Factories;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Strategies.Interfaces;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Email;
using Merchello.Core.Markets.Dtos;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.BuiltIn;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Upsells.Dtos;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Upsells.Services.Parameters;
using Merchello.Email.Services;
using Merchello.Tests.DraftOrders;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Upsells;

/// <summary>
/// The price of a post-purchase offer is what the customer sees in the summary, pays, and finds on the order, whatever
/// price list they have and whether or not they pay tax.
/// </summary>
[Collection("Integration Tests")]
public class PostPurchasePriceTests : IClassFixture<ServiceTestFixture>
{
    private const string TransactionId = "pi_pending_upsell";

    private readonly ServiceTestFixture _fixture;
    private readonly IInvoiceService _invoiceService;
    private readonly IPaymentService _paymentService;
    private readonly Mock<ISavedPaymentMethodService> _savedMethods = new();
    private readonly List<decimal> _charges = [];
    private PaymentResult _chargeOutcome = PaymentResult.Pending(TransactionId, 0m);

    public PostPurchasePriceTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _invoiceService = fixture.GetService<IInvoiceService>();
        _paymentService = fixture.GetService<IPaymentService>();
    }

    /// <summary>A tax exempt order also shows that price on the confirmation page and in the email.</summary>
    [Theory]
    [InlineData(false, null, false, 14.4, "GB")]
    [InlineData(false, null, true, 12, "GB")]
    [InlineData(true, null, true, 10, "GB")]
    [InlineData(true, null, true, 10, "NO")]
    [InlineData(false, false, true, 9, "GB")]
    [InlineData(false, true, true, 7.5, "GB")]
    [InlineData(true, false, true, 9, "GB")]
    [InlineData(true, true, true, 7.5, "GB")]
    [InlineData(false, false, true, 9, "NO")]
    [InlineData(false, true, true, 7.5, "NO")]
    [InlineData(true, false, true, 9, "NO")]
    [InlineData(true, true, true, 7.5, "NO")]
    [InlineData(false, false, false, 10.8, "GB")]
    [InlineData(false, true, false, 9, "GB")]
    [InlineData(true, false, false, 10.8, "GB")]
    [InlineData(true, true, false, 9, "GB")]
    [InlineData(true, null, false, 12, "GB")]
    // The default setting. A shop whose prices include tax still shows them with tax, like on the product page.
    [InlineData(true, null, false, 12, "GB", false)]
    [InlineData(true, true, false, 9, "GB", false)]
    [InlineData(true, false, false, 10.8, "GB", false)]
    [InlineData(true, null, true, 10, "GB", false)]
    [InlineData(true, true, true, 7.5, "NO", false)]
    [InlineData(false, null, true, 12, "GB", false)]
    [InlineData(false, null, false, 14.4, "GB", false)]
    public async Task Offer_Summary_Charge_AndOrder_ShowOnePrice(
        bool isGrossShop, bool? isGrossList, bool isExempt, decimal price, string country, bool showsTax = true)
    {
        var runtime = await _fixture.GetService<IMerchelloStoreSettingsService>().GetRuntimeSettingsAsync();
        MerchelloSettings[] settings = [runtime.Merchello, _fixture.GetService<IOptions<MerchelloSettings>>().Value];
        var original = settings.Select(s => (s.PricesIncludeTax, s.DisplayPricesIncTax, s.HomeTaxCountryCode)).ToList();
        try
        {
            foreach (var s in settings)
            {
                (s.PricesIncludeTax, s.DisplayPricesIncTax, s.HomeTaxCountryCode) = (isGrossShop, showsTax, "GB");
            }

            _chargeOutcome = PaymentResult.Completed(TransactionId, 0m);
            var scenario = await CreateScenarioAsync(country: country);
            var db = _fixture.DbContext;
            if (isGrossShop)
            {
                await db.Invoices.ExecuteUpdateAsync(x => x.SetProperty(i => i.PricesIncludeTax, true).SetProperty(i => i.SubTotal, 48m));
                await db.LineItems.ExecuteUpdateAsync(x => x.SetProperty(l => l.Amount, 48m));
            }

            if (isExempt)
            {
                await MakeTaxExemptAsync(scenario);
            }

            db.ChangeTracker.Clear();
            if (isGrossList.HasValue)
            {
                await CreateListAsync(scenario, isGrossList.Value);
            }

            var totalBefore = (await GetInvoiceAsync(scenario)).Total;
            var offer = await Service().GetAvailableUpsellsAsync(scenario.InvoiceId);
            var summary = await Service().PreviewAddToOrderAsync(
                new PreviewPostPurchaseParameters { InvoiceId = scenario.InvoiceId, ProductId = scenario.ProductId, Quantity = 1 });
            var added = await AddAsync(scenario);
            added.Data!.Success.ShouldBeTrue(added.ErrorMessage);
            var invoice = await GetInvoiceAsync(scenario);
            var page = await _fixture.GetService<IOrderConfirmationService>().GetOrderConfirmationAsync(scenario.InvoiceId);
            var line = page!.LineItems.Single(l => l.Name.Contains("Upsell"));
            var offered = offer!.Suggestions.Single().Products.Single();
            offered.PriceIncludesTax.ShouldBe(!isExempt && (showsTax || isGrossShop));
            var shown = new[]
            {
                offered.PriceIncludesTax || isExempt ? offered.Price : offered.Price * 1.2m, summary!.Total, _charges.Single(), invoice.Total - totalBefore
            };
            shown.ShouldBe([price, price, price, price]);
            page.DisplayTotal.ShouldBe(invoice.Total);
            if (isExempt)
            {
                if (isGrossShop && isGrossList != false)
                {
                    // The added line holds the same data as the lines from the checkout.
                    var lines = invoice.Orders!.Single().LineItems!;
                    lines.Select(l => (l.TaxRate, l.IsTaxable)).Distinct().ShouldBe([(20m, true)]);
                }

                line.DisplayLineTotalWithAddons.ShouldBe(price);
                Email(invoice).ShouldContain($">£{price:0.00}<");
                Email(invoice).ShouldContain($"£{invoice.Total:0.00}");
            }
        }
        finally
        {
            foreach (var (s, old) in settings.Zip(original))
            {
                (s.PricesIncludeTax, s.DisplayPricesIncTax, s.HomeTaxCountryCode) = old;
            }
        }
    }

    /// <summary>
    /// The price list has no tax in its prices and the shop has, also for the product's extras. An exempt customer pays
    /// 9 for the product and 5 of the 6 for the engraving, and sees that on the confirmation page.
    /// </summary>
    [Fact]
    public async Task ExemptOrder_ShowsAnExtraWithoutTheTaxInItsPrice()
    {
        var runtime = await _fixture.GetService<IMerchelloStoreSettingsService>().GetRuntimeSettingsAsync();
        MerchelloSettings[] settings = [runtime.Merchello, _fixture.GetService<IOptions<MerchelloSettings>>().Value];
        var original = settings.Select(s => (s.PricesIncludeTax, s.DisplayPricesIncTax, s.HomeTaxCountryCode)).ToList();
        try
        {
            foreach (var s in settings)
            {
                (s.PricesIncludeTax, s.DisplayPricesIncTax, s.HomeTaxCountryCode) = (true, true, "GB");
            }

            _chargeOutcome = PaymentResult.Completed(TransactionId, 0m);
            var scenario = await CreateScenarioAsync();
            await MakeTaxExemptAsync(scenario);
            await CreateListAsync(scenario, isGross: false);
            var engraving = await AddEngravingAsync(scenario, price: 6m);

            var added = await AddAsync(scenario, addon: engraving);

            added.Data!.Success.ShouldBeTrue(added.ErrorMessage);
            _charges.Single().ShouldBe(14m);
            var page = await _fixture.GetService<IOrderConfirmationService>().GetOrderConfirmationAsync(scenario.InvoiceId);
            page!.LineItems.Single(l => l.ProductId == scenario.ProductId && l.DisplayLineTotalWithAddons > l.DisplayLineTotal)
                .DisplayLineTotalWithAddons.ShouldBe(14m);
        }
        finally
        {
            foreach (var (s, old) in settings.Zip(original))
            {
                (s.PricesIncludeTax, s.DisplayPricesIncTax, s.HomeTaxCountryCode) = old;
            }
        }
    }

    /// <summary>
    /// The shop replaces the 20% home tax in its prices by the 25% of Norway: 12.00 becomes 12.50, and 9.00 of a price
    /// list 9.38, or 11.25 when that list has no tax in it. Offer, summary, charge and order agree.
    /// </summary>
    [Theory]
    [InlineData(null, false, 12.5)]
    [InlineData(true, false, 9.38)]
    [InlineData(false, false, 11.25)]
    [InlineData(null, true, 10)]
    [InlineData(true, true, 7.5)]
    public async Task SaleAbroad_WithTheTaxOfTheDestination_ShowsOnePrice(bool? isGrossList, bool isExempt, decimal price)
    {
        var runtime = await _fixture.GetService<IMerchelloStoreSettingsService>().GetRuntimeSettingsAsync();
        MerchelloSettings[] settings = [runtime.Merchello, _fixture.GetService<IOptions<MerchelloSettings>>().Value];
        var original = settings.Select(s => (s.PricesIncludeTax, s.HomeTaxCountryCode, s.EnableCrossBorderDynamicVat)).ToList();
        try
        {
            foreach (var s in settings)
            {
                (s.PricesIncludeTax, s.HomeTaxCountryCode, s.EnableCrossBorderDynamicVat) = (true, "GB", true);
            }

            _chargeOutcome = PaymentResult.Completed(TransactionId, 0m);
            var scenario = await CreateScenarioAsync(country: "NO");
            var db = _fixture.DbContext;
            await db.LineItems.ExecuteUpdateAsync(x => x.SetProperty(l => l.Amount, 48m).SetProperty(l => l.TaxRate, 25m));
            await db.Invoices.ExecuteUpdateAsync(x => x
                .SetProperty(i => i.PricesIncludeTax, true).SetProperty(i => i.SubTotal, 48m)
                .SetProperty(i => i.Tax, 10m).SetProperty(i => i.Total, 50m));
            await db.Payments.ExecuteUpdateAsync(x => x.SetProperty(p => p.Amount, 50m));
            if (isExempt)
            {
                await MakeTaxExemptAsync(scenario);
            }

            db.ChangeTracker.Clear();
            if (isGrossList.HasValue)
            {
                await CreateListAsync(scenario, isGrossList.Value);
            }

            var totalBefore = (await GetInvoiceAsync(scenario)).Total;
            var offer = await Service().GetAvailableUpsellsAsync(scenario.InvoiceId);
            var summary = await Service().PreviewAddToOrderAsync(
                new PreviewPostPurchaseParameters { InvoiceId = scenario.InvoiceId, ProductId = scenario.ProductId, Quantity = 1 });
            var added = await AddAsync(scenario);

            added.Data!.Success.ShouldBeTrue(added.ErrorMessage);
            var offered = offer!.Suggestions.Single().Products.Single();
            new[] { offered.Price, summary!.UnitPrice, summary.Total, _charges.Single(), (await GetInvoiceAsync(scenario)).Total - totalBefore }
                .ShouldBe([price, price, price, price, price]);
            (offered.PriceIncludesTax, summary.TaxRate).ShouldBe((!isExempt, isExempt ? 0m : 25m));
        }
        finally
        {
            foreach (var (s, old) in settings.Zip(original))
            {
                (s.PricesIncludeTax, s.HomeTaxCountryCode, s.EnableCrossBorderDynamicVat) = old;
            }
        }
    }

    /// <summary>
    /// The store has a tax provider that takes 10%, and tax groups of 20%. While the provider is down only an estimate is
    /// known. The order is refused with an estimate, so nothing is charged and the shopper can try again. The item costs
    /// 12.00. The provider works out the tax of the complete order, so it goes from 40.00 + 20% to 52.00 + 10%.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TaxProviderIsDown_NothingIsCharged_UntilItAnswers(bool isBackAfterACharge)
    {
        _chargeOutcome = PaymentResult.Completed(TransactionId, 0m);
        var scenario = await CreateScenarioAsync();
        var provider = UseTaxProvider(isDown: true);
        OnCharge(() => provider.IsDown = !isBackAfterACharge);

        var summary = await PreviewAsync(scenario);
        var refused = await AddAsync(scenario);

        (summary!.IsAvailable, summary.CanRetry).ShouldBe((false, true));
        summary.UnavailableReason!.ShouldContain("try again");
        refused.ErrorMessage.ShouldBe(summary.UnavailableReason);
        _charges.ShouldBeEmpty();
        var invoice = await GetInvoiceAsync(scenario);
        (invoice.Total, invoice.Payments!.Sum(p => p.Amount), invoice.Orders!.Sum(o => o.LineItems!.Count)).ShouldBe((48m, 48m, 1));

        provider.IsDown = false;
        summary = await PreviewAsync(scenario);
        OnCharge(() => { });
        var added = await AddAsync(scenario);

        added.Data!.Success.ShouldBeTrue(added.ErrorMessage);
        _charges.ShouldBe([summary!.Total]);
        invoice = await GetInvoiceAsync(scenario);
        (invoice.Total, invoice.Payments!.Sum(p => p.Amount), invoice.Orders!.Sum(o => o.LineItems!.Count)).ShouldBe((57.2m, 57.2m, 2));
    }

    /// <summary>
    /// The card is charged with the right tax, and then the provider gives no answer or another one. The item is not added
    /// for another amount than was paid. The order waits for staff, who read what happened.
    /// </summary>
    [Theory]
    [InlineData(null, "9.20", "down")]
    [InlineData(15, "9.20", "59.80")]
    public async Task TaxChangesDuringTheCharge_StaffAreTold_AndTheOrderWaits(int? newRate, string paid, string reason)
    {
        _chargeOutcome = PaymentResult.Completed(TransactionId, 0m);
        var scenario = await CreateScenarioAsync();
        var provider = UseTaxProvider(isDown: false);
        OnCharge(() => (provider.IsDown, provider.Rates) = (newRate == null, [newRate ?? 10m]));

        var added = await AddAsync(scenario);

        added.ErrorMessage!.ShouldContain("contact support");
        _charges.ShouldBe([9.2m]);
        var invoice = await GetInvoiceAsync(scenario);
        (invoice.Total, invoice.Payments!.Sum(p => p.Amount), invoice.Orders!.Single().LineItems!.Count).ShouldBe((48m, 57.2m, 1));
        invoice.Orders!.Single().Status.ShouldBe(OrderStatus.OnHold);
        PostPurchaseInvoiceState.NeedsReview(invoice.ExtendedData).ShouldBeTrue();
        var note = invoice.Notes.Single(n => n.Description!.StartsWith("A post-purchase payment of"));
        note.VisibleToCustomer.ShouldBeFalse();
        note.Description!.ShouldContain(paid);
        note.Description!.ShouldContain(reason);
        note.Description!.ShouldContain(TransactionId);
        note.Description!.ShouldContain("refund");
        (await Service().IsPostPurchaseWindowValidAsync(scenario.InvoiceId)).ShouldBeFalse("a second charge");
    }

    /// <summary>
    /// An exempt buyer pays no tax, but the provider keeps the sale and must know its new amounts. So the offer is refused
    /// before the charge, and staff cannot change the order either.
    /// </summary>
    [Fact]
    public async Task ExemptBuyer_TaxProviderIsDown_NothingIsCharged_UntilItAnswers()
    {
        _chargeOutcome = PaymentResult.Completed(TransactionId, 0m);
        var scenario = await CreateScenarioAsync();
        await MakeTaxExemptAsync(scenario);
        var provider = UseTaxProvider(isDown: true);

        (await PreviewAsync(scenario))!.CanRetry.ShouldBeTrue();
        (await AddAsync(scenario)).ErrorMessage!.ShouldContain("try again");
        (await EditByStaffAsync(scenario)).Success.ShouldBeFalse();
        _charges.ShouldBeEmpty();

        provider.IsDown = false;
        var added = await AddAsync(scenario);

        added.Data!.Success.ShouldBeTrue(added.ErrorMessage);
        provider.Calls.ShouldAllBe(c => c.Request.IsTaxExempt);
        var invoice = await GetInvoiceAsync(scenario);
        (invoice.Tax, invoice.Total, invoice.Payments!.Sum(p => p.Amount), invoice.Orders!.Sum(o => o.LineItems!.Count)).ShouldBe((0m, 52m, 52m, 2));
    }

    /// <summary>Staff add gift wrap after the offer has read the order and before it works out the amount.</summary>
    [Fact]
    public async Task StaffChangeTheOrderMeanwhile_TheirChangeIsNotCharged()
    {
        _chargeOutcome = PaymentResult.Completed(TransactionId, 0m);
        var scenario = await CreateScenarioAsync();
        var shown = (await PreviewAsync(scenario))!.Total;
        var savedMethod = (await _savedMethods.Object.GetPaymentMethodAsync(scenario.SavedMethodId))!;
        var isEdited = false;
        _savedMethods.Setup(x => x.GetPaymentMethodAsync(scenario.SavedMethodId, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                if (!isEdited) (await EditByStaffAsync(scenario)).Success.ShouldBeTrue();
                isEdited = true;
                return savedMethod;
            });

        var refused = await AddAsync(scenario);

        refused.ErrorMessage!.ShouldContain("not been charged");
        _charges.ShouldBeEmpty();

        var added = await AddAsync(scenario);

        added.Data!.Success.ShouldBeTrue(added.ErrorMessage);
        _charges.ShouldBe([shown]);
    }

    /// <summary>The price changes while the offer is open. More than the page showed is never charged, less is.</summary>
    [Theory]
    [InlineData(15, true, null)]
    [InlineData(10, true, "12")]
    [InlineData(12, true, "14.40")]
    [InlineData(15, false, "18")]
    public async Task PriceChangesAfterTheTotalWasShown_NeverChargesMore(int newPrice, bool isTotalSent, string? charged)
    {
        _chargeOutcome = PaymentResult.Completed(TransactionId, 0m);
        var scenario = await CreateScenarioAsync();
        var shown = (await PreviewAsync(scenario))!.Total;
        await _fixture.DbContext.Products.Where(p => p.Id == scenario.ProductId)
            .ExecuteUpdateAsync(x => x.SetProperty(p => p.Price, (decimal)newPrice));
        _fixture.DbContext.ChangeTracker.Clear();

        var added = await AddAsync(scenario, shownTotal: isTotalSent ? shown : null);

        decimal[] expected = charged == null ? [] : [decimal.Parse(charged, System.Globalization.CultureInfo.InvariantCulture)];
        _charges.ShouldBe(expected);
        if (charged != null)
        {
            added.Data!.Success.ShouldBeTrue(added.ErrorMessage);
            return;
        }

        added.ErrorMessage.ShouldBe("The total has changed. You have not been charged.");
        (await Service().IsPostPurchaseWindowValidAsync(scenario.InvoiceId)).ShouldBeTrue();
        (await AddAsync(scenario, shownTotal: (await PreviewAsync(scenario))!.Total)).Data!.Success.ShouldBeTrue();
        _charges.ShouldBe([18m]);
    }

    /// <summary>
    /// The built-in providers without settings: a request that needs them fails, and nothing leaves this computer. An exempt
    /// buyer with a certificate is reported to them, so the offer needs their answer too.
    /// </summary>
    [Theory]
    [InlineData("avalara")]
    [InlineData("stripe")]
    public async Task ExemptBuyerWithACertificate_BuiltInProviderIsDown_NothingIsCharged(string alias)
    {
        _chargeOutcome = PaymentResult.Completed(TransactionId, 0m);
        var scenario = await CreateScenarioAsync();
        await MakeTaxExemptAsync(scenario);
        await UpdateExtendedDataAsync(scenario, d => d[Constants.ExtendedDataKeys.TaxExemptionNumber] = "CERT-123");
        ITaxProvider provider = alias == "avalara"
            ? new AvalaraTaxProvider()
            : new StripeTaxProvider(_fixture.GetService<ICurrencyService>());
        _fixture.TaxProviderManagerMock.Setup(x => x.GetActiveProviderAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredTaxProvider(provider, null, null));

        var added = await AddAsync(scenario);

        _charges.ShouldBeEmpty();
        added.ErrorMessage!.ShouldContain("try again");
    }

    /// <summary>
    /// The first request took the payment and added the item, but the window stayed open. The gateway gives the same payment
    /// again. The original order can have the same product: only an item that is newer than the payment counts.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SamePaymentAgain_TheItemIsAddedOnce(bool isAddedByTheFirst)
    {
        _chargeOutcome = PaymentResult.Completed(TransactionId, 0m);
        var scenario = await CreateScenarioAsync();
        var rules = _fixture.GetService<IUpsellService>();
        await _fixture.DbContext.UpsellRules.ExecuteUpdateAsync(x => x.SetProperty(r => r.SuppressIfInCart, false));
        await rules.DeactivateAsync(scenario.UpsellRuleId);
        await rules.ActivateAsync(scenario.UpsellRuleId);
        var window = (await GetInvoiceAsync(scenario)).ExtendedData.Where(x => x.Key.StartsWith("PostPurchase")).ToList();
        var itemsBefore = 0;
        if (isAddedByTheFirst)
        {
            (await AddAsync(scenario)).Data!.Success.ShouldBeTrue();
            await UpdateExtendedDataAsync(scenario, d => window.ForEach(x => d[x.Key] = x.Value));
        }
        else
        {
            // The order already has the product, and a webhook saved the payment before the item was added
            _fixture.DbContext.LineItems.Add(new LineItem
            {
                Id = Guid.NewGuid(), OrderId = scenario.OrderId, ProductId = scenario.ProductId, Name = "Free sample", Sku = "FREE",
                Quantity = 1, Amount = 0m, LineItemType = LineItemType.Product, DateCreated = DateTime.UtcNow.AddMinutes(-1)
            });
            await _fixture.DbContext.SaveChangesAsync();
            itemsBefore = 1;
            var amount = (await PreviewAsync(scenario))!.Total;
            (await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
            {
                InvoiceId = scenario.InvoiceId, ProviderAlias = "stripe", TransactionId = TransactionId, Amount = amount,
                Description = "Post-purchase upsell"
            })).Success.ShouldBeTrue();
        }

        _fixture.DbContext.ChangeTracker.Clear();

        var again = await AddAsync(scenario);

        again.Data!.Success.ShouldBeTrue(again.ErrorMessage);
        var invoice = await GetInvoiceAsync(scenario);
        invoice.Orders!.SelectMany(o => o.LineItems!).Where(l => l.ProductId == scenario.ProductId).Sum(l => l.Quantity).ShouldBe(itemsBefore + 1);
        invoice.Payments!.Sum(p => p.Amount).ShouldBe(invoice.Total);
        invoice.Orders!.ShouldAllBe(o => o.Status == OrderStatus.ReadyToFulfill);
        invoice.ExtendedData.Keys.ShouldNotContain(k => k.StartsWith("PostPurchase"));
    }

    private Task<Core.Shared.OperationResult<EditInvoiceResultDto>> EditByStaffAsync(Scenario scenario) =>
        _fixture.GetService<IInvoiceEditService>().EditInvoiceAsync(new EditInvoiceParameters
        {
            InvoiceId = scenario.InvoiceId,
            Request = new EditInvoiceDto { CustomItems = [new AddCustomItemDto { Name = "Gift wrap", Sku = "WRAP", Price = 5m, IsPhysicalProduct = false }] },
            AuthorName = "Staff"
        });

    private JurisdictionTaxProvider UseTaxProvider(bool isDown)
    {
        var provider = new JurisdictionTaxProvider { Rates = [10m], IsDown = isDown };
        _fixture.TaxProviderManagerMock.Setup(x => x.GetActiveProviderAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredTaxProvider(provider, null, null));
        return provider;
    }

    private void OnCharge(Action during) =>
        _savedMethods.Setup(x => x.ChargeAsync(It.IsAny<ChargeSavedMethodParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ChargeSavedMethodParameters p, CancellationToken _) =>
            {
                _charges.Add(p.Amount!.Value);
                during();
                return new CrudResult<PaymentResult> { ResultObject = _chargeOutcome };
            });

    private Task<PostPurchasePreviewDto?> PreviewAsync(Scenario scenario) => Service().PreviewAddToOrderAsync(
        new PreviewPostPurchaseParameters { InvoiceId = scenario.InvoiceId, ProductId = scenario.ProductId, Quantity = 1 });

    private async Task MakeTaxExemptAsync(Scenario scenario)
    {
        var db = _fixture.DbContext;
        await db.Customers.ExecuteUpdateAsync(x => x.SetProperty(c => c.TaxExempt, true));
        await db.Invoices.ExecuteUpdateAsync(x => x
            .SetProperty(i => i.Tax, 0m).SetProperty(i => i.SubTotal, 40m).SetProperty(i => i.Total, 40m));
        await db.Payments.ExecuteUpdateAsync(x => x.SetProperty(p => p.Amount, 40m));
        await UpdateExtendedDataAsync(scenario, d => d["IsTaxExempt"] = true);
    }

    private async Task<OrderAddonDto> AddEngravingAsync(Scenario scenario, decimal price)
    {
        var options = new ProductOptionFactory();
        var option = options.CreateEmpty();
        option.Name = "Engraving";
        option.IsVariant = false;
        var value = options.CreateEmptyValue();
        value.Name = "Initials";
        value.PriceAdjustment = price;
        option.ProductOptionValues = [value];
        var product = await _fixture.DbContext.Products.Include(p => p.ProductRoot).SingleAsync(p => p.Id == scenario.ProductId);
        product.ProductRoot.ProductOptions = [option];
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return new OrderAddonDto { OptionId = option.Id, OptionValueId = value.Id, Name = value.Name, PriceAdjustment = price };
    }

    /// <summary>
    /// The offer follows the price list that the charge follows: of the customer's segment, of the groups of the member
    /// linked to the customer, or of the market of the order, also when that is not the market of its country.
    /// </summary>
    [Theory]
    [InlineData(PriceListAssignmentType.CustomerSegment)]
    [InlineData(PriceListAssignmentType.MemberGroup)]
    [InlineData(PriceListAssignmentType.Market)]
    public async Task Offer_FollowsThePriceListOfTheOrder(PriceListAssignmentType audience)
    {
        _chargeOutcome = PaymentResult.Completed(TransactionId, 0m);
        var scenario = await CreateScenarioAsync();
        IMemberService? members = null;
        if (audience == PriceListAssignmentType.CustomerSegment)
        {
            await CreateListAsync(scenario, isGross: false);
        }
        else if (audience == PriceListAssignmentType.MemberGroup)
        {
            await CreateListAsync(scenario, false, new() { AssignmentType = audience, MemberGroupName = "Gold" });
            members = await LinkMemberAsync(scenario, "Gold");
        }
        else
        {
            var market = await CreateMarketAsync();
            await _fixture.DbContext.Invoices.ExecuteUpdateAsync(x => x.SetProperty(i => i.MarketId, market));
            await CreateListAsync(scenario, false, new() { AssignmentType = audience, MarketId = market });
        }

        var service = Service(members: members);
        var totalBefore = (await GetInvoiceAsync(scenario)).Total;
        var offer = await service.GetAvailableUpsellsAsync(scenario.InvoiceId);
        var summary = await service.PreviewAddToOrderAsync(
            new PreviewPostPurchaseParameters { InvoiceId = scenario.InvoiceId, ProductId = scenario.ProductId, Quantity = 1 });
        var added = await AddAsync(scenario, service);

        added.Data!.Success.ShouldBeTrue(added.ErrorMessage);
        var product = offer!.Suggestions.Single().Products.Single();
        summary!.Total.ShouldBe(10.8m); // 9 and 20% tax
        (product.PriceIncludesTax ? product.Price : product.Price * 1.2m).ShouldBe(10.8m);
        _charges.Single().ShouldBe(10.8m);
        ((await GetInvoiceAsync(scenario)).Total - totalBefore).ShouldBe(10.8m);
    }

    /// <summary>In the shop and the checkout: the basket's market, and the groups of the visitor who is signed in.</summary>
    [Theory]
    [InlineData(PriceListAssignmentType.CustomerSegment)]
    [InlineData(PriceListAssignmentType.MemberGroup)]
    [InlineData(PriceListAssignmentType.Market)]
    public async Task OfferNextToABasket_FollowsThePriceListOfTheBasket(PriceListAssignmentType audience)
    {
        var scenario = await CreateScenarioAsync();
        var context = new UpsellContext
        {
            CustomerId = (await GetInvoiceAsync(scenario)).CustomerId,
            CountryCode = "GB",
            DisplayContext = new StorefrontDisplayContext("GBP", "£", 2, 1m, "GBP", DisplayPricesIncTax: false, "GB", null),
            CheckoutModeFilter = CheckoutUpsellMode.PostPurchase,
            LineItems = await GetTriggerLinesAsync(scenario)
        };
        var visitor = new Mock<ICheckoutMemberService>();
        visitor.Setup(m => m.GetCurrentMemberGroupsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(audience == PriceListAssignmentType.MemberGroup ? ([], ["Gold"]) : ([], []));
        if (audience == PriceListAssignmentType.Market)
        {
            context.MarketId = await CreateMarketAsync();
        }

        await CreateListAsync(scenario, false, audience switch
        {
            PriceListAssignmentType.Market => new() { AssignmentType = audience, MarketId = context.MarketId },
            PriceListAssignmentType.MemberGroup => new() { AssignmentType = audience, MemberGroupName = "Gold" },
            _ => null
        });
        var engine = ActivatorUtilities.CreateInstance<UpsellEngine>(_fixture.GetService<IServiceProvider>(), visitor.Object);

        var suggestions = await engine.GetSuggestionsForLocationAsync(context, UpsellDisplayLocation.Confirmation);

        var product = suggestions.Single().Products.Single();
        product.Price.ShouldBe(9m);
    }

    /// <summary>The rate is the one of the tax group: 8.88% of 12.00 is 1.07, and that alone looks like 8.92%.</summary>
    [Fact]
    public async Task Summary_ShowsTheTaxRateOfTheProduct()
    {
        var scenario = await CreateScenarioAsync(offerTaxRate: 8.88m);

        var summary = await Service().PreviewAddToOrderAsync(
            new PreviewPostPurchaseParameters { InvoiceId = scenario.InvoiceId, ProductId = scenario.ProductId, Quantity = 1 });

        summary!.TaxAmount.ShouldBe(1.07m);
        summary.TaxRate.ShouldBe(8.88m);
    }

    /// <summary>The offer page shows these amounts next to the product prices, which are written as "€15.00", not "15,00 €".</summary>
    [Fact]
    public async Task Summary_WritesAmountsLikeTheProductPrices()
    {
        var scenario = await CreateScenarioAsync();
        await _fixture.DbContext.Invoices.ExecuteUpdateAsync(x => x
            .SetProperty(i => i.CurrencyCode, "EUR")
            .SetProperty(i => i.CurrencySymbol, "€")
            .SetProperty(i => i.PricingExchangeRate, 0.8m));

        var summary = await PreviewAsync(scenario);

        summary!.Total.ShouldBe(18m);
        (summary.FormattedUnitPrice, summary.FormattedTaxAmount, summary.FormattedTotal)
            .ShouldBe(($"€{summary.UnitPrice:0.00}", $"€{summary.TaxAmount:0.00}", "€18.00"));
    }

    /// <summary>A caller that gives no display context gets the prices of the product page, in the visitor's currency.</summary>
    [Fact]
    public async Task OfferOnAProduct_IsPricedLikeTheProductPage()
    {
        var scenario = await CreateScenarioAsync();
        await _fixture.DbContext.UpsellRules.ExecuteUpdateAsync(x => x
            .SetProperty(r => r.DisplayLocation, UpsellDisplayLocation.ProductPage)
            .SetProperty(r => r.CheckoutMode, CheckoutUpsellMode.Inline));
        await _fixture.GetService<IUpsellService>().DeactivateAsync(scenario.UpsellRuleId); // drops the cached rules
        (await _fixture.GetService<IUpsellService>().ActivateAsync(scenario.UpsellRuleId)).Success.ShouldBeTrue();
        var storefront = new Mock<IStorefrontContextService>();
        storefront.Setup(s => s.GetDisplayContextForLocationAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorefrontDisplayContext("EUR", "€", 2, 2m, "GBP", DisplayPricesIncTax: false, "IE", null));
        var engine = ActivatorUtilities.CreateInstance<UpsellEngine>(_fixture.GetService<IServiceProvider>(), storefront.Object);
        var trigger = (await GetTriggerLinesAsync(scenario)).Single().ProductId;

        var suggestions = await engine.GetSuggestionsForProductAsync(trigger);

        var product = suggestions.Single().Products.Single();
        (product.Price, product.FormattedPrice).ShouldBe((24m, "€24.00"));
    }

    private async Task<List<UpsellContextLineItem>> GetTriggerLinesAsync(Scenario scenario)
    {
        var invoice = await GetInvoiceAsync(scenario);
        return await _fixture.GetService<IUpsellContextBuilder>().BuildLineItemsAsync(invoice.Orders!.Single().LineItems!.ToList());
    }

    /// <summary>A market of another country than the one of the order.</summary>
    private async Task<Guid> CreateMarketAsync()
    {
        var market = await _fixture.GetService<IMarketService>().CreateMarketAsync(
            new CreateMarketDto { Name = "Trade", Alias = "trade", CurrencyCode = "GBP", CountryCodes = ["IE"] });
        market.Success.ShouldBeTrue();
        return market.ResultObject!.Id;
    }

    private async Task<IMemberService> LinkMemberAsync(Scenario scenario, string group)
    {
        var customerId = (await GetInvoiceAsync(scenario)).CustomerId;
        var memberKey = Guid.NewGuid();
        await _fixture.DbContext.Customers.Where(c => c.Id == customerId)
            .ExecuteUpdateAsync(x => x.SetProperty(c => c.MemberKey, memberKey));
        _fixture.DbContext.ChangeTracker.Clear();
        var members = new Mock<IMemberService>();
        members.Setup(m => m.GetById(memberKey)).Returns(Mock.Of<IMember>(m => m.Id == 7 && m.Key == memberKey));
        members.Setup(m => m.GetAllRoles(7)).Returns([group]);
        return members.Object;
    }

    private async Task CreateListAsync(Scenario scenario, bool isGross, PriceListAssignmentInputDto? assignment = null)
    {
        assignment ??= await CreateSegmentAsync(scenario);
        var lists = _fixture.GetService<IPriceListService>();
        var list = await lists.CreatePriceListAsync(new CreatePriceListDto
        {
            Name = "Trade", Alias = "trade", CurrencyCode = "GBP", IsActive = true, PricesIncludeTax = isGross,
            Assignments = [assignment]
        });
        list.Success.ShouldBeTrue();
        (await lists.UpsertEntriesAsync(list.ResultObject!.Id,
            [new UpsertPriceListEntryDto { ProductId = scenario.ProductId, Price = 9m, MinQuantity = 1, CurrencyCode = "GBP" }])).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<PriceListAssignmentInputDto> CreateSegmentAsync(Scenario scenario)
    {
        var customerId = (await GetInvoiceAsync(scenario)).CustomerId;
        var segments = _fixture.GetService<ICustomerSegmentService>();
        var segment = (await segments.CreateAsync(new CreateSegmentParameters { Name = "Trade", SegmentType = CustomerSegmentType.Manual })).ResultObject!;
        (await segments.AddMembersAsync(new AddSegmentMembersParameters { SegmentId = segment.Id, CustomerIds = [customerId] })).Success.ShouldBeTrue();
        return new() { AssignmentType = PriceListAssignmentType.CustomerSegment, CustomerSegmentId = segment.Id };
    }

    private string Email(Invoice invoice)
    {
        var services = new ServiceCollection()
            .AddSingleton(_fixture.GetService<ICurrencyService>())
            .AddSingleton<IOptions<MerchelloSettings>>(Options.Create(new MerchelloSettings { StoreCurrencyCode = "GBP" }))
            .AddSingleton<IOptions<EmailSettings>>(Options.Create(new EmailSettings()))
            .BuildServiceProvider();
        var html = new Mock<IHtmlHelper>();
        html.SetupGet(h => h.ViewContext).Returns(new ViewContext { HttpContext = new DefaultHttpContext { RequestServices = services } });
        using var writer = new StringWriter();
        new MjmlHelper(html.Object).OrderSummary(invoice).WriteTo(writer, HtmlEncoder.Default);
        return WebUtility.HtmlDecode(writer.ToString());
    }

    private async Task<Core.Shared.OperationResult<PostPurchaseResultDto>> AddAsync(Scenario scenario, PostPurchaseUpsellService? service = null, OrderAddonDto? addon = null, decimal? shownTotal = null)
    {
        var result = await (service ?? Service()).AddToOrderAsync(new AddPostPurchaseUpsellParameters
        {
            InvoiceId = scenario.InvoiceId,
            ProductId = scenario.ProductId,
            UpsellRuleId = scenario.UpsellRuleId,
            SavedPaymentMethodId = scenario.SavedMethodId,
            Quantity = 1,
            Addons = addon == null ? null : [addon],
            ShownTotal = shownTotal
        });
        _fixture.DbContext.ChangeTracker.Clear();
        return result;
    }

    private async Task UpdateExtendedDataAsync(Scenario scenario, Action<Dictionary<string, object>> mutate)
    {
        var invoice = await _fixture.DbContext.Invoices.SingleAsync(i => i.Id == scenario.InvoiceId);
        mutate(invoice.ExtendedData);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<Invoice> GetInvoiceAsync(Scenario scenario) =>
        (await _invoiceService.GetInvoiceAsync(scenario.InvoiceId))!;

    private PostPurchaseUpsellService Service(IMemberService? members = null) => new(
        _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
        _invoiceService,
        members == null
            ? _fixture.GetService<IInvoiceEditService>()
            : ActivatorUtilities.CreateInstance<InvoiceEditService>(_fixture.GetService<IServiceProvider>(), members),
        _fixture.GetService<LineItemFactory>(),
        _fixture.GetService<BasketFactory>(),
        _savedMethods.Object,
        _paymentService,
        _fixture.GetService<IPaymentProviderManager>(),
        members == null
            ? _fixture.GetService<IUpsellEngine>()
            : ActivatorUtilities.CreateInstance<UpsellEngine>(_fixture.GetService<IServiceProvider>(), members),
        _fixture.GetService<IUpsellAnalyticsService>(),
        _fixture.GetService<ICurrencyService>(),
        _fixture.GetService<IShippingService>(),
        _fixture.GetService<IOrderGroupingStrategyResolver>(),
        _fixture.GetService<IUpsellContextBuilder>(),
        _fixture.GetService<IInventoryService>(),
        _fixture.GetService<IOptions<MerchelloSettings>>(),
        _fixture.GetService<IOptions<UpsellSettings>>(),
        NullLogger<PostPurchaseUpsellService>.Instance,
        taxService: _fixture.GetService<ITaxService>());

    /// <summary>A paid order inside an open post-purchase window, held by the real service.</summary>
    private async Task<Scenario> CreateScenarioAsync(string country = "GB", decimal? offerTaxRate = null)
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Post Purchase Warehouse", "GB");
        var shippingOption = builder.CreateShippingOption("Standard Delivery", warehouse, fixedCost: 0m);
        shippingOption.SetShippingCosts(
            [new ShippingCost { ShippingOptionId = shippingOption.Id, CountryCode = "GB", Cost = 0m }]);
        builder.AddServiceRegion(warehouse, "GB");
        var taxGroup = builder.CreateTaxGroup("Standard VAT", 20m);
        if (country != "GB")
        {
            shippingOption.SetShippingCosts(
                [new ShippingCost { ShippingOptionId = shippingOption.Id, CountryCode = country, Cost = 0m }]);
            builder.AddServiceRegion(warehouse, country);
            _fixture.DbContext.TaxGroupRates.Add(
                new TaxGroupRate { TaxGroupId = taxGroup.Id, CountryCode = country, TaxPercentage = 25m });
        }


        var baseRoot = builder.CreateProductRoot("Base Product", taxGroup);
        var baseProduct = builder.CreateProduct("Base Product Variant", baseRoot, price: 40m);
        builder.AddWarehouseToProductRoot(baseRoot, warehouse);
        builder.CreateProductWarehouse(baseProduct, warehouse, stock: 100);

        var offerTaxGroup = offerTaxRate is { } rate ? builder.CreateTaxGroup("Other VAT", rate) : taxGroup;
        var upsellRoot = builder.CreateProductRoot("Upsell Product", offerTaxGroup);
        var upsellProduct = builder.CreateProduct("Upsell Product Variant", upsellRoot, price: 12m);
        builder.AddWarehouseToProductRoot(upsellRoot, warehouse);
        builder.CreateProductWarehouse(upsellProduct, warehouse, stock: 100);

        var customer = builder.CreateCustomer("pending@example.com");
        var savedMethod = builder.CreateSavedPaymentMethod(customer, expiryYear: DateTime.UtcNow.Year + 2, isDefault: true);
        var invoice = builder.CreateInvoice(customerEmail: customer.Email, total: 48m, customer: customer);
        invoice.SubTotal = 40m;
        invoice.Tax = 8m;
        if (country != "GB")
        {
            invoice.ShippingAddress = builder.CreateTestAddress(countryCode: country);
            invoice.BillingAddress = builder.CreateTestAddress(countryCode: country);
        }

        var order = builder.CreateOrder(invoice, warehouse, shippingOption, status: OrderStatus.ReadyToFulfill);
        builder.CreateLineItem(order, product: baseProduct, name: "Base Product", quantity: 1, amount: 40m, taxRate: 20m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        _savedMethods.Setup(x => x.GetPaymentMethodAsync(savedMethod.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(savedMethod);
        _savedMethods.Setup(x => x.ChargeAsync(It.IsAny<ChargeSavedMethodParameters>(), It.IsAny<CancellationToken>()))
            .Returns(async (ChargeSavedMethodParameters p, CancellationToken _) =>
            {
                _charges.Add(p.Amount!.Value);
                var result = new CrudResult<PaymentResult> { ResultObject = _chargeOutcome };
                if (!_chargeOutcome.Success)
                    result.AddErrorMessage(_chargeOutcome.ErrorMessage!);
                return result;
            });

        var upsells = _fixture.GetService<IUpsellService>();
        var rule = await upsells.CreateAsync(new CreateUpsellParameters
        {
            Name = "Post-Purchase Offer",
            Heading = "Add this to your order",
            DisplayLocation = UpsellDisplayLocation.Confirmation,
            CheckoutMode = CheckoutUpsellMode.PostPurchase,
            TriggerRules =
            [
                new CreateUpsellTriggerRuleParameters
                {
                    TriggerType = UpsellTriggerType.SpecificProducts,
                    TriggerIds = [baseRoot.Id]
                }
            ],
            RecommendationRules =
            [
                new CreateUpsellRecommendationRuleParameters
                {
                    RecommendationType = UpsellRecommendationType.SpecificProducts,
                    RecommendationIds = [upsellRoot.Id]
                }
            ]
        });
        rule.Success.ShouldBeTrue();
        (await upsells.ActivateAsync(rule.ResultObject!.Id)).Success.ShouldBeTrue();

        var scenario = new Scenario(invoice.Id, order.Id, upsellProduct.Id, rule.ResultObject.Id, savedMethod.Id);
        // Paying the order opens the window and holds the order, exactly as it does for a webhook payment.
        (await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "stripe",
            TransactionId = "pi_checkout",
            Amount = 48m
        })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();

        var opened = (await _invoiceService.GetInvoiceAsync(invoice.Id))!;
        opened.Orders!.Single().Status.ShouldBe(OrderStatus.OnHold);
        opened.ExtendedData.ShouldContainKey("PostPurchaseEligible");

        return scenario;
    }

    private sealed record Scenario(Guid InvoiceId, Guid OrderId, Guid ProductId, Guid UpsellRuleId, Guid SavedMethodId);
}
