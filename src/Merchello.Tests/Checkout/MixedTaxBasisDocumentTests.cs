using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Email;
using Merchello.Core.Email.Attachments;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Notifications.Base;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Protocols.UCP.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Webhooks.Handlers;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Services.Interfaces;
using Merchello.Email.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Html;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// What a shopper or another system is shown after checkout. Two list products (100 + 20% VAT) and one store product
/// (100 + 5% VAT), 10% off. On an invoice with both kinds of price every line is shown the way the totals are, so the
/// lines add up to the subtotal. An invoice with one kind of price is shown as it is stored.
/// </summary>
[Collection("Integration Tests")]
public class MixedTaxBasisDocumentTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    /// <summary>The unit price and line total of the list product, the price of the store product, and the totals.</summary>
    public static TheoryData<bool, bool, bool, decimal[]> Invoices => new()
    {
        // store gross, list gross, exempt buyer, [list unit, list total, store total, subtotal, discount, total]
        { true, false, false, [120m, 240m, 105m, 345m, 34.5m, 310.5m] },
        { false, true, false, [120m, 240m, 105m, 345m, 34.5m, 310.5m] },
        { true, false, true, [100m, 200m, 100m, 300m, 30m, 270m] },
        { false, true, true, [100m, 200m, 100m, 300m, 30m, 270m] },
        // Tax in every price, and a buyer who does not pay it: the prices without tax.
        { true, true, true, [100m, 200m, 100m, 300m, 30m, 270m] },
        // One kind of price that was charged as it is: the stored prices.
        { true, true, false, [120m, 240m, 105m, 345m, 34.5m, 310.5m] },
        { false, false, false, [100m, 200m, 100m, 300m, 30m, 310.5m] },
        { false, false, true, [100m, 200m, 100m, 300m, 30m, 270m] }
    };

    [Theory]
    [MemberData(nameof(Invoices))]
    public async Task OrderStatusPage(bool storeGross, bool listGross, bool isExempt, decimal[] shown)
    {
        using var store = await CreateStoreAsync(storeGross, listGross);
        var invoice = await CheckOutAsync(store, isExempt);
        var orderStatus = fixture.GetService<IOrderStatusLookupService>();

        var page = await orderStatus.GetOrderStatusByTokenAsync(await orderStatus.GenerateOrderStatusTokenAsync(invoice));

        page.ShouldNotBeNull();
        var listLine = page.LineItems.Single(li => li.ProductId == store.ListProduct.Id);
        var storeLine = page.LineItems.Single(li => li.ProductId == store.StoreProduct.Id);
        new[] { listLine.DisplayUnitPrice, listLine.DisplayLineTotal, storeLine.DisplayLineTotal, page.SubTotal, page.Discount, page.Total }
            .ShouldBe(shown);
        listLine.FormattedDisplayLineTotal.ShouldBe(Money(shown[1]));
        page.FormattedSubTotal.ShouldBe(Money(shown[3]));
    }

    [Theory]
    [MemberData(nameof(Invoices))]
    public async Task ConfirmationPage(bool storeGross, bool listGross, bool isExempt, decimal[] shown)
    {
        using var store = await CreateStoreAsync(storeGross, listGross);
        var invoice = await CheckOutAsync(store, isExempt);

        var page = await fixture.GetService<IOrderConfirmationService>().GetOrderConfirmationAsync(invoice.Id);

        page.ShouldNotBeNull();
        var listLine = page.LineItems.Single(li => li.ProductId == store.ListProduct.Id);
        var storeLine = page.LineItems.Single(li => li.ProductId == store.StoreProduct.Id);
        new[] { listLine.UnitPrice, listLine.LineTotal, storeLine.LineTotal, page.SubTotal, page.Discount, page.Total }.ShouldBe(shown);
        page.LineItems.Where(li => li.LineItemType == LineItemType.Discount).Sum(li => li.LineTotal).ShouldBe(-shown[4]);
    }

    [Theory]
    [MemberData(nameof(Invoices))]
    public async Task PdfInvoiceAndPrintTemplates(bool storeGross, bool listGross, bool isExempt, decimal[] shown)
    {
        using var store = await CreateStoreAsync(storeGross, listGross);
        var invoice = await CheckOutAsync(store, isExempt);
        var (pdfService, rows) = RecordingPdfService.Create(fixture.GetService<IPdfService>());
        var renderer = ActivatorUtilities.CreateInstance<PdfOrderDocumentRenderer>(fixture.GetService<IServiceProvider>(), pdfService);

        (await renderer.RenderInvoicePdfAsync(invoice.Id)).ShouldNotBeNull();

        AssertDrawn(rows, store, shown);

        // The same through a merchant's own print template, and a packing slip with prices.
        var template = await fixture.GetService<IDocumentTemplateService>().CreateAsync(new CreateDocumentTemplateParameters
        {
            Alias = "own-invoice",
            Name = "Own invoice",
            TemplateType = DocumentTemplateType.Print,
            EntityType = DocumentEntityType.Invoice,
            OutputFormat = DocumentOutputFormat.Html,
            TemplateContent = "{{block:lineItems}}{{block:totals}}"
        });
        template.Success.ShouldBeTrue();
        var html = Encoding.UTF8.GetString((await renderer.RenderBatchPrintAsync(new RenderOrderDocumentParameters
        {
            InvoiceIds = [invoice.Id],
            TemplateId = template.ResultObject!.Id
        }))!.Content);
        foreach (var amount in shown)
        {
            System.Net.WebUtility.HtmlDecode(html).ShouldContain(Money(amount));
        }

        rows.Clear();
        (await renderer.RenderPackingSlipPdfAsync(invoice.Orders!.Single().Id, hidePrices: false)).ShouldNotBeNull();
        rows.ShouldContain(row => row.Contains(store.ListProduct.Name!) && row.Contains(Money(shown[1])));
    }

    /// <summary>
    /// The Tax % column holds the tax that was charged, and an amount added after tax has a row, so the rows add up.
    /// </summary>
    [Theory]
    [InlineData(false, "20%", "5%", 1.25)]
    [InlineData(true, "0%", "0%", -1.25)]
    public async Task DocumentsAndEmails_ShowTheTaxChargedAndAdjustmentsAfterTax(bool isExempt, string listRate, string storeRate, double adjustment)
    {
        using var store = await CreateStoreAsync(storeGross: true, listGross: true);
        var invoiceId = (await CheckOutAsync(store, isExempt)).Id;
        await using (var db = fixture.CreateDbContext())
        {
            var stored = await db.Invoices.SingleAsync(i => i.Id == invoiceId);
            stored.Total += (decimal)adjustment;
            stored.ExtendedData = new Dictionary<string, object>(stored.ExtendedData) { [Constants.ExtendedDataKeys.PostTaxAdjustmentsAmount] = (decimal)adjustment };
            db.Entry(stored).Property(i => i.ExtendedData).IsModified = true;
            await db.SaveChangesAsync();
        }

        await using var read = fixture.CreateDbContext();
        var invoice = await read.Invoices.AsNoTracking().Include(i => i.Payments).Include(i => i.Orders)!.ThenInclude(o => o.LineItems).SingleAsync(i => i.Id == invoiceId);
        var order = invoice.Orders!.Single();
        order.Invoice = invoice;
        var shown = adjustment < 0 ? "-£1.25" : "£1.25";
        var currencyService = fixture.GetService<ICurrencyService>();
        var (pdfService, rows) = RecordingPdfService.Create(fixture.GetService<IPdfService>());
        var renderer = ActivatorUtilities.CreateInstance<PdfOrderDocumentRenderer>(fixture.GetService<IServiceProvider>(), pdfService);

        // The tax column is off unless the merchant turns it on.
        (await fixture.GetService<IDocumentTemplateService>().CreateAsync(new CreateDocumentTemplateParameters
        {
            Alias = "own-pdf",
            Name = "Own PDF",
            TemplateType = DocumentTemplateType.Print,
            EntityType = DocumentEntityType.Invoice,
            PdfSettings = new DocumentTemplatePdfSettings { ShowTaxColumn = true }
        })).Success.ShouldBeTrue();
        (await renderer.RenderInvoicePdfAsync(invoiceId, "own-pdf")).ShouldNotBeNull();
        rows.ShouldContain(row => row.StartsWith(store.ListProduct.Name!) && row.Contains($"| {listRate} |"));
        rows.ShouldContain(row => row.StartsWith(store.StoreProduct.Name!) && row.Contains($"| {storeRate} |"));
        AssertAdjustment();

        (await new InvoiceSavedPdfAttachment(pdfService, NullLogger<InvoiceSavedPdfAttachment>.Instance, currencyService)
            .GenerateAsync(CreateModel(new InvoiceSavedNotification(invoice)))).ShouldNotBeNull();
        AssertAdjustment();
        (await new OrderInvoicePdfAttachment(pdfService, NullLogger<OrderInvoicePdfAttachment>.Instance, currencyService)
            .GenerateAsync(CreateModel(new OrderCreatedNotification(order)))).ShouldNotBeNull();
        AssertAdjustment();

        var template = await fixture.GetService<IDocumentTemplateService>().CreateAsync(new CreateDocumentTemplateParameters
        {
            Alias = "own-invoice",
            Name = "Own invoice",
            TemplateType = DocumentTemplateType.Print,
            EntityType = DocumentEntityType.Invoice,
            OutputFormat = DocumentOutputFormat.Html,
            TemplateContent = "{{block:lineItems}}{{block:totals}}",
            PdfSettings = new DocumentTemplatePdfSettings { ShowTaxColumn = true }
        });
        var html = System.Net.WebUtility.HtmlDecode(Encoding.UTF8.GetString((await renderer.RenderBatchPrintAsync(new RenderOrderDocumentParameters
        {
            InvoiceIds = [invoiceId],
            TemplateId = template.ResultObject!.Id
        }))!.Content));
        html.ShouldContain($">{listRate}<");
        html.ShouldContain($">{storeRate}<");
        html.ShouldContain($"<td>Adjustments</td><td class=\"num\">{shown}</td>");

        Render(CreateMjmlHelper(currencyService).OrderSummary(invoice)).ShouldContain($">{shown}<");
        var ownCopy = fixture.GetService<ICustomEmailCopyRenderer>().Render(
            new EmailConfiguration { Name = "Own copy", Topic = Constants.EmailTopics.InvoiceCreated, UseCustomCopy = true, BodyContent = "<p>Hello</p>", IncludeOrderSummary = true },
            CreateModel(new InvoiceSavedNotification(invoice)),
            typeof(InvoiceSavedNotification),
            new EmailStoreContext { Name = "Store", CurrencyCode = "GBP", CurrencySymbol = "£" },
            new EmailThemeSettings());
        System.Net.WebUtility.HtmlDecode(ownCopy.Html).ShouldContain($">{shown}<");
        var csv = Encoding.UTF8.GetString((await new OrderLineItemsCsvAttachment(NullLogger<OrderLineItemsCsvAttachment>.Instance, currencyService)
            .GenerateAsync(CreateModel(new OrderCreatedNotification(order))))!.Content);
        csv.ShouldContain(isExempt ? ",GBP,0.00," : ",GBP,20.00,");

        void AssertAdjustment()
        {
            rows[rows.IndexOf("Adjustments:") + 1].ShouldBe(shown);
            rows.Clear();
        }
    }

    [Theory]
    [MemberData(nameof(Invoices))]
    public async Task EmailsAndTheirAttachments(bool storeGross, bool listGross, bool isExempt, decimal[] shown)
    {
        using var store = await CreateStoreAsync(storeGross, listGross);
        var invoice = await CheckOutAsync(store, isExempt);
        var order = invoice.Orders!.Single();
        var currencyService = fixture.GetService<ICurrencyService>();
        var mjml = CreateMjmlHelper(currencyService);

        var summary = Render(mjml.OrderSummary(invoice));
        foreach (var amount in new[] { shown[1], shown[2], shown[3], shown[4], shown[5] })
        {
            summary.ShouldContain($">{(amount == shown[4] ? "-" : "")}{Money(amount)}");
        }

        // A shipment holds one of the two list products.
        var shipped = invoice.Orders!.SelectMany(o => o.LineItems!).Single(li => li.ProductId == store.ListProduct.Id);
        Render(mjml.InvoiceLineItemsTable(order.LineItems!, invoice)).ShouldContain($">{Money(shown[1])}<");
        shipped.Quantity = 1;
        Render(mjml.InvoiceLineItemsTable([shipped], invoice)).ShouldContain($">{Money(shown[0])}<");
        shipped.Quantity = 2;

        var saved = new InvoiceSavedNotification(invoice);
        var ownCopy = fixture.GetService<ICustomEmailCopyRenderer>().Render(
            new EmailConfiguration { Name = "Own copy", Topic = Constants.EmailTopics.InvoiceCreated, UseCustomCopy = true, BodyContent = "<p>Hello</p>", IncludeOrderSummary = true },
            CreateModel(saved),
            typeof(InvoiceSavedNotification),
            new EmailStoreContext { Name = "Store", CurrencyCode = "GBP", CurrencySymbol = "£" },
            new EmailThemeSettings());
        foreach (var amount in new[] { shown[1], shown[2], shown[3], shown[4], shown[5] })
        {
            System.Net.WebUtility.HtmlDecode(ownCopy.Html).ShouldContain(Money(amount));
        }

        order.Invoice = invoice;
        var (pdfService, rows) = RecordingPdfService.Create(fixture.GetService<IPdfService>());
        (await new InvoiceSavedPdfAttachment(pdfService, NullLogger<InvoiceSavedPdfAttachment>.Instance, currencyService)
            .GenerateAsync(CreateModel(saved))).ShouldNotBeNull();
        AssertDrawn(rows, store, shown);
        rows.Clear();
        (await new OrderInvoicePdfAttachment(pdfService, NullLogger<OrderInvoicePdfAttachment>.Instance, currencyService)
            .GenerateAsync(CreateModel(new OrderCreatedNotification(order)))).ShouldNotBeNull();
        AssertDrawn(rows, store, shown);
        var csv = Encoding.UTF8.GetString((await new OrderLineItemsCsvAttachment(NullLogger<OrderLineItemsCsvAttachment>.Instance, currencyService)
            .GenerateAsync(CreateModel(new OrderCreatedNotification(order))))!.Content);
        csv.ShouldContain($"{Money(shown[0])},{Money(shown[1])},GBP");
    }

    [Theory]
    [MemberData(nameof(Invoices))]
    public async Task WebhooksAndShoppingAgents_KeepTheirFields(bool storeGross, bool listGross, bool isExempt, decimal[] shown)
    {
        using var store = await CreateStoreAsync(storeGross, listGross);
        var invoice = await CheckOutAsync(store, isExempt);
        var order = invoice.Orders!.Single();
        order.Invoice = invoice;
        var isMixed = storeGross != listGross;
        var storedPrice = listGross ? 120m : 100m;

        var sent = new List<JsonNode>();
        var webhooks = new Mock<IWebhookService>();
        webhooks
            .Setup(w => w.QueueDeliveryAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback((string _, object payload, Guid? _, string? _, CancellationToken _) => sent.Add(JsonSerializer.SerializeToNode(payload, JsonSerializerOptions.Web)!))
            .ReturnsAsync(Guid.NewGuid());
        var handler = new WebhookNotificationHandler(webhooks.Object, Options.Create(new WebhookSettings()), NullLogger<WebhookNotificationHandler>.Instance);
        await handler.HandleAsync(new InvoiceSavedNotification(invoice), CancellationToken.None);
        await handler.HandleAsync(new OrderCreatedNotification(order), CancellationToken.None);

        sent.Count.ShouldBe(2);
        foreach (var lines in new[] { sent[0]["orders"]![0]!["lineItems"]!, sent[1]["lineItems"]! })
        {
            var line = lines.AsArray().Single(li => (string?)li!["sku"] == store.ListProduct.Sku)!.AsObject();
            line["amount"]!.GetValue<decimal>().ShouldBe(storedPrice);
            line["lineItemType"]!.GetValue<string>().ShouldBe("Product");
            line.ContainsKey("displayAmount").ShouldBe(isMixed);
            line.ContainsKey("pricesIncludeTax").ShouldBe(isMixed);
            if (isMixed)
            {
                line["pricesIncludeTax"]!.GetValue<bool>().ShouldBe(listGross);
                line["displayAmount"]!.GetValue<decimal>().ShouldBe(shown[0]);
                line["displayLineTotal"]!.GetValue<decimal>().ShouldBe(shown[1]);
                lines.AsArray().Sum(li => li!["displayLineTotal"]!.GetValue<decimal>()).ShouldBe(shown[5]); // discounts are lines below zero
            }
        }

        var ucp = fixture.GetService<IUcpOrderMapper>().MapInvoiceToUcpOrder(invoice, "2026-01-11", "https://shop.example.com");
        var ucpLine = ucp["line_items"]!.AsArray().Single(li => (string?)li!["item"]!["id"] == store.ListProduct.Id.ToString())!.AsObject();
        ucpLine["item"]!["price"]!.GetValue<long>().ShouldBe((long)(storedPrice * 100m));
        ucpLine["totals"]![0]!["amount"]!.GetValue<long>().ShouldBe((long)(storedPrice * 200m));
        ucpLine.ContainsKey("display_subtotal").ShouldBe(isMixed);
        ucpLine["item"]!.AsObject().ContainsKey("display_price").ShouldBe(isMixed);
        if (isMixed)
        {
            ucpLine["item"]!["display_price"]!.GetValue<long>().ShouldBe((long)(shown[0] * 100m));
            ucpLine["display_subtotal"]!.GetValue<long>().ShouldBe((long)(shown[1] * 100m));
        }
    }

    private static void AssertDrawn(List<string> rows, MixedTaxBasisStore store, decimal[] shown)
    {
        rows.ShouldContain(row => row.StartsWith(store.ListProduct.Name!) && row.Contains(Money(shown[0])) && row.EndsWith(Money(shown[1])));
        rows.ShouldContain(row => row.StartsWith(store.StoreProduct.Name!) && row.EndsWith(Money(shown[2])));
        rows[rows.IndexOf("Subtotal:") + 1].ShouldBe(Money(shown[3]));
        rows[rows.IndexOf("Discount:") + 1].ShouldBe($"-{Money(shown[4])}");
        rows[rows.IndexOf("Total:") + 1].ShouldStartWith(Money(shown[5]));
    }

    private static string Money(decimal amount) => $"£{amount:0.00}";

    private Task<MixedTaxBasisStore> CreateStoreAsync(bool storeGross, bool listGross) =>
        MixedTaxBasisStore.CreateAsync(fixture, "GBP", storeGross, listGross, listPrice: listGross ? 120m : 100m, storePrice: storeGross ? 105m : 100m);

    private async Task<Invoice> CheckOutAsync(MixedTaxBasisStore store, bool isExempt)
    {
        var created = await store.CheckOutAsync(await store.FillBasketAsync(isExempt ? store.ExemptBuyer : store.Buyer, 2, 1, MixedTaxBasisStore.PercentageCode));
        await using var db = fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking().Include(i => i.Payments).Include(i => i.Orders)!.ThenInclude(o => o.LineItems).SingleAsync(i => i.Id == created.Id);
    }

    private static EmailModel<T> CreateModel<T>(T notification) where T : MerchelloNotification => new()
    {
        Notification = notification,
        Store = new EmailStoreContext { Name = "Store", CurrencyCode = "GBP", CurrencySymbol = "£" },
        Configuration = new EmailConfiguration { Name = "Test" }
    };

    private static MjmlHelper CreateMjmlHelper(ICurrencyService currencyService)
    {
        var services = new ServiceCollection()
            .AddSingleton(currencyService)
            .AddSingleton<IOptions<MerchelloSettings>>(Options.Create(new MerchelloSettings { StoreCurrencyCode = "GBP" }))
            .AddSingleton<IOptions<EmailSettings>>(Options.Create(new EmailSettings()))
            .BuildServiceProvider();
        var html = new Mock<IHtmlHelper>();
        html.SetupGet(h => h.ViewContext).Returns(new ViewContext { HttpContext = new DefaultHttpContext { RequestServices = services } });
        return new MjmlHelper(html.Object);
    }

    private static string Render(IHtmlContent content)
    {
        using var writer = new StringWriter();
        content.WriteTo(writer, HtmlEncoder.Default);
        return System.Net.WebUtility.HtmlDecode(writer.ToString());
    }
}
