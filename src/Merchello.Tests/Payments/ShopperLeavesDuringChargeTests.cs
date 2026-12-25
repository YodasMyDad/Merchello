using System.Net;
using System.Text;
using System.Text.Json;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Opayo;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments;

/// <summary>
/// The shopper closes the page while the card is being charged. The gateway may have taken the money already, so the call
/// must go on and the payment must be recorded.
/// </summary>
[Collection("Integration Tests")]
public class ShopperLeavesDuringChargeTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public ShopperLeavesDuringChargeTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task S06_12_TheChargeGoesOn_AndThePaymentIsRecorded()
    {
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(total: 100m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        using var browser = new CancellationTokenSource();
        var gateway = new GatewayThatLosesTheShopper(browser);
        using var opayo = await CreateOpayoAsync(gateway);
        _fixture.PaymentProviderManagerMock
            .Setup(m => m.GetProviderAsync("opayo", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(
                opayo,
                new PaymentProviderSetting { ProviderAlias = "opayo", DisplayName = "Opayo", IsEnabled = true }));

        var result = await _fixture.GetService<IPaymentService>().ProcessPaymentAsync(
            new ProcessPaymentRequest
            {
                InvoiceId = invoice.Id,
                ProviderAlias = "opayo",
                MethodAlias = "opayo",
                Amount = invoice.Total,
                CurrencyCode = invoice.CurrencyCode,
                PaymentMethodToken = "card-id",
                SessionId = "session-key",
                IdempotencyKey = "attempt-1"
            },
            browser.Token);

        browser.IsCancellationRequested.ShouldBeTrue();
        gateway.Charges.ShouldBe(1);
        gateway.WasCancelled.ShouldBeFalse("the charge was cancelled together with the shopper's request");
        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);

        await using var db = _fixture.CreateDbContext();
        var payment = (await db.Payments.AsNoTracking().Where(p => p.InvoiceId == invoice.Id).ToListAsync()).ShouldHaveSingleItem();
        payment.PaymentSuccess.ShouldBeTrue();
        payment.TransactionId.ShouldBe("opayo_1");
        payment.Amount.ShouldBe(100m);
    }

    private async Task<OpayoPaymentProvider> CreateOpayoAsync(HttpMessageHandler gateway)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(new HttpClient(gateway));
        var opayo = new OpayoPaymentProvider(
            NullLogger<OpayoPaymentProvider>.Instance,
            _fixture.GetService<ICurrencyService>(),
            factory.Object);
        await opayo.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["vendorName"] = "testvendor",
            ["integrationKey"] = "key1",
            ["integrationPassword"] = "pass1"
        }));
        return opayo;
    }

    /// <summary>The shopper leaves after the charge has arrived here and before it is answered.</summary>
    private sealed class GatewayThatLosesTheShopper(CancellationTokenSource browser) : HttpMessageHandler
    {
        public int Charges { get; private set; }

        public bool WasCancelled { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Charges++;
            await browser.CancelAsync();
            WasCancelled = cancellationToken.IsCancellationRequested;
            cancellationToken.ThrowIfCancellationRequested();

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new { transactionId = "opayo_1", status = "Ok", statusCode = "0000" }),
                    Encoding.UTF8,
                    "application/json")
            };
        }
    }
}
