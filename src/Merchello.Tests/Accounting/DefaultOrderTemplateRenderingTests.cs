using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Accounting;

/// <summary>
/// Which template prints and exports orders when nobody names one. Each kind of document has its own default.
/// </summary>
public class DefaultOrderTemplateRenderingTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public DefaultOrderTemplateRenderingTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task Printing_UsesTheDefaultPackingSlip_AlthoughAnInvoiceTemplateIsADefaultToo()
    {
        var invoiceId = await SeedInvoiceAsync();
        (await PrintAsync(invoiceId)).FileName.ShouldStartWith("Invoice-");

        await CreateTemplateAsync("my-invoice", DocumentTemplateType.Print, DocumentEntityType.Invoice, DocumentOutputFormat.Pdf);
        (await PrintAsync(invoiceId)).FileName.ShouldStartWith("my-invoice-");

        await CreateTemplateAsync("my-packing-slip", DocumentTemplateType.Print, DocumentEntityType.Order, DocumentOutputFormat.Pdf);
        (await PrintAsync(invoiceId)).FileName.ShouldStartWith("my-packing-slip-");
    }

    [Fact]
    public async Task InvoiceOfTheCustomer_StaysAnInvoice_WhenAPackingSlipIsADefault()
    {
        var invoiceId = await SeedInvoiceAsync();
        await CreateTemplateAsync("my-packing-slip", DocumentTemplateType.Print, DocumentEntityType.Order, DocumentOutputFormat.Pdf);

        var document = await _fixture.GetService<IOrderDocumentRenderer>().RenderInvoicePdfAsync(invoiceId);

        document!.FileName.ShouldStartWith("Invoice-");
    }

    [Fact]
    public async Task Exporting_UsesTheDefaultForOrders_AlthoughAnInvoiceTemplateIsADefaultToo()
    {
        var invoiceId = await SeedInvoiceAsync();
        await CreateTemplateAsync("my-invoices", DocumentTemplateType.Export, DocumentEntityType.Invoice, DocumentOutputFormat.Xml);
        (await ExportAsync(invoiceId)).ContentType.ShouldStartWith("text/csv");

        await CreateTemplateAsync("my-orders", DocumentTemplateType.Export, DocumentEntityType.Order, DocumentOutputFormat.Json);
        (await ExportAsync(invoiceId)).ContentType.ShouldStartWith("application/json");
    }

    private async Task<Guid> SeedInvoiceAsync()
    {
        var data = _fixture.CreateDataBuilder();
        var invoice = data.CreateInvoiceWithOrders();
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return invoice.Id;
    }

    private async Task<RenderedDocumentResult> PrintAsync(Guid invoiceId) =>
        (await _fixture.GetService<IOrderDocumentRenderer>().RenderBatchPrintAsync(new RenderOrderDocumentParameters { InvoiceIds = [invoiceId] })).ShouldNotBeNull();

    private async Task<RenderedDocumentResult> ExportAsync(Guid invoiceId) =>
        (await _fixture.GetService<IOrderExportRenderer>().RenderExportAsync(new RenderOrderExportParameters { InvoiceIds = [invoiceId] })).ShouldNotBeNull();

    private int _sortOrder;

    /// <summary>
    /// The file name of a template with content starts with its alias. In the list, each template comes before the built-in ones and after the ones made earlier.
    /// </summary>
    private async Task CreateTemplateAsync(string alias, DocumentTemplateType type, DocumentEntityType entityType, DocumentOutputFormat format)
    {
        var result = await _fixture.GetService<IDocumentTemplateService>().CreateAsync(new CreateDocumentTemplateParameters
        {
            Alias = alias,
            Name = alias,
            TemplateType = type,
            EntityType = entityType,
            OutputFormat = format,
            TemplateContent = type == DocumentTemplateType.Print ? "<p>Text</p>" : null,
            PdfSettings = type == DocumentTemplateType.Print ? new DocumentTemplatePdfSettings() : null,
            IsDefault = true,
            IsEnabled = true,
            SortOrder = ++_sortOrder
        });
        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
    }
}
