using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Models;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Subscriptions.Dtos;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout.Services;

/// <summary>
/// Whoever holds the cookie of the order sees the confirmation. The customer record of the subscription can be an account
/// of somebody else with the same address.
/// </summary>
public class OrderConfirmationSubscriptionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Subscription_ShowsWhatTheBuyerTyped_AndTheSavedMethodOnlyOfTheAccountHolder(bool isPlacedWithoutAccount)
    {
        var savedMethodId = Guid.NewGuid();
        var invoice = new Invoice
        {
            Id = Guid.NewGuid(),
            InvoiceNumber = "INV-3001",
            CurrencyCode = "GBP",
            CurrencySymbol = "£",
            BillingAddress = new Address { Name = "Typed Name", Email = "Typed@example.com" },
            Orders = []
        };
        if (isPlacedWithoutAccount)
        {
            invoice.ExtendedData[Constants.ExtendedDataKeys.PlacedWithoutAccount] = true;
        }

        var invoices = new Mock<IInvoiceService>();
        invoices.Setup(s => s.GetInvoiceAsync(invoice.Id, It.IsAny<CancellationToken>())).ReturnsAsync(invoice);
        var currency = new Mock<ICurrencyService>();
        currency.Setup(c => c.FormatAmount(It.IsAny<decimal>(), It.IsAny<string>())).Returns("0.00");
        var subscriptions = new Mock<ISubscriptionService>();
        subscriptions.Setup(s => s.GetByInvoiceIdAsync(invoice.Id, It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new SubscriptionListItemDto
            {
                PlanName = "Coffee",
                CustomerName = "Account Holder",
                CustomerEmail = "typed@example.com",
                ShippingAddress = new AddressDto { AddressOne = "1 Account Street" },
                SavedPaymentMethodId = savedMethodId,
                SavedPaymentMethodLabel = "Visa ending in 4242"
            }
        ]);
        var service = new OrderConfirmationService(
            invoices.Object,
            Mock.Of<ILocalityCatalog>(),
            currency.Object,
            Options.Create(new MerchelloSettings()),
            subscriptionService: subscriptions.Object);

        var confirmation = (await service.GetOrderConfirmationAsync(invoice.Id)).ShouldNotBeNull();

        var subscription = confirmation.Subscriptions.ShouldNotBeNull().ShouldHaveSingleItem();
        subscription.PlanName.ShouldBe("Coffee");
        subscription.CustomerName.ShouldBe("Typed Name");
        subscription.CustomerEmail.ShouldBe("Typed@example.com");
        subscription.SavedPaymentMethodId.ShouldBe(isPlacedWithoutAccount ? null : savedMethodId);
        subscription.SavedPaymentMethodLabel.ShouldBe(isPlacedWithoutAccount ? null : "Visa ending in 4242");
        (subscription.ShippingAddress?.AddressOne).ShouldBe(isPlacedWithoutAccount ? null : "1 Account Street");
        (subscription.ShippingAddress == null).ShouldBe(isPlacedWithoutAccount);
    }
}
