using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.ExchangeRates.Models;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Upsells.Services.Parameters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Tests.Http;

/// <summary>
/// A store that sells a machine for 1500 and quotes it for less, while a promotion, a discount code and an automatic
/// upsell try to change every basket.
/// </summary>
public sealed class QuoteShop(MerchelloHttpFixture site)
{
    public const string MemberPassword = "Quote-Member-1!";

    /// <summary>The request that pays the current basket by purchase order.</summary>
    public static readonly object PurchaseOrder = new
    {
        providerAlias = Constants.PaymentProviders.Aliases.Manual,
        methodAlias = Constants.PaymentProviders.Aliases.PurchaseOrder,
        formData = new Dictionary<string, string> { [Constants.FormFields.PurchaseOrderNumber] = "PO-1" },
        acceptedTerms = true
    };

    private readonly string _id = Guid.NewGuid().ToString("N")[..8];
    private Guid _warehouseId;
    private Guid _taxGroupId;
    private Guid _promotionId;
    private Guid _codeId;
    private Guid _upsellId;

    public Product Machine { get; private set; } = null!;

    public Product Warranty { get; private set; } = null!;

    /// <summary>Delivery for 5. There is also "Courier" for 12.</summary>
    public Guid StandardId { get; private set; }

    /// <summary>Delivery for 25: more than the delivery charge of the quote.</summary>
    public Guid ExpressId { get; private set; }

    /// <summary>Delivery for 9, only to Northern Ireland.</summary>
    public Guid FerryId { get; private set; }

    public string DiscountCode => $"SAVE{_id}".ToUpperInvariant();

    private string BuyerEmail => $"buyer-{_id}@example.com";

    public async Task OpenAsync()
    {
        await site.SeedAsync(data =>
        {
            var warehouse = data.CreateWarehouse($"Quotes {_id}");
            data.AddServiceRegion(warehouse, "GB");
            StandardId = data.CreateShippingOption("Standard", warehouse, fixedCost: 5m).Id;
            data.CreateShippingOption("Courier", warehouse, fixedCost: 12m);
            ExpressId = data.CreateShippingOption("Express", warehouse, fixedCost: 25m, isNextDay: true).Id;
            var ferry = data.CreateShippingOption("Ferry", warehouse);
            ferry.FixedCost = null;
            ferry.SetShippingCosts([new ShippingCost { ShippingOptionId = ferry.Id, CountryCode = "GB", RegionCode = "NIR", Cost = 9m }]);
            FerryId = ferry.Id;
            var taxGroup = data.CreateTaxGroup($"VAT {_id}", 20m);
            _warehouseId = warehouse.Id;
            _taxGroupId = taxGroup.Id;
            Machine = CreateProduct("Machine", 1500m);
            Warranty = CreateProduct("Warranty", 30m);

            Product CreateProduct(string name, decimal price)
            {
                var root = data.CreateProductRoot($"{name} {_id}", taxGroup);
                var product = data.CreateProduct($"{name} {_id}", root, price: price);
                product.Sku = $"{name}-{_id}".ToUpperInvariant();
                data.AddWarehouseToProductRoot(root, warehouse);
                data.CreateProductWarehouse(product, warehouse, stock: 500);
                return product;
            }
        });

        await QueryAsync(db =>
        {
            db.Set<TaxGroupRate>().AddRange(
                new TaxGroupRate { TaxGroupId = _taxGroupId, CountryCode = "GB", RegionCode = "NIR", TaxPercentage = 5m },
                new TaxGroupRate { TaxGroupId = _taxGroupId, CountryCode = "GB", RegionCode = "WLS", TaxPercentage = 12m });
            return db.SaveChangesAsync();
        });
        await UseAsync<ICacheService, bool>(async cache =>
        {
            await cache.RemoveByTagAsync(Constants.CacheTags.Locations); // Seeding does not tell the site about new delivery countries
            return true;
        });
        _promotionId = await CreateDiscountAsync(DiscountMethod.Automatic);
        _codeId = await CreateDiscountAsync(DiscountMethod.Code);
        _upsellId = await UseAsync<IUpsellService, Guid>(async upsells =>
        {
            var created = await upsells.CreateAsync(new CreateUpsellParameters
            {
                Name = $"Warranty {_id}",
                Heading = "Protect your machine",
                AutoAddToBasket = true,
                TriggerRules = [new CreateUpsellTriggerRuleParameters { TriggerType = UpsellTriggerType.SpecificProducts, TriggerIds = [Machine.Id] }],
                RecommendationRules =
                [
                    new CreateUpsellRecommendationRuleParameters
                    {
                        RecommendationType = UpsellRecommendationType.SpecificProducts, RecommendationIds = [Warranty.Id]
                    }
                ]
            });
            created.Success.ShouldBeTrue();
            (await upsells.ActivateAsync(created.ResultObject!.Id)).Success.ShouldBeTrue();
            return created.ResultObject.Id;
        });
    }

