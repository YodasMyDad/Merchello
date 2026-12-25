using Merchello.Core;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Email.Services.Parameters;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Webhooks.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// A shopper who changes the address after the payment form opened gets a new order. Nobody cancelled anything for them, so
/// no email says so. Integrations still hear about the old order, and a real cancellation still sends its emails.
/// </summary>
[Collection("Integration Tests")]
public class ReplacedOrderEmailTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    private readonly CheckoutPaymentTestDriver _shopper = new(fixture);

    [Theory]
    [InlineData("SW1A 2AA", CheckoutPaymentTestDriver.Email)]
    [InlineData(CheckoutPaymentTestDriver.Postcode, "corrected@example.com")]
    public async Task ChangingTheDetails_SendsNoCancellationEmail(string postcode, string email)
    {
        await _shopper.StartCheckoutAsync();
        await ListenAsync();
        var invoice = await _shopper.OpenPaymentFormForInvoiceAsync();

        await _shopper.SaveAddressAsync(postcode, email);

        (await _shopper.LoadAsync(invoice.Id)).IsCancelled.ShouldBeTrue();
        (await GetTopicsAsync(OutboundDeliveryType.Email)).ShouldBeEmpty();
        (await GetTopicsAsync(OutboundDeliveryType.Webhook)).ShouldBe(
            [Constants.WebhookTopics.OrderCancelled, Constants.WebhookTopics.OrderStatusChanged], ignoreOrder: true);
    }

    [Fact]
    public async Task CancellationByStaff_SendsItsEmails()
    {
        await _shopper.StartCheckoutAsync();
        await ListenAsync();
        var invoice = await _shopper.OpenPaymentFormForInvoiceAsync();

        (await _shopper.Invoices.CancelInvoiceAsync(new CancelInvoiceParameters { InvoiceId = invoice.Id, Reason = "Out of stock", AuthorName = "Staff" }))
            .Success.ShouldBeTrue();

        (await GetTopicsAsync(OutboundDeliveryType.Email)).ShouldBe(
            [Constants.EmailTopics.OrderCancelled, Constants.EmailTopics.OrderStatusChanged], ignoreOrder: true);
    }

    private async Task ListenAsync()
    {
        foreach (var topic in new[] { Constants.EmailTopics.OrderCancelled, Constants.EmailTopics.OrderStatusChanged })
        {
            (await fixture.GetService<IEmailConfigurationService>().CreateAsync(new CreateEmailConfigurationParameters
            {
                Name = topic,
                Topic = topic,
                TemplatePath = "/Views/Emails/OrderCancelled.cshtml",
                ToExpression = "customer@example.com",
                SubjectExpression = "Your order",
                Enabled = true
            })).Success.ShouldBeTrue();
        }

        foreach (var topic in new[] { Constants.WebhookTopics.OrderCancelled, Constants.WebhookTopics.OrderStatusChanged })
        {
            fixture.DbContext.WebhookSubscriptions.Add(new WebhookSubscription
            {
                Name = topic,
                Topic = topic,
                TargetUrl = "https://example.com/webhook",
                Secret = "test-secret",
                IsActive = true
            });
        }

        await fixture.DbContext.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<List<string>> GetTopicsAsync(OutboundDeliveryType type) =>
        await fixture.DbContext.OutboundDeliveries.AsNoTracking().Where(d => d.DeliveryType == type).Select(d => d.Topic).ToListAsync();
}
