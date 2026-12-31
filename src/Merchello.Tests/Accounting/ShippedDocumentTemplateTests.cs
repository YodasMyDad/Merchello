using System.Text;
using System.Text.RegularExpressions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Accounting;

/// <summary>
/// Prints the starter layouts that the document editor offers, and every token that it lists, and checks that no token is left.
/// </summary>
public class ShippedDocumentTemplateTests : IClassFixture<ServiceTestFixture>
{
    private const string Editor = "src/Merchello/Client/src/settings/modals/document-template-modal.element.ts";

    private readonly ServiceTestFixture _fixture;

    public ShippedDocumentTemplateTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StarterLayoutsAndTokens_LeaveNoTokenInTheDocument(bool isFull)
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main warehouse", "GB");
        var invoice = builder.CreateInvoice("jane@example.com", total: 105m);
        if (isFull)
        {
            invoice.DueDate = new DateTime(2027, 1, 31, 0, 0, 0, DateTimeKind.Utc);
            invoice.PurchaseOrder = "PO-1";
            invoice.IsGift = true;
            invoice.GiftMessage = "Happy birthday";
        }
        else
        {
            invoice.BillingAddress = new();
            invoice.ShippingAddress = new();
        }

        var order = builder.CreateOrder(invoice, warehouse, builder.CreateShippingOption("Standard", warehouse, fixedCost: 5m));
        builder.CreateLineItem(order, name: "Teapot", quantity: 1, amount: 100m);
        await builder.SaveChangesAsync();

        var layouts = StarterLayouts();
        layouts.Count.ShouldBe(3);
        layouts.Add(string.Concat(DocumentTemplateTokenCatalog.GetPrintTokens().Select(t => $"<p>{t.Label}: {t.Token}</p>")));

        foreach (var (layout, number) in layouts.Select((layout, number) => (layout, number)))
        {
            var template = await _fixture.GetService<IDocumentTemplateService>().CreateAsync(new CreateDocumentTemplateParameters
            {
                Alias = $"shipped-{number}",
                Name = $"Shipped {number}",
                TemplateType = DocumentTemplateType.Print,
                EntityType = DocumentEntityType.Invoice,
                OutputFormat = DocumentOutputFormat.Html,
                TemplateContent = layout,
                PdfSettings = new DocumentTemplatePdfSettings { BankDetails = isFull ? "Sort code 00-00-00" : null }
            });
            template.Success.ShouldBeTrue();

            var document = await _fixture.GetService<IOrderDocumentRenderer>().RenderBatchPrintAsync(new RenderOrderDocumentParameters
            {
                InvoiceIds = [invoice.Id],
                TemplateId = template.ResultObject!.Id
            });

            var html = Encoding.UTF8.GetString(document.ShouldNotBeNull().Content);
            html.ShouldContain(invoice.InvoiceNumber);
            Regex.Matches(html, @"\{\{[^}]*\}\}|@(if|foreach|Model)\b|@[({]").Select(m => m.Value).ShouldBeEmpty();
        }
    }

    private static List<string> StarterLayouts()
    {
        var editor = File.ReadAllText(Path.Combine(RepositoryRoot.Path, Editor));
        var presets = Regex.Match(editor, @"PRINT_STARTER_PRESETS[^=]*= \{(.*?)\n\};", RegexOptions.Singleline).Groups[1].Value;
        return Regex.Matches(presets, "`([^`]+)`").Select(m => m.Groups[1].Value).ToList();
    }
}
