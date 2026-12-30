using Merchello.Core;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.Locality.Dtos;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.MilestoneP2;

[Collection("Integration Tests")]
public class DraftOrderIntegrationTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public DraftOrderIntegrationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task CreatePaymentLinkQuotePdfAndConvertToInvoice_EndToEndWorks()
    {
        var draftService = _fixture.GetService<IDraftOrderService>();
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse();
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 10m);
        var customer = dataBuilder.CreateCustomer("b2b@acme.example");
        var root = dataBuilder.CreateProductRoot("Industrial Valve");
        var variant = dataBuilder.CreateProduct("Industrial Valve - 2in", root, price: 250m);
        dataBuilder.AddWarehouseToProductRoot(root, warehouse);
        dataBuilder.CreateProductWarehouse(variant, warehouse, stock: 20);
        await dataBuilder.SaveChangesAsync();

        var createRes = await draftService.CreateAsync(new CreateDraftOrderDto
        {
            CustomerId = customer.Id,
            CustomerEmail = customer.Email,
            BillingAddress = new AddressDto
            {
                Name = "Acme Corp",
                AddressOne = "500 Factory Rd",
                TownCity = "Chicago",
                PostalCode = "60601",
                CountryCode = "US",
                Email = customer.Email
            },
            ShippingSameAsBilling = true,
            SelectedShippingOptionId = shippingOption.Id,
            ShippingAmount = 15m,
            DiscountAmount = 50m,
            DiscountDescription = "Volume rebate",
            ReserveInventory = true,
            ReserveInventoryMinutes = 1440,
            PurchaseOrder = "PO-ACME-77",
            LineItems =
            [
                new CreateDraftOrderLineItemDto
                {
                    ProductId = variant.Id,
                    WarehouseId = warehouse.Id,
                    Sku = variant.Sku,
                    Name = variant.Name ?? "Industrial Valve",
                    Quantity = 2,
                    UnitPrice = 250m,
                    IsTaxable = false
                }
            ]
        });

        createRes.Success.ShouldBeTrue();
        var draft = createRes.ResultObject!;
        draft.Status.ShouldBe(DraftOrderStatus.Open);
        draft.SubTotal.ShouldBe(500m);
        draft.Total.ShouldBe(465m); // 500 - 50 + 15

        // Verify temporary inventory reservation incremented ReservedStock
        await using (var db = _fixture.CreateDbContext())
        {
            var pw = await db.ProductWarehouses.AsNoTracking()
                .SingleAsync(x => x.ProductId == variant.Id && x.WarehouseId == warehouse.Id);
            pw.ReservedStock.ShouldBe(2);
        }

        // Generate expiring payment link
        var linkRes = await draftService.GeneratePaymentLinkAsync(new GenerateDraftPaymentLinkParameters
        {
            DraftOrderId = draft.Id,
            ExpiryMinutes = 120,
            BaseOriginUrl = "https://store.example.com"
        });
        linkRes.Success.ShouldBeTrue();
        linkRes.ResultObject!.Token.ShouldNotBeNullOrWhiteSpace();
        linkRes.ResultObject.PaymentLinkUrl.ShouldContain("/checkout/draft/");

        var byToken = await draftService.GetByTokenAsync(linkRes.ResultObject.Token);
        byToken.ShouldNotBeNull();
        byToken!.Status.ShouldBe(DraftOrderStatus.LinkSent);

        // Render Quote PDF
        var pdfDoc = await draftService.RenderQuotePdfAsync(draft.Id);
        pdfDoc.ShouldNotBeNull();
        pdfDoc!.Content.Length.ShouldBeGreaterThan(100);
        System.Text.Encoding.ASCII.GetString(pdfDoc.Content, 0, 5).ShouldBe("%PDF-");

        // Convert atomically to live Invoice + Order
        var convertRes = await draftService.ConvertToInvoiceAsync(new ConvertDraftOrderParameters
        {
            DraftOrderId = draft.Id,
            MarkAsPaid = true,
            PaymentProviderAlias = "manual",
            PerformedBy = "Admin"
        });
        convertRes.Success.ShouldBeTrue();
        var invoice = convertRes.ResultObject!;
        invoice.Source.ShouldNotBeNull().Type.ShouldBe(Constants.InvoiceSources.Draft);
        invoice.PurchaseOrder.ShouldBe("PO-ACME-77");
        invoice.Total.ShouldBe(465m);

        var completedDraft = await draftService.GetByIdAsync(draft.Id);
        completedDraft!.Status.ShouldBe(DraftOrderStatus.Completed);
        completedDraft.ConvertedInvoiceId.ShouldBe(invoice.Id);
    }

    [Fact]
    public async Task DraftOrderExpiration_ReleasesReservedStock_AndGdprAndMergePreserveFinancialIntegrity()
    {
        var draftService = _fixture.GetService<IDraftOrderService>();
        var privacyService = _fixture.GetService<ICustomerPrivacyService>();
        var mergeService = _fixture.GetService<ICustomerMergeService>();
        var dataBuilder = _fixture.CreateDataBuilder();

        var warehouse = dataBuilder.CreateWarehouse();
        var sourceCustomer = dataBuilder.CreateCustomer("merge-src@example.com");
        var targetCustomer = dataBuilder.CreateCustomer("merge-tgt@example.com");
        var root = dataBuilder.CreateProductRoot("Test Widget");
        var variant = dataBuilder.CreateProduct("Test Widget", root, price: 40m);
        dataBuilder.AddWarehouseToProductRoot(root, warehouse);
        dataBuilder.CreateProductWarehouse(variant, warehouse, stock: 10);
        await dataBuilder.SaveChangesAsync();

        // 1. Draft with inventory hold -> backdate expiry to test ProcessExpirationsAsync
        var expiringCreate = await draftService.CreateAsync(new CreateDraftOrderDto
        {
            CustomerId = sourceCustomer.Id,
            CustomerEmail = sourceCustomer.Email,
            BillingAddress = new AddressDto
            {
                Name = "Source Person",
                AddressOne = "123 Secret Ln",
                TownCity = "Boston",
                PostalCode = "02108",
                CountryCode = "US",
                Email = sourceCustomer.Email
            },
            ReserveInventory = true,
            ReserveInventoryMinutes = 60,
            LineItems =
            [
                new CreateDraftOrderLineItemDto
                {
                    ProductId = variant.Id,
                    WarehouseId = warehouse.Id,
                    Name = "Test Widget",
                    Quantity = 3,
                    UnitPrice = 40m,
                    IsTaxable = false
                }
            ]
        });
        expiringCreate.Success.ShouldBeTrue();

        // Force ReserveInventoryUntilUtc into the past to verify expiration cleanup
        await using (var db = _fixture.CreateDbContext())
        {
            var dbDraft = await db.DraftOrders.SingleAsync(d => d.Id == expiringCreate.ResultObject!.Id);
            dbDraft.ReserveInventoryUntilUtc = DateTime.UtcNow.AddMinutes(-10);
            await db.SaveChangesAsync();
        }

        var expiredCount = await draftService.ProcessExpirationsAsync();
        expiredCount.ShouldBeGreaterThanOrEqualTo(1);

        await using (var db = _fixture.CreateDbContext())
        {
            var pw = await db.ProductWarehouses.AsNoTracking()
                .SingleAsync(x => x.ProductId == variant.Id && x.WarehouseId == warehouse.Id);
            pw.ReservedStock.ShouldBe(0);
        }

        // 2. Customer Merge transfers draft order ownership
        var mergeRes = await mergeService.MergeAsync(new MergeCustomersParameters
        {
            SourceCustomerId = sourceCustomer.Id,
            TargetCustomerId = targetCustomer.Id,
            ActorUserName = "Admin"
        });
        mergeRes.Success.ShouldBeTrue();

        var afterMerge = await draftService.GetByIdAsync(expiringCreate.ResultObject!.Id);
        afterMerge!.CustomerId.ShouldBe(targetCustomer.Id);

        // 3. GDPR Erasure scrubs DraftOrder PII while preserving financial totals & country code
        var eraseRes = await privacyService.EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = targetCustomer.Id,
            ActorUserName = "DPO",
            Reason = "GDPR Art. 17"
        });
        eraseRes.Success.ShouldBeTrue();

        var afterErase = await draftService.GetByIdAsync(expiringCreate.ResultObject.Id);
        afterErase!.CustomerEmail.ShouldBeNull();
        afterErase.BillingAddress.AddressOne.ShouldBeNull();
        afterErase.BillingAddress.CountryCode.ShouldBe("US");
        afterErase.Total.ShouldBe(120m);
    }
}