    /// <summary>Ends the promotions, because other tests use the same site.</summary>
    public async Task CloseAsync()
    {
        await UseAsync<IDiscountService, bool>(async discounts =>
        {
            await discounts.DeactivateAsync(_promotionId);
            await discounts.DeactivateAsync(_codeId);
            return true;
        });
        await UseAsync<IUpsellService, bool>(async upsells => (await upsells.DeactivateAsync(_upsellId)).Success);
    }

    /// <summary>A quote with a cheaper machine, a bespoke item, a discount and its own delivery charge.</summary>
    public async Task<Quote> CreateQuoteAsync(Guid? customerId = null, Action<CreateDraftOrderDto>? change = null)
    {
        var storeCurrency = await UseAsync<IMerchelloStoreSettingsService, string>(async settings =>
            (await settings.GetRuntimeSettingsAsync()).Merchello.StoreCurrencyCode);
        return await UseAsync<IDraftOrderService, Quote>(async drafts =>
        {
            var dto = new CreateDraftOrderDto
            {
                CustomerId = customerId,
                CustomerEmail = BuyerEmail,
                CurrencyCode = storeCurrency,
                BillingAddress = CreateAddress(),
                ShippingAmount = 12.34m,
                DiscountAmount = 100m,
                LineItems =
                [
                    new CreateDraftOrderLineItemDto
                    {
                        ProductId = Machine.Id, WarehouseId = _warehouseId, Sku = Machine.Sku, Name = "Machine", Quantity = 2,
                        UnitPrice = 500.05m, TaxGroupId = _taxGroupId
                    },
                    new CreateDraftOrderLineItemDto
                    {
                        WarehouseId = _warehouseId, Sku = "BESPOKE", Name = "Bespoke stand", Quantity = 1, UnitPrice = 49.99m,
                        TaxGroupId = _taxGroupId, LineItemType = LineItemType.Custom
                    }
                ]
            };
            change?.Invoke(dto);
            var created = await drafts.CreateAsync(dto);
            created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(x => x.Message)));
            var link = await drafts.GeneratePaymentLinkAsync(new GenerateDraftPaymentLinkParameters
            {
                DraftOrderId = created.ResultObject!.Id, BaseOriginUrl = "https://localhost"
            });
            link.Success.ShouldBeTrue();
            var draft = (await drafts.GetByIdAsync(created.ResultObject.Id))!;
            return new Quote(draft.Id, link.ResultObject!.Token, Amounts.Of(draft), dto);
        });
    }

    /// <summary>Changes a quote, as staff do in the Backoffice.</summary>
    /// <returns>What it costs from then on.</returns>
    public Task<Amounts> ChangeQuoteAsync(Quote quote, Action<CreateDraftOrderDto> change) => UseAsync<IDraftOrderService, Amounts>(async drafts =>
    {
        change(quote.Draft);
        var changed = await drafts.UpdateAsync(quote.Id, quote.Draft);
        changed.Success.ShouldBeTrue(string.Join("; ", changed.Messages.Select(x => x.Message)));
        return Amounts.Of((await drafts.GetByIdAsync(quote.Id))!);
    });

    /// <summary>Changes the tax rate that the shop has for a region from now on.</summary>
    public Task ChangeTaxRateAsync(string regionCode, decimal rate) => UseAsync<ITaxService, bool>(async taxes =>
    {
        var regional = (await taxes.GetRatesForTaxGroup(_taxGroupId)).Single(x => x.RegionCode == regionCode);
        (await taxes.UpdateTaxGroupRate(regional.Id, rate)).Success.ShouldBeTrue();
        return true;
    });

    public AddressDto CreateAddress(string street = "1 High Street", string postalCode = "SW1A 1AA") => new()
    {
        Name = "Test Buyer", AddressOne = street, TownCity = "London", PostalCode = postalCode, CountryCode = "GB",
        Email = BuyerEmail, Phone = "02000000000"
    };

    /// <summary>An address in Northern Ireland, where the shop has another tax rate.</summary>
    public AddressDto CreateNorthernIrishAddress()
    {
        var address = CreateAddress("1 Royal Avenue", "BT1 1DA");
        address.RegionCode = "NIR";
        address.CountyState = "Northern Ireland";
        return address;
    }

    /// <summary>An address in Wales, where the shop has yet another tax rate.</summary>
    public AddressDto CreateWelshAddress()
    {
        var address = CreateAddress("5 Castle Street", "CF10 1AA");
        address.RegionCode = "WLS";
        address.CountyState = "Wales";
        return address;
    }

    /// <summary>Fills in an address in checkout, as the page does.</summary>
    /// <param name="browser">The buyer's browser.</param>
    /// <param name="address">Where the order goes.</param>
    /// <param name="billing">The billing address when it is another one.</param>
    /// <returns>What checkout then shows.</returns>
    public async Task<JsonElement> DeliverToAsync(HttpClient browser, AddressDto address, AddressDto? billing = null)
    {
        await PostOkAsync(browser, "/api/merchello/checkout/initialize", new
        {
            countryCode = address.CountryCode, regionCode = address.RegionCode, postalCode = address.PostalCode, autoSelectShipping = true
        });
        await PostOkAsync(browser, "/api/merchello/checkout/addresses", new
        {
            email = (billing ?? address).Email, billingAddress = billing ?? address, shippingAddress = address, shippingSameAsBilling = billing == null
        });
        return await browser.GetFromJsonAsync<JsonElement>("/api/merchello/checkout/state");
    }

    /// <summary>Opens the payment link as the page does, and returns the basket of the quote.</summary>
    public async Task<Guid> OpenLinkAsync(HttpClient browser, Quote quote)
    {
        var started = await SendAsync(browser, HttpMethod.Post, $"/api/merchello/checkout/draft/{quote.Token}/start");
        started.Status.ShouldBe(HttpStatusCode.OK, started.Body);
        return started.Json.GetProperty("basketId").GetGuid();
    }

    /// <summary>Opens the payment link as a person does: the page that the link shows sends itself.</summary>
    public async Task<Answer> OpenLandingPageAsync(HttpClient browser, Quote quote)
    {
        var url = $"/checkout/draft/{quote.Token}";
        var page = await SendAsync(browser, HttpMethod.Get, url);
        page.Status.ShouldBe(HttpStatusCode.OK, page.Body);
        var field = Regex.Match(page.Body, "<input type=\"hidden\" name=\"([^\"]+)\" value=\"([^\"]+)\"");
        using var sent = await browser.PostAsync(url, new FormUrlEncodedContent(
            field.Success ? [new(field.Groups[1].Value, WebUtility.HtmlDecode(field.Groups[2].Value))] : []));
        return new Answer(sent.StatusCode, await sent.Content.ReadAsStringAsync());
    }

    /// <summary>Loads the checkout page, which starts checkout for the address in the session. The test site has no page, so this asks the API.</summary>
    public async Task LoadPageAsync(HttpClient browser)
    {
        var state = await GetStateAsync(browser);
        var address = state.GetProperty("shippingAddress");
        await PostOkAsync(browser, "/api/merchello/checkout/initialize", new
        {
            countryCode = address.GetProperty("countryCode").GetString(), regionCode = address.GetProperty("regionCode").GetString(),
            autoSelectShipping = true, previousShippingSelections = state.GetProperty("selectedShippingOptions")
        });
    }

    /// <summary>Sets what the shop charges for paying by purchase order. The whole site has this, so set it back to 0.</summary>
    public Task SetPurchaseOrderFeeAsync(decimal amount) => UseAsync<IPaymentProviderManager, bool>(async providers =>
    {
        var manual = (await providers.GetProviderSettingsAsync()).Single(x => x.ProviderAlias == Constants.PaymentProviders.Aliases.Manual);
        var changed = await providers.UpdateMethodSettingAsync(manual.Id, Constants.PaymentProviders.Aliases.PurchaseOrder, new UpdatePaymentMethodSettingDto
        {
            FeeType = amount > 0m ? PaymentFeeType.FixedAmount : PaymentFeeType.None, FeeAmount = amount > 0m ? amount : null
        });
        changed.Success.ShouldBeTrue(string.Join("; ", changed.Messages.Select(x => x.Message)));
        return true;
    });

    /// <summary>Picks a payment method on the page.</summary>
    public Task ChoosePaymentMethodAsync(HttpClient browser, string methodAlias) =>
        PostOkAsync(browser, "/api/merchello/checkout/payment-method", new { providerAlias = Constants.PaymentProviders.Aliases.Manual, methodAlias });

    /// <summary>Everything checkout shows in this browser.</summary>
    public Task<JsonElement> GetStateAsync(HttpClient browser) => browser.GetFromJsonAsync<JsonElement>("/api/merchello/checkout/state");

    /// <summary>Makes a recovery link for a basket, as the email to a buyer who left has.</summary>
    /// <returns>The token in the link.</returns>
    public async Task<string> AbandonAsync(Guid basketId)
    {
        await UseAsync<IAbandonedCheckoutService, bool>(async abandoned =>
        {
            await abandoned.TrackCheckoutActivityAsync(await GetBasketAsync(basketId), BuyerEmail);
            return true;
        });
        var token = Guid.NewGuid().ToString("N");
        await QueryAsync(async db =>
        {
            var checkout = await db.AbandonedCheckouts.SingleAsync(x => x.BasketId == basketId);
            checkout.Status = AbandonedCheckoutStatus.Abandoned;
            checkout.RecoveryToken = token;
            checkout.RecoveryTokenExpiresUtc = DateTime.UtcNow.AddDays(7);
            return await db.SaveChangesAsync();
        });
        return token;
    }

    /// <summary>Opens a recovery link, and returns the basket it opened.</summary>
    public async Task<Guid> RecoverAsync(HttpClient browser, string token)
    {
        var recovered = await SendAsync(browser, HttpMethod.Get, $"/api/merchello/checkout/recover/{token}");
        recovered.Status.ShouldBe(HttpStatusCode.OK, recovered.Body);
        return recovered.Json.GetProperty("basket").GetProperty("id").GetGuid();
    }

    /// <summary>Picks a way of delivery, as the shopper must before paying.</summary>
    public async Task ChooseShippingAsync(HttpClient browser, int option = 0)
    {
        var state = await browser.GetFromJsonAsync<JsonElement>("/api/merchello/checkout/state?countryCode=GB");
        var selections = state.GetProperty("shippingGroups").EnumerateArray().ToDictionary(
            group => group.GetProperty("groupId").GetString()!,
            group => group.GetProperty("shippingOptions")[option].GetProperty("selectionKey").GetString()!);
        selections.ShouldNotBeEmpty("the shopper cannot choose a delivery");
        await PostOkAsync(browser, "/api/merchello/checkout/shipping", new { selections });
    }

    /// <summary>Makes the unpaid order of a basket, as going to a gateway does.</summary>
    /// <returns>The invoice.</returns>
    public async Task<Guid> PlaceUnpaidOrderAsync(HttpClient browser, Guid basketId)
    {
        var state = await browser.GetFromJsonAsync<JsonElement>("/api/merchello/checkout/state?countryCode=GB");
        var basket = await GetBasketAsync(basketId);
        var session = new CheckoutSession
        {
            BasketId = basketId,
            BillingAddress = basket.BillingAddress,
            ShippingAddress = basket.ShippingAddress,
            SelectedShippingOptions = state.GetProperty("shippingGroups").EnumerateArray().ToDictionary(
                group => group.GetProperty("groupId").GetGuid(),
                group => group.GetProperty("shippingOptions")[0].GetProperty("selectionKey").GetString()!)
        };
        return await UseAsync<IInvoiceService, Guid>(async invoices =>
        {
            var created = await invoices.CreateOrderFromBasketAsync(basket, session);
            created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(x => x.Message)));
            return created.ResultObject!.Id;
        });
    }

    /// <summary>The orders of this shop's buyer that are not cancelled.</summary>
    public async Task<List<Invoice>> GetOrdersAsync()
    {
        var invoices = await QueryAsync(db => db.Invoices.AsNoTracking().Where(x => !x.IsDeleted && !x.IsCancelled).ToListAsync());
        return invoices.Where(x => x.BillingAddress.Email == BuyerEmail).ToList();
    }

    /// <summary>Pays by purchase order.</summary>
    public async Task<Invoice> PayAsync(HttpClient browser)
    {
        await ChooseShippingAsync(browser);
        return await GetInvoiceAsync(await PostOkAsync(browser, "/api/merchello/checkout/process-direct-payment", PurchaseOrder));
    }

    /// <summary>Presses Pay, with what this browser chose before.</summary>
    /// <param name="browser">The browser.</param>
    /// <param name="quoteTotalShown">The total on the page, as Merchello's own page sends it. A page of the shop's own can leave it out.</param>
    public Task<Answer> TryPayAsync(HttpClient browser, decimal? quoteTotalShown = null)
    {
        var body = JsonSerializer.SerializeToNode(PurchaseOrder)!;
        body["quoteTotalShown"] = quoteTotalShown;
        return SendAsync(browser, HttpMethod.Post, "/api/merchello/checkout/process-direct-payment", body);
    }

    /// <summary>The invoice that a payment was for.</summary>
    public Task<Invoice> GetInvoiceAsync(JsonElement paid)
    {
        var invoiceId = paid.GetProperty("invoiceId").GetGuid();
        return QueryAsync(db => db.Invoices.AsNoTracking()
            .Include(x => x.Orders!).ThenInclude(x => x.LineItems)
            .SingleAsync(x => x.Id == invoiceId));
    }

    public async Task<JsonElement> PostOkAsync(HttpClient browser, string url, object body)
    {
        var answer = await SendAsync(browser, HttpMethod.Post, url, body);
        answer.Status.ShouldBe(HttpStatusCode.OK, $"{url}: {answer.Body}");
        return answer.Json;
    }

    public async Task<Answer> SendAsync(HttpClient browser, HttpMethod method, string url, object? body = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (body != null)
        {
            request.Content = JsonContent.Create(body);
        }

        using var response = await browser.SendAsync(request);
        return new Answer(response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    public Task<Basket> GetBasketAsync(Guid basketId) =>
        QueryAsync(db => db.Baskets.AsNoTracking().SingleAsync(x => x.Id == basketId));

    /// <summary>Creates a customer who can sign in with <see cref="MemberPassword"/>.</summary>
    public async Task<Member> CreateMemberAsync()
    {
        var email = $"member-{Guid.NewGuid():N}@example.com";
        await using var services = site.Services.CreateAsyncScope();
        var members = services.ServiceProvider.GetRequiredService<IMemberManager>();
        var identity = MemberIdentityUser.CreateNew(email, email, "Member", isApproved: true, name: "Test Member");
        (await members.CreateAsync(identity, MemberPassword)).Succeeded.ShouldBeTrue();
        var customer = await services.ServiceProvider.GetRequiredService<ICustomerService>().CreateAsync(
            new CreateCustomerParameters { Email = email, MemberKey = identity.Key, FirstName = "Test", LastName = "Member" });
        customer.Success.ShouldBeTrue();
        return new Member(customer.ResultObject!.Id, email);
    }

    public Task SignInAsync(HttpClient browser, Member member) =>
        PostOkAsync(browser, "/api/merchello/checkout/sign-in", new { email = member.Email, password = MemberPassword });

    public Task<string> CreateGiftCardAsync(decimal balance, string? currencyCode = null) => UseAsync<IGiftCardService, string>(async giftCards =>
    {
        var code = $"GC-{Guid.NewGuid():N}"[..16].ToUpperInvariant();
        var created = await giftCards.CreateGiftCardAsync(new CreateGiftCardParameters { InitialBalance = balance, CustomCode = code, CurrencyCode = currencyCode });
        created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(x => x.Message)));
        return code;
    });

    /// <summary>Sets what one euro is worth in the store's currency. The whole site has this, so give it back.</summary>
    /// <returns>The rates before.</returns>
    public async Task<ExchangeRateSnapshot?> SetRateAsync(decimal storeUnitsPerEuro)
    {
        var storeCurrency = await UseAsync<IMerchelloStoreSettingsService, string>(async settings =>
            (await settings.GetRuntimeSettingsAsync()).Merchello.StoreCurrencyCode);
        return await UseAsync<IExchangeRateCache, ExchangeRateSnapshot?>(async rates =>
        {
            var before = await rates.GetSnapshotAsync();
            await rates.SetSnapshotAsync(new ExchangeRateSnapshot(
                "test", storeCurrency, new Dictionary<string, decimal> { ["EUR"] = 1m / storeUnitsPerEuro }, DateTime.UtcNow));
            return before;
        });
    }

    public Task RestoreRatesAsync(ExchangeRateSnapshot? before) => UseAsync<IExchangeRateCache, bool>(async rates =>
    {
        await (before == null ? rates.InvalidateAsync() : rates.SetSnapshotAsync(before));
        return true;
    });

    public async Task<TResult> UseAsync<TService, TResult>(Func<TService, Task<TResult>> use) where TService : notnull
    {
        await using var services = site.Services.CreateAsyncScope();
        return await use(services.ServiceProvider.GetRequiredService<TService>());
    }

    public async Task<TResult> QueryAsync<TResult>(Func<MerchelloDbContext, Task<TResult>> query)
    {
        await using var services = site.Services.CreateAsyncScope();
        using var scope = services.ServiceProvider.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>().CreateScope();
        var result = await scope.ExecuteWithContextAsync(query);
        scope.Complete();
        return result;
    }

    private Task<Guid> CreateDiscountAsync(DiscountMethod method) => UseAsync<IDiscountService, Guid>(async discounts =>
    {
        var created = await discounts.CreateAsync(new CreateDiscountParameters
        {
            Name = $"{method} 10% {_id}",
            Category = DiscountCategory.AmountOffOrder,
            Method = method,
            Code = method == DiscountMethod.Code ? DiscountCode : null,
            ValueType = DiscountValueType.Percentage,
            Value = 10m,
            StartsAt = DateTime.UtcNow.AddDays(-1),
            RequirementType = DiscountRequirementType.MinimumPurchaseAmount,
            RequirementValue = 900m,
            CanCombineWithOrderDiscounts = true,
            CanCombineWithProductDiscounts = true,
            CanCombineWithShippingDiscounts = true
        });
        created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(x => x.Message)));
        return created.ResultObject!.Id;
    });

    /// <param name="Id">The draft order.</param>
    /// <param name="Token">The token in its payment link.</param>
    /// <param name="Amounts">What the merchant quoted.</param>
    /// <param name="Draft">What staff filled in.</param>
    public sealed record Quote(Guid Id, string Token, Amounts Amounts, CreateDraftOrderDto Draft);

    public sealed record Member(Guid CustomerId, string Email);

    public sealed record Answer(HttpStatusCode Status, string Body)
    {
        public JsonElement Json => JsonSerializer.Deserialize<JsonElement>(Body);
    }

    /// <summary>Every amount of a quote, basket or invoice. Discount is positive.</summary>
    public sealed record Amounts(string Lines, decimal Discount, decimal Shipping, decimal Tax, decimal Total)
    {
        public static Amounts Of(DraftOrder draft) => new(
            Describe(draft.LineItems.OrderBy(x => x.SortOrder).Select(x => (x.Sku, x.Quantity, x.UnitPrice))),
            draft.DiscountAmount,
            draft.ShippingAmount,
            draft.Tax,
            draft.Total);

        public static Amounts Of(Basket basket) => new(
            DescribeLines(basket.LineItems),
            Math.Abs(basket.Discount),
            basket.Shipping,
            basket.Tax,
            basket.Total);

        public static Amounts Of(Invoice invoice) => new(
            DescribeLines(invoice.Orders!.SelectMany(x => x.LineItems!)),
            Math.Abs(invoice.Discount),
            invoice.Orders!.Sum(x => x.ShippingCost),
            invoice.Tax,
            invoice.Total);

        private static string DescribeLines(IEnumerable<LineItem> lines) =>
            Describe(lines.Where(x => x.LineItemType != LineItemType.Discount).Select(x => (x.Sku, x.Quantity, x.Amount)));

        private static string Describe(IEnumerable<(string? Sku, int Quantity, decimal Price)> lines) =>
            string.Join(", ", lines.Select(x => FormattableString.Invariant($"{x.Quantity} x {x.Sku} @ {x.Price:0.00}")).Order());
    }
}
