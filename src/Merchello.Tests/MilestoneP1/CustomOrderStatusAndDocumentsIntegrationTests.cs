using System.Text;
using System.Xml.Linq;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.MilestoneP1;

[Collection("Integration Tests")]
public class CustomOrderStatusAndDocumentsIntegrationTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public CustomOrderStatusAndDocumentsIntegrationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task CustomOrderStatusService_Crud_Assignment_And_DeleteUnlinksSafely()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Workshop WH", "GB");
        var customer = dataBuilder.CreateCustomer("craft@example.com", "Sam", "Craft");
        var invoice = dataBuilder.CreateInvoice("craft@example.com", total: 120m, customer: customer);
        var shippingOption = dataBuilder.CreateShippingOption("Courier", warehouse, fixedCost: 5m);
        var order = dataBuilder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.ReadyToFulfill);
        await dataBuilder.SaveChangesAsync();

        var service = _fixture.GetService<ICustomOrderStatusService>();

        // Create
        var created = await service.CreateAsync(new CreateCustomOrderStatusParameters
        {
            Alias = "awaiting-engraving",
            Name = "Awaiting Engraving",
            ColorHex = "#8b5cf6",
            MappedOrderStatus = OrderStatus.Processing,
            SortOrder = 10,
            IsActive = true
        });
        created.Success.ShouldBeTrue();
        created.ResultObject.ShouldNotBeNull();

        // Duplicate alias blocked
        var duplicate = await service.CreateAsync(new CreateCustomOrderStatusParameters
        {
            Alias = "awaiting-engraving",
            Name = "Duplicate",
            ColorHex = "#000000"
        });
        duplicate.Success.ShouldBeFalse();

        // Invalid hex color blocked
        var badColor = await service.CreateAsync(new CreateCustomOrderStatusParameters
        {
            Alias = "bad-color",
            Name = "Bad Color",
            ColorHex = "not-a-color"
        });
        badColor.Success.ShouldBeFalse();

        // Assign to order + sync mapped status
        var assigned = await service.AssignToOrderAsync(new AssignCustomOrderStatusParameters
        {
            OrderId = order.Id,
            CustomOrderStatusId = created.ResultObject!.Id,
            Reason = "Sent to engraving desk",
            SyncMappedOrderStatus = true
        });
        assigned.Success.ShouldBeTrue();
        assigned.ResultObject!.CustomOrderStatusId.ShouldBe(created.ResultObject.Id);
        assigned.ResultObject.Status.ShouldBe(OrderStatus.Processing);

        // Verify persisted via InvoiceService.GetInvoiceAsync
        var invoiceService = _fixture.GetService<IInvoiceService>();
        var reloaded = await invoiceService.GetInvoiceAsync(invoice.Id);
        reloaded!.Orders!.First().CustomOrderStatus.ShouldNotBeNull();
        reloaded.Orders!.First().CustomOrderStatus!.Alias.ShouldBe("awaiting-engraving");

        // Delete custom status -> order remains intact with null CustomOrderStatusId
        var deleted = await service.DeleteAsync(created.ResultObject.Id);
        deleted.Success.ShouldBeTrue();

        var afterDelete = await invoiceService.GetInvoiceAsync(invoice.Id);
        afterDelete!.Orders!.First().CustomOrderStatusId.ShouldBeNull();
    }

    [Fact]
    public async Task DocumentTemplates_And_Renderers_GenerateValidPdfCsvXmlJson_AndBlockTraversal()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("London WH", "GB");
        // Include spreadsheet formula injection attempt in customer name to verify neutralization!
        var customer = dataBuilder.CreateCustomer("buyer@example.com", "=CMD|' /C calc'!A0", "Smith");
        var invoice = dataBuilder.CreateInvoice("buyer@example.com", total: 95.00m, customer: customer);
        invoice.BillingAddress.Name = "=CMD|' /C calc'!A0 Smith";
        invoice.PaymentFee = 2.50m;
        var shippingOption = dataBuilder.CreateShippingOption("Express", warehouse, fixedCost: 5m);
        var order = dataBuilder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.ReadyToFulfill);
        var walletLine = dataBuilder.CreateLineItem(order, name: "Leather Wallet", quantity: 2, amount: 45.00m);
        walletLine.Sku = "WALLET-01";
        await dataBuilder.SaveChangesAsync();

        var templateService = _fixture.GetService<IDocumentTemplateService>();
        var allTemplates = await templateService.GetAllAsync();
        allTemplates.Count.ShouldBeGreaterThanOrEqualTo(6);

        // Path traversal rejected
        var unsafeTemplate = await templateService.CreateAsync(new CreateDocumentTemplateParameters
        {
            Alias = "bad-path",
            Name = "Bad Path",
            TemplateType = DocumentTemplateType.Print,
            OutputFormat = DocumentOutputFormat.Html,
            ViewPath = "~/Views/Merchello/Print/../../appsettings.json"
        });
        unsafeTemplate.Success.ShouldBeFalse();

        // Built-in template cannot be deleted
        var builtInInvoice = allTemplates.First(t => t.Alias == DocumentTemplateService.InvoicePdfAlias);
        var deleteBuiltIn = await templateService.DeleteAsync(builtInInvoice.Id);
        deleteBuiltIn.Success.ShouldBeFalse();

        // Valid custom template CRUD
        var customCreated = await templateService.CreateAsync(new CreateDocumentTemplateParameters
        {
            Alias = "custom-erp-xml",
            Name = "Custom ERP XML",
            TemplateType = DocumentTemplateType.Export,
            OutputFormat = DocumentOutputFormat.Xml,
            ViewPath = "~/Views/Merchello/Export/ErpXml.cshtml"
        });
        customCreated.Success.ShouldBeTrue();
        (await templateService.DeleteAsync(customCreated.ResultObject!.Id)).Success.ShouldBeTrue();

        // Render PDF Invoice, Packing Slip, and Consolidated Warehouse Pick List via real PDFsharp 6.2.4
        var docRenderer = _fixture.GetService<IOrderDocumentRenderer>();

        var invoicePdf = await docRenderer.RenderInvoicePdfAsync(invoice.Id);
        invoicePdf.ShouldNotBeNull();
        invoicePdf!.ContentType.ShouldBe("application/pdf");
        Encoding.ASCII.GetString(invoicePdf.Content, 0, 5).ShouldBe("%PDF-");

        var packingSlipPdf = await docRenderer.RenderPackingSlipPdfAsync(order.Id, hidePrices: true);
        packingSlipPdf.ShouldNotBeNull();
        Encoding.ASCII.GetString(packingSlipPdf!.Content, 0, 5).ShouldBe("%PDF-");

        var pickListPdf = await docRenderer.RenderBatchPrintAsync(new RenderOrderDocumentParameters
        {
            InvoiceIds = [invoice.Id],
            TemplateAlias = DocumentTemplateService.PickListPdfAlias
        });
        pickListPdf.ShouldNotBeNull();
        Encoding.ASCII.GetString(pickListPdf!.Content, 0, 5).ShouldBe("%PDF-");

        // Render CSV (with formula-injection neutralization), XML, and JSON exports
        var exportRenderer = _fixture.GetService<IOrderExportRenderer>();

        var csv = await exportRenderer.RenderExportAsync(new RenderOrderExportParameters
        {
            InvoiceIds = [invoice.Id],
            TemplateAlias = DocumentTemplateService.OrdersCsvAlias
        });
        csv.ShouldNotBeNull();
        var csvText = Encoding.UTF8.GetString(csv!.Content);
        csvText.ShouldContain("InvoiceNumber");
        csvText.ShouldContain("'=CMD|"); // Neutralized formula prefix!

        var xml = await exportRenderer.RenderExportAsync(new RenderOrderExportParameters
        {
            InvoiceIds = [invoice.Id],
            TemplateAlias = DocumentTemplateService.OrdersXmlAlias
        });
        xml.ShouldNotBeNull();
        var xdoc = XDocument.Parse(Encoding.UTF8.GetString(xml!.Content));
        xdoc.Root!.Name.LocalName.ShouldBe("Orders");
        xdoc.Descendants("InvoiceNumber").First().Value.ShouldBe(invoice.InvoiceNumber);

        var json = await exportRenderer.RenderExportAsync(new RenderOrderExportParameters
        {
            InvoiceIds = [invoice.Id],
            TemplateAlias = DocumentTemplateService.OrdersJsonAlias
        });
        json.ShouldNotBeNull();
        var jsonText = Encoding.UTF8.GetString(json!.Content);
        jsonText.ShouldContain(invoice.InvoiceNumber);
        jsonText.ShouldContain("WALLET-01");
    }
}
