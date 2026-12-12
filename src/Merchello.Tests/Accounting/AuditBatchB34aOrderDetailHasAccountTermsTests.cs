using Merchello.Controllers;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.AddressLookup.Services.Interfaces;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Services;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Security;
using Xunit;

namespace Merchello.Tests.Accounting;

public class AuditBatchB34aOrderDetailHasAccountTermsTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task S13_05_OrdersApiController_GetOrder_MapsCustomerHasAccountTermsToOrderDetailDto(bool hasAccountTerms)
    {
        var invoiceId = Guid.NewGuid();
        var customerId = Guid.NewGuid();

        var invoice = new Invoice
        {
            Id = invoiceId,
            CustomerId = customerId,
            InvoiceNumber = "INV-1001",
            Orders = []
        };

        var invoiceServiceMock = new Mock<IInvoiceService>();
        invoiceServiceMock.Setup(s => s.GetInvoiceAsync(invoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(invoice);

        var customerServiceMock = new Mock<ICustomerService>();
        customerServiceMock.Setup(s => s.GetByIdAsync(customerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Customer
            {
                Id = customerId,
                Email = "buyer@b2b.example",
                HasAccountTerms = hasAccountTerms,
                CreditLimit = null
            });

        var mapperMock = new Mock<IOrdersDtoMapper>();
        mapperMock.Setup(m => m.MapToDetailAsync(
                invoice,
                It.IsAny<Dictionary<Guid, string>>(),
                It.IsAny<Dictionary<Guid, string?>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OrderDetailDto
            {
                Id = invoiceId,
                CustomerId = customerId,
                InvoiceNumber = invoice.InvoiceNumber
            });

        var productServiceMock = new Mock<IProductService>();
        productServiceMock.Setup(p => p.GetProductImagesAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var controller = new OrdersApiController(
            Mock.Of<IPaymentService>(),
            invoiceServiceMock.Object,
            Mock.Of<IInvoiceEditService>(),
            customerServiceMock.Object,
            Mock.Of<IFulfilmentSubmissionService>(),
            Mock.Of<IShipmentService>(),
            Mock.Of<IReportingService>(),
            Mock.Of<IStatementService>(),
            productServiceMock.Object,
            Mock.Of<IAddressLookupService>(),
            mapperMock.Object,
            Mock.Of<IOrdersRequestMapper>(),
            Mock.Of<IBackOfficeSecurityAccessor>());

        var actionResult = await controller.GetOrder(invoiceId, CancellationToken.None);

        var ok = actionResult.ShouldBeOfType<OkObjectResult>();
        var dto = ok.Value.ShouldBeOfType<OrderDetailDto>();
        dto.HasAccountTerms.ShouldBe(hasAccountTerms);
    }
}
