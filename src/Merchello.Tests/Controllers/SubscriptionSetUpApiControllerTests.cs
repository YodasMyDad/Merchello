using Merchello.Controllers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Subscriptions.Dtos;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Security;
using Xunit;

namespace Merchello.Tests.Controllers;

public class SubscriptionSetUpApiControllerTests
{
    /// <summary>Staff of one store never see or start the subscriptions of another store's order.</summary>
    [Fact]
    public async Task AnOrderOfAnotherStore_IsNotFound()
    {
        var invoice = new Invoice { Id = Guid.NewGuid(), StoreId = Guid.NewGuid() };
        var invoices = new Mock<IInvoiceService>();
        invoices.Setup(s => s.GetInvoiceAsync(invoice.Id, It.IsAny<CancellationToken>())).ReturnsAsync(invoice);
        var stores = new Mock<IStoreContext>();
        stores.SetupGet(s => s.CurrentStoreId).Returns(Guid.NewGuid());
        stores.SetupGet(s => s.IsMultiStoreActive).Returns(true);
        var setUp = new Mock<ISubscriptionSetUpService>(MockBehavior.Strict);
        var controller = new SubscriptionSetUpApiController(
            setUp.Object, invoices.Object, stores.Object, Mock.Of<IBackOfficeSecurityAccessor>());

        (await controller.GetSubscriptionSetUp(invoice.Id)).ShouldBeOfType<NotFoundResult>();
        (await controller.SetUpSubscription(invoice.Id, new SetUpSubscriptionDto())).ShouldBeOfType<NotFoundResult>();
    }
}
