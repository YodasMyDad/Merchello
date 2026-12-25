using System.Text.Json;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Tests.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Mcp.Review;

/// <summary>
/// Ordinary values for every kind of proposal. They are applied, or refused when staging with a reason that says what to send.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class McpProposalRealValuesTests(MerchelloHttpFixture site)
{
    private readonly McpProposalReviewHost _host = new(site);

    private const string Bill = "\"billingAddress\":{\"name\":\"Zoë O'Brien-Müller\",\"addressOne\":\"5 High St\",\"townCity\":\"York\",\"postalCode\":\"YO1 1AA\",\"countryCode\":\"GB\",\"email\":\"{u}@example.com\"}";

    private static readonly (McpActionKind Kind, string Json, string? Refusal)[] Cases =
    [
        (McpActionKind.CreateProduct, """{"rootName":"Crème brûlée {u}","price":19.99,"costOfGoods":7.1234,"sku":"SKU-{u}","gtin":"5012345678900","description":"<p>Soft &amp; warm 😀</p>","pageTitle":"Crème | Shop","metaDescription":"x","shoppingFeedBrand":"L'Oréal","googleShoppingFeedCategory":"Food, Beverages & Tobacco > Food Items"}""", null),
        (McpActionKind.CreateProduct, """{"rootName":"T-shirt {u}","price":25,"initialStock":5,"options":[{"name":"Size","values":[{"name":"S"},{"name":"M"}]},{"name":"Colour","values":[{"name":"Rouge foncé","hexValue":"#8b0000"},{"name":"黒","skuSuffix":"BLK"}]}]}""", null),
        (McpActionKind.CreateProduct, """{"rootName":"قميص {u}","price":0}""", null),
        (McpActionKind.CreateProduct, """{"rootName":"E-book {u}","price":4.5,"isDigitalProduct":true,"digitalDeliveryMethod":"InstantDownload","downloadLinkExpiryDays":0,"maxDownloadsPerLink":0}""", null),
        (McpActionKind.CreateProduct, """{"rootName":"Yen {u}","price":1234.5}""", null),
        (McpActionKind.CreateProduct, """{"rootName":"Plain {u}","price":1,"options":[]}""", null),
        (McpActionKind.UpdateProduct, """{"productRootId":"{root}","rootUpdates":{"rootName":"Mug {u} – 12 oz (355 ml)","description":null,"pageTitle":"{long150}","metaDescription":"{long160}"}}""", "rootUpdates.pageTitle is 150 characters long. The limit is 100."),
        (McpActionKind.UpdateProduct, """{"productRootId":"{root}","variantUpdates":[{"variantId":"{variant}","price":21.989,"costOfGoods":3.3333,"onSale":true,"previousPrice":29.95,"hsCode":"6109100010"}]}""", null),
        (McpActionKind.UpdateProduct, """{"productRootId":"{root}","rootUpdates":{},"variantUpdates":[{"variantId":"{variant}","hsCode":"6912.00","stockUpdates":[{"warehouseId":"{wh}","stock":0,"reorderPoint":null}]}]}""", null),
        (McpActionKind.UpdateProduct, """{"productRootId":"{root}","rootUpdates":{"description":"{long20000}"}}""", null),
        (McpActionKind.BulkCatalogUpdate, """{"productIds":["{variant}"],"priceAdjustment":{"mode":"percent","value":12.5}}""", null),
        (McpActionKind.BulkCatalogUpdate, """{"productIds":["{variant}"],"priceAdjustment":{"mode":"percent","value":-33.3333}}""", null),
        (McpActionKind.BulkCatalogUpdate, """{"productIds":["{variant}"],"priceAdjustment":{"mode":"set","value":9.995}}""", null),
        (McpActionKind.BulkCatalogUpdate, """{"productIds":["{variant}"],"stockAdjustment":{"warehouseId":"{wh}","mode":"delta","quantity":3},"addCollectionIds":[]}""", null),
        (McpActionKind.Discount, """{"name":"Été {u}","category":"AmountOffOrder","method":"Code","code":"ETE{u}","valueType":"Percentage","value":12.5}""", null),
        (McpActionKind.Discount, """{"name":"A {u}","category":"AmountOffOrder","method":"Automatic","valueType":"Percentage","value":33.33,"requirementType":"None","requirementValue":null,"code":null,"endsAt":null}""", null),
        (McpActionKind.Discount, """{"name":"B {u}","category":"AmountOffProducts","method":"Automatic","valueType":"FixedAmount","value":5,"requirementType":"MinimumQuantity","requirementValue":3}""", null),
        (McpActionKind.Discount, """{"name":"C {u}","category":"FreeShipping","method":"Automatic","valueType":"Free","value":0,"freeShippingConfig":{"countryScope":"AllCountries"}}""", null),
        (McpActionKind.Discount, """{"name":"D {u}","category":"FreeShipping","method":"Automatic","freeShippingConfig":{"countryScope":"SelectedCountries","countryCodes":["GB","IE"],"excludeRatesOverValue":25}}""", null),
        (McpActionKind.Discount, """{"name":"D2 {u}","category":"FreeShipping","method":"Automatic","valueType":"Free","value":0}""", "freeShippingConfig is required"),
        (McpActionKind.Discount, """{"name":"E {u}","category":"BuyXGetY","method":"Automatic","valueType":"Free","value":0,"buyXGetYConfig":{"buyTriggerType":"MinimumQuantity","buyTriggerValue":2,"getQuantity":1,"getValueType":"Free","getValue":0}}""", null),
        (McpActionKind.Discount, """{"name":"E2 {u}","category":"BuyXGetY","method":"Automatic","valueType":"Percentage","value":0,"buyXGetYConfig":{"buyTriggerType":"MinimumQuantity","buyTriggerValue":2,"getQuantity":1,"getValueType":"Percentage","getValue":50}}""", null),
        (McpActionKind.Discount, """{"name":"F {u}","category":"AmountOffOrder","method":"Code","code":"F{u}","valueType":"Percentage","value":10,"totalUsageLimit":0}""", "totalUsageLimit must be greater than 0"),
        (McpActionKind.Discount, """{"name":"G {u}","category":"AmountOffOrder","method":"Code","code":"été-{u}","valueType":"Percentage","value":10,"requirementType":"MinimumPurchaseAmount","requirementValue":0}""", null),
        (McpActionKind.Discount, """{"name":"H {u}","category":"AmountOffOrder","method":"Automatic","valueType":"Percentage","value":10,"startsAt":"2027-01-01T00:00:00Z","endsAt":"2027-02-01T00:00:00Z","buyXGetYConfig":null,"freeShippingConfig":null}""", null),
        (McpActionKind.Discount, """{"name":"I {u}","category":"AmountOffOrder","method":"Automatic","valueType":"Percentage","value":10,"startsAt":"2020-01-01T00:00:00Z","endsAt":"2020-02-01T00:00:00Z"}""", null),
        (McpActionKind.EmailConfiguration, """{"name":"Commande {u}","topic":"order.created","templatePath":"OrderConfirmation.cshtml","toExpression":"{{order.customerEmail}}, sales@example.com","subjectExpression":"Votre commande n° {{order.orderNumber}} 🎉","ccExpression":null,"fromExpression":"Shop <shop@example.com>","attachmentAliases":[]}""", null),
        (McpActionKind.UpsellRule, """{"name":"Up {u}","heading":"You’ll love these 😍","message":null,"endsAt":null,"displayLocation":31}""", null),
        (McpActionKind.ManageCollection, """{"name":"Männer & Frauen's {u}"}""", null),
        (McpActionKind.ManageProductType, """{"name":"Typ für {u}"}""", null),
        (McpActionKind.ManageFilterGroup, """{"name":"Farbe {u}","filters":[{"name":"Grün","hexColour":"#0F0"},{"name":"Rot","hexColour":null},{"name":"Blau","hexColour":"#0000ffcc"}]}""", null),
        (McpActionKind.ManageMarket, """{"name":"Schweiz {u}","currencyCode":"CHF","countryCodes":["CH","LI"],"percentageAdjustment":-2.5,"defaultCulture":"de-CH","pricesIncludeTax":null}""", null),
        (McpActionKind.ManageMarket, """{"name":"Adj {u}","currencyCode":"SEK","countryCodes":["SE"],"percentageAdjustment":2.125}""", null),
        (McpActionKind.ManagePriceList, """{"name":"Trade {u}","currencyCode":"JPY","entries":[{"productId":"{variant}","price":1200,"compareAtPrice":1500.5}]}""", null),
        (McpActionKind.ManagePriceList, """{"name":"Trade2 {u}","currencyCode":"KWD","assignments":[],"startsAtUtc":null,"entries":[{"productId":"{variant}","price":1.125,"minQuantity":10}]}""", null),
        (McpActionKind.IssueGiftCard, """{"initialBalance":50,"currencyCode":"JPY","batchNumber":"{u}","personalMessage":"Joyeux anniversaire ! 🎂\nÀ bientôt","recipientName":"José","recipientEmail":"j@example.com"}""", null),
        (McpActionKind.IssueGiftCard, """{"initialBalance":1.125,"currencyCode":"KWD","batchNumber":"{u}"}""", null),
        (McpActionKind.IssueGiftCard, """{"initialBalance":25.5}""", null),
        (McpActionKind.IssueGiftCard, """{"initialBalance":25.5,"currencyCode":"eur","expirationDate":"2027-12-31T00:00:00Z"}""", null),
        (McpActionKind.ProductBundle, """{"productId":"{variant}","isBundle":true,"components":[{"componentProductId":"{other}","quantity":2,"priceAdjustment":-1.5}]}""", null),
        (McpActionKind.ProductTranslation, """{"productRootId":"{root}","culture":"ar-SA","rootName":"كوب {u}","description":"<p>نص</p>","optionTranslations":[]}""", null),
        (McpActionKind.ProductTranslation, """{"productRootId":"{root}","culture":"zh-Hant-TW","rootName":"馬克杯 {u}","rootUrl":"馬克杯-{u}"}""", null),
        (McpActionKind.CreateDraftOrder, """{"customerEmail":"a@example.com","currencyCode":"USD","shippingAmount":4.95,"lineItems":[{"productId":"{variant}","name":"Mug","quantity":2,"unitPrice":9.99}]}""", null),
        (McpActionKind.CreateDraftOrder, """{"customerEmail":"a@example.com","lineItems":[{"productId":"{variant}","name":"Mug","quantity":2,"unitPrice":9.99}]}""", null),
        (McpActionKind.CreateDraftOrder, """{"customerEmail":"a@example.com","currencyCode":"JPY","lineItems":[{"productId":"{variant}","name":"Mug","quantity":2,"unitPrice":900}]}""", null),
        (McpActionKind.CreateDraftOrder, """{"customerEmail":"a@example.com","currencyCode":"GBP","taxExempt":true,"purchaseOrder":"PO-1/2","notes":"Ring twice\nThanks","lineItems":[{"name":"Fabric per metre","quantity":7,"unitPrice":3.333}]}""", "has more decimals than the currency GBP has"),
        (McpActionKind.CreateManualOrder, "{" + Bill + ""","customItems":[{"name":"Käse","price":4.99,"quantity":1}]}""", null),
        (McpActionKind.CreateManualOrder, "{" + Bill + ""","shippingAddress":{},"customItems":[{"name":"One","price":4.99,"cost":2,"quantity":1,"isPhysicalProduct":false}]}""", null),
        (McpActionKind.CreateManualOrder, """{"billingAddress":{"name":"Phone buyer {u}","addressOne":"5 High St","townCity":"York","postalCode":"YO1 1AA","countryCode":"GB","phone":"+44 20 7946 0000"},"customItems":[{"name":"One","price":4.99,"quantity":1}]}""", "billingAddress.email is required"),
        (McpActionKind.AddOrderNote, """{"invoiceId":"{invoice}","text":"Customer's wife called: 'leave with n° 5' ☎\nSecond line","visibleToCustomer":false}""", null),
        (McpActionKind.TaxSetup, """{"taxGroups":[{"name":"VAT {u}","taxPercentage":20,"rates":[{"countryCode":"US","regionCode":"NY","taxPercentage":8.88},{"countryCode":"DE","taxPercentage":19}]}]}""", null),
        (McpActionKind.TaxSetup, """{"taxGroups":[{"name":"NYC {u}","taxPercentage":0,"rates":[{"countryCode":"US","regionCode":"NY","taxPercentage":8.875}]}]}""", null),
        (McpActionKind.TaxSetup, """{"taxGroups":[{"name":"NYC5 {u}","taxPercentage":0,"rates":[{"countryCode":"US","regionCode":"NY","taxPercentage":8.87555}]}]}""", "taxGroups[0].rates[0].taxPercentage 8.87555 has too many decimals, so it would be stored as 8.8756. The limit is 4 decimals."),
        (McpActionKind.TaxSetup, """{"taxGroups":[{"name":"Rates {u}","taxPercentage":5.5,"rates":[]}],"shippingTaxOverrides":[],"manualProviderSettings":{}}""", null),
        (McpActionKind.TaxSetup, """{"shippingTaxOverrides":[{"countryCode":"{cc}","shippingTaxGroupId":null}]}""", null),
        (McpActionKind.WarehouseAndShippingSetup, """{"supplier":{"name":"Müller GmbH {u}","code":null,"contactEmail":"info@example.com"},"warehouse":{"name":"Köln {u}","address":{"addressOne":"Domstraße 1","townCity":"Köln","postalCode":"50667","countryCode":"DE"}},"serviceRegions":[{"countryCode":"*"},{"countryCode":"US","regionCode":"AK","isExcluded":true}],"shippingOptions":[{"name":"Standard","fixedCost":4.95,"daysFrom":1,"daysTo":1}]}""", null),
        (McpActionKind.WarehouseAndShippingSetup, """{"warehouseId":"{wh}","shippingOptions":[{"name":"Same day {u}","fixedCost":9,"daysFrom":0,"daysTo":0}]}""", "needs daysFrom of 1 or more"),
        (McpActionKind.WarehouseAndShippingSetup, """{"warehouseId":"{wh}","shippingOptions":[{"name":"Next day {u}","fixedCost":null,"isNextDay":true,"daysFrom":0,"daysTo":1,"costs":[{"countryCode":"GB","cost":0},{"countryCode":"*","cost":9.5}]}]}""", null),
        (McpActionKind.WarehouseAndShippingSetup, """{"warehouseId":"{wh}","shippingOptions":[{"name":"Tiers {u}","fixedCost":3,"weightTiers":[{"countryCode":"GB","minWeightKg":0,"maxWeightKg":2.5,"surcharge":0},{"countryCode":"GB","minWeightKg":2.5,"maxWeightKg":10,"surcharge":4},{"countryCode":"GB","minWeightKg":10,"surcharge":9},{"countryCode":"*","minWeightKg":0,"surcharge":1}]}]}""", null),
        (McpActionKind.WarehouseAndShippingSetup, """{"warehouseId":"{wh}","shippingOptions":[{"name":"Postcodes {u}","fixedCost":3,"postcodeRules":[{"countryCode":"GB","pattern":"IV","matchType":"Prefix","action":"Block"},{"countryCode":"GB","pattern":"BT","matchType":"Prefix","action":"Surcharge","surcharge":6.5},{"countryCode":"GB","pattern":"IM1","matchType":"OutcodeRange","action":"Block","surcharge":0},{"countryCode":"US","pattern":"99500-99999","matchType":"NumericRange","action":"Surcharge","surcharge":12}]}]}""", "Invalid UK outcode range pattern"),
        (McpActionKind.WarehouseAndShippingSetup, """{"warehouseId":"{wh}","shippingOptions":[{"name":"Outcode {u}","fixedCost":3,"postcodeRules":[{"countryCode":"GB","pattern":"IV21-IV28","matchType":"OutcodeRange","action":"surcharge","surcharge":5}]}]}""", null),
        (McpActionKind.UpdateStoreSettings, """{"store":{"name":"Zoë’s Café {u}","email":"hallo@example.com","phone":"+49 (0)221 123","websiteUrl":"https://www.example.com/shop?x=1","address":"5 High St\nYork","invoiceNumberPrefix":"INV-"}}""", null),
        (McpActionKind.UpdateStoreSettings, """{"store":{"phone":"1{u}","websiteUrl":"https://müller.example","email":"info@müller.example"}}""", null),
        (McpActionKind.UpdateStoreSettings, """{"store":{"phone":"2{u}","websiteUrl":"www.example.com"}}""", "store.websiteUrl must be a full HTTP or HTTPS address"),
        (McpActionKind.UpdateStoreSettings, """{"store":{"phone":"3{u}","websiteUrl":"","email":""}}""", null),
        (McpActionKind.UpdateStoreSettings, """{"store":{"phone":"4{u}"},"policies":{"termsUrl":"/terms","privacyUrl":"https://example.com/privacy"},"checkout":{}}""", null),
        (McpActionKind.UpdateStoreSettings, """{"store":{"phone":"5{u}"},"policies":{"termsUrl":"terms-and-conditions"}}""", "policies.termsUrl must be a full HTTP or HTTPS address"),
        (McpActionKind.UpdateStoreSettings, """{"store":{"phone":"6{u}"},"email":{"defaultFromAddress":"shop@example.com","defaultFromName":"Zoë’s Café 😀","theme":{"primaryColor":"#0AF","textColor":"#111111","fontFamily":"'Helvetica Neue', Arial, sans-serif"}}}""", null),
        (McpActionKind.UpdateStoreSettings, """{"store":{"phone":"7{u}"},"email":{"theme":{"fontFamily":"\"Helvetica Neue\", Arial"}}}""", "email.theme.fontFamily can only have"),
        (McpActionKind.UpdateStoreSettings, """{"store":{"phone":"8{u}"},"email":{"theme":{"primaryColor":"red"}}}""", "email.theme.primaryColor must be a hex colour"),
        (McpActionKind.UpdateStoreSettings, """{"store":{"phone":"9{u}"},"checkout":{"primaryColor":"rgb(0,0,0)","headingFontFamily":"Playfair Display","logoMaxWidth":200,"headerBackgroundColor":null,"orderTerms":{"showCheckbox":true,"checkboxText":"I agree to the {terms} & {privacy}"}},"abandonedCheckout":{"abandonmentThresholdHours":0.5}}""", null),
        (McpActionKind.StoreSetup, """{"storeName":"Neu {u}","storeCurrencyCode":"{currency}","defaultShippingCountry":"DE","storeWebsiteUrl":"","storeEmail":null}""", "storeWebsiteUrl cannot be cleared"),
        (McpActionKind.StoreSetup, """{"storeName":"Neu2 {u}","storeCurrencyCode":"{currency}","defaultShippingCountry":"GB","storeWebsiteUrl":"www.example.com","storeEmail":"a@example.com"}""", "storeWebsiteUrl must be a full HTTP or HTTPS address"),
        (McpActionKind.ProviderHandoff, """{"category":"payment","alias":"manual","displayName":"Überweisung – Bank’s","configuration":{}}""", null),
        (McpActionKind.ProviderHandoff, """{"category":"payment","alias":"paypal","displayName":"PayPal"}""", null)
    ];

    [Fact]
    public async Task OrdinaryValues_AreAppliedOrRefusedWithAReason()
    {
        await _host.AllowMoreWarehousesAsync();
        Guid root = default, variant = default, other = default, warehouse = default, invoice = default;
        await _host.SeedAsync(d =>
        {
            var w = d.CreateWarehouse($"W {Guid.NewGuid():N}"[..20], "GB");
            d.CreateShippingOption("Standard", w);
            var r = d.CreateProductRoot($"R {Guid.NewGuid():N}"[..20]);
            var p = d.CreateProduct("Only", r, 19.99m);
            p.Sku = Guid.NewGuid().ToString("N")[..12];
            p.CostOfGoods = 4.1234m;
            d.AddWarehouseToProductRoot(r, w);
            d.CreateProductWarehouse(p, w, 50);
            var r2 = d.CreateProductRoot($"R2 {Guid.NewGuid():N}"[..20]);
            var p2 = d.CreateProduct("Only", r2, 5m);
            p2.Sku = Guid.NewGuid().ToString("N")[..12];
            d.AddWarehouseToProductRoot(r2, w);
            d.CreateProductWarehouse(p2, w, 50);
            var i = d.CreateInvoice(total: 12m);
            (root, variant, other, warehouse, invoice) = (r.Id, p.Id, p2.Id, w.Id, i.Id);
        });
        var problems = new List<string>();
        foreach (var (kind, template, refusal) in Cases)
        {
            var json = template
                .Replace("{root}", root.ToString()).Replace("{variant}", variant.ToString()).Replace("{other}", other.ToString())
                .Replace("{wh}", warehouse.ToString()).Replace("{invoice}", invoice.ToString()).Replace("{cc}", "PT")
                .Replace("{currency}", "USD").Replace("{long20000}", new string('d', 20000)).Replace("{long150}", new string('p', 150))
                .Replace("{long160}", new string('m', 160)).Replace("{u}", Guid.NewGuid().ToString("N")[..6]);
            var arguments = JsonDocument.Parse(json).RootElement;
            try
            {
                if (refusal != null)
                {
                    (await _host.RefusedAsync(kind, arguments)).ShouldContain(refusal);
                    continue;
                }

                var result = await _host.ApplyAsync(
                    await _host.StageAsync(kind, arguments),
                    new Dictionary<string, string> { ["clientSecret"] = "x1", ["clientId"] = "x2", ["webhookId"] = "x3" });
                result.Succeeded.ShouldBeTrue(result.ErrorMessage);
            }
            catch (Exception ex)
            {
                problems.Add($"{kind} {template[..Math.Min(template.Length, 210)]}: {ex.Message.ReplaceLineEndings(" ")}");
            }
        }

        problems.ShouldBeEmpty();
    }

    [Fact]
    public async Task ApprovedTaxRateWithThreeDecimals_IsStoredAndUsedForTax()
    {
        var name = $"NYC {Guid.NewGuid().ToString("N")[..6]}";
        var result = await _host.ApplyAsync(await _host.StageAsync(McpActionKind.TaxSetup, new
        {
            taxGroups = new[]
            {
                new { name, taxPercentage = 4.4375m, rates = new[] { new { countryCode = "US", regionCode = "NY", taxPercentage = 8.875m } } }
            }
        }));
        result.Succeeded.ShouldBeTrue(result.ErrorMessage);

        var group = await _host.QueryAsync(db => db.TaxGroups.AsNoTracking().Include(g => g.Rates).SingleAsync(g => g.Name == name));
        group.TaxPercentage.ShouldBe(4.4375m);
        group.Rates.Single().TaxPercentage.ShouldBe(8.875m);

        Guid rootId = default, productId = default;
        await _host.SeedAsync(d =>
        {
            var root = d.CreateProductRoot(name);
            (rootId, productId) = (root.Id, d.CreateProduct("Only", root, 1000m).Id);
        });
        await _host.QueryAsync(db => db.RootProducts.Where(r => r.Id == rootId).ExecuteUpdateAsync(r => r.SetProperty(x => x.TaxGroupId, group.Id)));
        var product = await _host.QueryAsync(db => db.Products.AsNoTracking().Include(p => p.ProductRoot).SingleAsync(p => p.Id == productId));

        await using var scope = site.Services.CreateAsyncScope();
        var settings = await scope.ServiceProvider.GetRequiredService<IMerchelloStoreSettingsService>().GetRuntimeSettingsAsync();
        var checkout = scope.ServiceProvider.GetRequiredService<ICheckoutService>();
        var basket = checkout.CreateBasket(settings.Merchello.StoreCurrencyCode, settings.Merchello.CurrencySymbol);
        basket.LineItems.Add(checkout.CreateLineItem(product, 1));
        await checkout.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = "US",
            RegionCode = "NY",
            ShippingAmountOverride = 0m
        });

        basket.LineItems.Single().TaxRate.ShouldBe(8.875m);
        basket.Tax.ShouldBe(88.75m); // 88.80 with a rate of two decimals
    }
}
