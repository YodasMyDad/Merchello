using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Settings;

/// <summary>There is one default template for each kind of document, the same rule as in a config import.</summary>
public class DefaultDocumentTemplateTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public DefaultDocumentTemplateTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    private IDocumentTemplateService Service => _fixture.GetService<IDocumentTemplateService>();

    [Fact]
    public async Task NewDefault_ReplacesOnlyTheDefaultOfTheSameKind()
    {
        var invoice = await CreateAsync("invoice-one", DocumentEntityType.Invoice, isDefault: true);
        var shipment = await CreateAsync("shipment-one", DocumentEntityType.Shipment, isDefault: true);

        var newInvoice = await CreateAsync("invoice-two", DocumentEntityType.Invoice, isDefault: true);

        (await DefaultsAsync()).ShouldBe([newInvoice, shipment], ignoreOrder: true);
        (await DefaultsAsync()).ShouldNotContain(invoice);
    }

    [Fact]
    public async Task TemplateMadeTheDefault_ReplacesOnlyTheDefaultOfTheSameKind()
    {
        await CreateAsync("invoice-one", DocumentEntityType.Invoice, isDefault: true);
        var shipment = await CreateAsync("shipment-one", DocumentEntityType.Shipment, isDefault: true);
        var second = await CreateAsync("invoice-two", DocumentEntityType.Invoice, isDefault: false);

        await UpdateAsync(second, "invoice-two", DocumentEntityType.Invoice);

        (await DefaultsAsync()).ShouldBe([second, shipment], ignoreOrder: true);
    }

    [Fact]
    public async Task DefaultThatMovesToAnotherKind_ReplacesTheDefaultThere()
    {
        await CreateAsync("invoice-one", DocumentEntityType.Invoice, isDefault: true);
        var shipment = await CreateAsync("shipment-one", DocumentEntityType.Shipment, isDefault: true);

        await UpdateAsync(shipment, "shipment-one", DocumentEntityType.Invoice);

        (await DefaultsAsync()).ShouldBe([shipment]);
    }

    private async Task<Guid> CreateAsync(string alias, DocumentEntityType entityType, bool isDefault)
    {
        var result = await Service.CreateAsync(new CreateDocumentTemplateParameters
        {
            Alias = alias,
            Name = alias,
            TemplateType = DocumentTemplateType.Print,
            EntityType = entityType,
            OutputFormat = DocumentOutputFormat.Pdf,
            PdfSettings = new DocumentTemplatePdfSettings(),
            IsDefault = isDefault
        });
        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        return result.ResultObject!.Id;
    }

    private async Task UpdateAsync(Guid id, string alias, DocumentEntityType entityType)
    {
        var result = await Service.UpdateAsync(new UpdateDocumentTemplateParameters
        {
            Id = id,
            Alias = alias,
            Name = alias,
            TemplateType = DocumentTemplateType.Print,
            EntityType = entityType,
            OutputFormat = DocumentOutputFormat.Pdf,
            PdfSettings = new DocumentTemplatePdfSettings(),
            IsDefault = true,
            IsEnabled = true
        });
        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
    }

    private async Task<List<Guid>> DefaultsAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return db.DocumentTemplates.Where(t => t.IsDefault).Select(t => t.Id).ToList();
    }
}
