using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Tax.Services.Interfaces;
using Merchello.Core.Tax.Services.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Accounting.Services;

/// <summary>
/// A tax provider picks the rates by the date of the sale, and puts the sale in the tax return of that month.
/// </summary>
[Collection("Integration Tests")]
public class InvoiceEditTaxDateTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public InvoiceEditTaxDateTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task EditOfAnOlderInvoice_KeepsTheDateOfTheSale_InPreviewAndSave()
    {
        var soldAt = DateTime.UtcNow.AddDays(-10);
        var data = _fixture.CreateDataBuilder();
        var invoice = data.CreateInvoice(total: 120m);
        invoice.DateCreated = soldAt;
        var warehouse = data.CreateWarehouse("Main", "GB");
        var order = data.CreateOrder(invoice, warehouse, data.CreateShippingOption("Standard", warehouse, fixedCost: 0m), OrderStatus.Pending);
        data.CreateLineItem(order, null, name: "Coat", quantity: 1, amount: 100m, taxRate: 20m);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        List<TaxOrchestrationRequest> requests = [];
        var orchestration = new Mock<ITaxOrchestrationService>();
        orchestration
            .Setup(x => x.CalculateAsync(Capture.In(requests), It.IsAny<CancellationToken>()))
            .ReturnsAsync((TaxOrchestrationRequest request, CancellationToken _) => TaxOrchestrationResult.Provider(
                "avalara",
                TaxCalculationResult.Successful(
                    totalTax: 20m,
                    lineResults: [.. request.LineItems.Select(l => new LineTaxResult { Sku = l.Sku, TaxRate = 20m, TaxAmount = 20m, IsTaxable = true })],
                    shippingTax: 0m,
                    isEstimated: false)));
        var edits = ActivatorUtilities.CreateInstance<InvoiceEditService>(_fixture.ServiceProvider, orchestration.Object);
        var request = new EditInvoiceDto { EditReason = "Corrected" };

        (await edits.PreviewInvoiceEditAsync(invoice.Id, request)).ShouldNotBeNull();
        var edit = await edits.EditInvoiceAsync(new EditInvoiceParameters { InvoiceId = invoice.Id, Request = request, AuthorName = "Staff" });

        edit.Success.ShouldBeTrue(edit.ErrorMessage);
        requests.Count.ShouldBe(2);
        requests.ShouldAllBe(r => r.TransactionDate!.Value.Date == soldAt.Date);
    }
}
