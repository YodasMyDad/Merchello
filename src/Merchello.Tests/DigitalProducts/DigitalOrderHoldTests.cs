using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.DigitalProducts.Extensions;
using Merchello.Core.DigitalProducts.Models;
using Merchello.Core.DigitalProducts.Services.Interfaces;
using Merchello.Core.DigitalProducts.Services.Parameters;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Email.Services.Parameters;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Xunit;

namespace Merchello.Tests.DigitalProducts;

/// <summary>
/// Paid digital goods stay out of reach while an order is held for review, and arrive once the hold ends.
/// </summary>
[Collection("Integration Tests")]
public class DigitalOrderHoldTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IInvoiceService _invoices;
    private readonly IPaymentService _payments;
    private readonly IDigitalProductService _downloads;

    public DigitalOrderHoldTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _invoices = fixture.GetService<IInvoiceService>();
        _payments = fixture.GetService<IPaymentService>();
        _downloads = fixture.GetService<IDigitalProductService>();
    }

    [Fact]
    public async Task Payment_OrderHeldByStaff_StaysOnHoldWithoutLinksOrEmail()
    {
        await ConfigureEmailAsync();
        var (invoice, orderId) = await CreateDigitalInvoiceAsync();
        await SetStatusAsync(orderId, OrderStatus.OnHold);

        await PayAsync(invoice);

        (await GetStatusAsync(orderId)).ShouldBe(OrderStatus.OnHold);
        (await _fixture.DbContext.DownloadLinks.CountAsync()).ShouldBe(0);
        (await CountEmailsAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task HoldEnds_OrderPaidMeanwhile_CreatesLinksEmailsOnceAndCompletesTheOrder()
    {
        await ConfigureEmailAsync();
        var (invoice, orderId) = await CreateDigitalInvoiceAsync();
        await SetStatusAsync(orderId, OrderStatus.OnHold);
        await PayAsync(invoice);

        await SetStatusAsync(orderId, OrderStatus.ReadyToFulfill);

        (await GetStatusAsync(orderId)).ShouldBe(OrderStatus.Completed);
        var link = (await _downloads.GetInvoiceDownloadsAsync(invoice.Id)).Single();
        (await ValidateAsync(link)).Success.ShouldBeTrue();
        (await CountEmailsAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task HoldEnds_OrderNotPaid_CreatesNothing()
    {
        var (_, orderId) = await CreateDigitalInvoiceAsync();
        await SetStatusAsync(orderId, OrderStatus.OnHold);

        await SetStatusAsync(orderId, OrderStatus.ReadyToFulfill);

        (await GetStatusAsync(orderId)).ShouldBe(OrderStatus.ReadyToFulfill);
        (await _fixture.DbContext.DownloadLinks.CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task ExistingLink_BlockedDuringTheHold_WorksAgainAfterwardsForAsLong()
    {
        await ConfigureEmailAsync();
        var (invoice, orderId) = await CreateDigitalInvoiceAsync();
        var link = await CreateLinkAsync(invoice);
        await SetStatusAsync(orderId, OrderStatus.OnHold);
        await PayAsync(invoice);

        var blocked = await ValidateAsync(link);
        blocked.Success.ShouldBeFalse();
        blocked.Messages.Single().Message.ShouldBe(
            "This order is being reviewed. Your download will be available when the review is finished.");
        (await _downloads.RecordDownloadAsync(link.Id)).Success.ShouldBeFalse();

        await SetStatusAsync(orderId, OrderStatus.ReadyToFulfill);

        (await ValidateAsync(link)).Success.ShouldBeTrue();
        var stored = await _fixture.DbContext.DownloadLinks.AsNoTracking().SingleAsync();
        stored.Id.ShouldBe(link.Id);
        stored.DownloadCount.ShouldBe(0);
        stored.ExpiresUtc!.Value.ShouldBeGreaterThan(link.ExpiresUtc!.Value);
        stored.ExpiresUtc.Value.ShouldBe(link.ExpiresUtc.Value, TimeSpan.FromMinutes(1));
        (await CountEmailsAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task ExistingLink_OnlyThePostPurchaseWindowHoldsTheOrder_StillWorks()
    {
        var (invoice, orderId) = await CreateDigitalInvoiceAsync();
        var link = await CreateLinkAsync(invoice);
        await SetStatusAsync(orderId, OrderStatus.OnHold, OrderHoldOwner.PostPurchase);

        (await ValidateAsync(link)).Success.ShouldBeTrue();
        (await _downloads.RecordDownloadAsync(link.Id)).Success.ShouldBeTrue();

        await SetStatusAsync(orderId, OrderStatus.OnHold);
        (await ValidateAsync(link)).Success.ShouldBeFalse();
    }

    [Fact]
    public async Task LinkRanOutDuringTheHold_CanBeReissued()
    {
        var (invoice, orderId) = await CreateDigitalInvoiceAsync();
        await CreateLinkAsync(invoice);
        await SetStatusAsync(orderId, OrderStatus.OnHold);
        await PayAsync(invoice);
        await _fixture.DbContext.DownloadLinks.ExecuteUpdateAsync(s =>
            s.SetProperty(l => l.ExpiresUtc, DateTime.UtcNow.AddDays(-1)));

        // During the hold the new link is blocked as well. It works as soon as the hold ends.
        var reissued = await _downloads.RegenerateDownloadLinksAsync(new RegenerateDownloadLinksParameters { InvoiceId = invoice.Id });
        var link = reissued.ResultObject!.Single();
        (await ValidateAsync(link)).Success.ShouldBeFalse();

        await SetStatusAsync(orderId, OrderStatus.ReadyToFulfill);
        (await ValidateAsync(link)).Success.ShouldBeTrue();
    }

    [Fact]
    public async Task LinksReissuedDuringTheHold_NothingDeliveredYet_DeliveryEmailIsStillSent()
    {
        await ConfigureEmailAsync();
        var (invoice, orderId) = await CreateDigitalInvoiceAsync();
        await SetStatusAsync(orderId, OrderStatus.OnHold);
        await PayAsync(invoice);

        var reissued = await _downloads.RegenerateDownloadLinksAsync(new RegenerateDownloadLinksParameters { InvoiceId = invoice.Id });
        reissued.Success.ShouldBeTrue();
        reissued.ResultObject!.ShouldBeEmpty();
        reissued.Messages.ShouldContain(m => m.Message!.Contains("when the hold ends"));
        await SetStatusAsync(orderId, OrderStatus.ReadyToFulfill);

        (await _downloads.GetInvoiceDownloadsAsync(invoice.Id)).Count.ShouldBe(1);
        (await CountEmailsAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task TwoHeldOrders_ReleasedSeparately_EachReleaseEmailsTheFilesItMadeAvailable()
    {
        await ConfigureEmailAsync();
        var (invoice, firstOrderId) = await CreateDigitalInvoiceAsync();
        var secondOrderId = await AddOrderAsync(invoice);
        await SetStatusAsync(firstOrderId, OrderStatus.OnHold);
        await SetStatusAsync(secondOrderId, OrderStatus.OnHold);
        await PayAsync(invoice);

        await SetStatusAsync(firstOrderId, OrderStatus.ReadyToFulfill);
        (await _downloads.GetInvoiceDownloadsAsync(invoice.Id)).Count.ShouldBe(1);
        (await CountEmailsAsync()).ShouldBe(1);
        (await GetStatusAsync(secondOrderId)).ShouldBe(OrderStatus.OnHold);

        await SetStatusAsync(secondOrderId, OrderStatus.ReadyToFulfill);
        (await _downloads.GetInvoiceDownloadsAsync(invoice.Id)).Count.ShouldBe(2);
        (await CountEmailsAsync()).ShouldBe(2);
        (await GetStatusAsync(secondOrderId)).ShouldBe(OrderStatus.Completed);
    }

    [Fact]
    public async Task DownloadEndpoint_OrderUnderReview_TellsTheShopper()
    {
        var (invoice, orderId) = await CreateDigitalInvoiceAsync();
        var link = await CreateLinkAsync(invoice);
        await SetStatusAsync(orderId, OrderStatus.OnHold);

        var member = new Mock<MemberIdentityUser>();
        member.Object.Key = Guid.NewGuid();
        var members = new Mock<IMemberManager>();
        members.Setup(m => m.GetCurrentMemberAsync()).ReturnsAsync(member.Object);
        var customers = new Mock<ICustomerService>();
        customers.Setup(c => c.GetByMemberKeyAsync(member.Object.Key, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Customer { Id = link.CustomerId, Email = "digital@example.com" });
        var controller = new DownloadsController(
            _downloads, Mock.Of<IMediaService>(), customers.Object, _invoices, members.Object);

        var response = await controller.Download(link.Token, CancellationToken.None);

        response.ShouldBeOfType<BadRequestObjectResult>().Value!.ToString()!.ShouldContain("being reviewed");
    }

    private async Task<DownloadLink> CreateLinkAsync(Invoice invoice) =>
        (await _downloads.CreateDownloadLinksAsync(new CreateDownloadLinksParameters { InvoiceId = invoice.Id })).ResultObject!.Single();

    private Task<Merchello.Core.Shared.Models.CrudResult<DownloadLink>> ValidateAsync(DownloadLink link) =>
        _downloads.ValidateDownloadTokenAsync(new ValidateDownloadTokenParameters { Token = link.Token, CustomerId = link.CustomerId });

    private async Task PayAsync(Invoice invoice)
    {
        (await _payments.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "manual",
            TransactionId = "txn-late",
            Amount = invoice.Total
        })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task SetStatusAsync(Guid orderId, OrderStatus status, OrderHoldOwner requestedBy = OrderHoldOwner.Staff)
    {
        (await _invoices.UpdateOrderStatusAsync(new UpdateOrderStatusParameters
        {
            OrderId = orderId,
            NewStatus = status,
            RequestedBy = requestedBy
        })).ResultObject.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<OrderStatus> GetStatusAsync(Guid orderId) =>
        await _fixture.DbContext.Orders.Where(o => o.Id == orderId).Select(o => o.Status).SingleAsync();

    private Task<int> CountEmailsAsync() =>
        _fixture.DbContext.OutboundDeliveries.CountAsync(d => d.Topic == Constants.EmailTopics.DigitalProductDelivered);

    private async Task ConfigureEmailAsync() =>
        (await _fixture.GetService<IEmailConfigurationService>().CreateAsync(new CreateEmailConfigurationParameters
        {
            Name = "Digital Delivery",
            Topic = Constants.EmailTopics.DigitalProductDelivered,
            TemplatePath = "/Views/Emails/DigitalDelivery.cshtml",
            ToExpression = "customer@example.com",
            SubjectExpression = "Your downloads are ready",
            Enabled = true
        })).Success.ShouldBeTrue();

    /// <summary>Adds an order with the same product and price, and doubles the invoice total.</summary>
    private async Task<Guid> AddOrderAsync(Invoice invoice)
    {
        invoice.Total *= 2;
        var stored = await _fixture.DbContext.Invoices.SingleAsync(i => i.Id == invoice.Id);
        stored.SubTotal = stored.Total = invoice.Total;
        var product = await _fixture.DbContext.Products.Include(p => p.ProductRoot).SingleAsync();
        var builder = _fixture.CreateDataBuilder();
        var order = builder.CreateOrder(
            stored,
            await _fixture.DbContext.Warehouses.SingleAsync(),
            await _fixture.DbContext.ShippingOptions.SingleAsync(),
            OrderStatus.Pending);
        builder.CreateLineItem(order, product: product, quantity: 1, amount: 49.99m, taxRate: 0m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return order.Id;
    }

    private async Task<(Invoice Invoice, Guid OrderId)> CreateDigitalInvoiceAsync()
    {
        var dataBuilder = _fixture.CreateDataBuilder();

        var customer = dataBuilder.CreateCustomer(email: "digital@example.com");
        var taxGroup = dataBuilder.CreateTaxGroup("Digital Tax", 0m);
        var productRoot = dataBuilder.CreateProductRoot("Digital Product", taxGroup);
        productRoot.IsDigitalProduct = true;
        productRoot.SetDigitalDeliveryMethod(DigitalDeliveryMethod.InstantDownload);
        productRoot.SetDigitalFileIds([Guid.NewGuid().ToString()]);

        var product = dataBuilder.CreateProduct("Digital Variant", productRoot, price: 49.99m);
        var warehouse = dataBuilder.CreateWarehouse("Digital Warehouse", "US");
        var shippingOption = dataBuilder.CreateShippingOption("Digital Delivery", warehouse, fixedCost: 0m);

        var invoice = dataBuilder.CreateInvoice(customer: customer, total: 49.99m);
        invoice.SubTotal = 49.99m;
        invoice.Tax = 0m;
        invoice.Total = 49.99m;

        var order = dataBuilder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Pending);
        dataBuilder.CreateLineItem(order, product: product, quantity: 1, amount: 49.99m, taxRate: 0m);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        return (invoice, order.Id);
    }
}
