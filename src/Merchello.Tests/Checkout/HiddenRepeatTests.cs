using System.Net;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.Payments.Providers;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;
using Xunit.Abstractions;

namespace Merchello.Tests.Checkout;

/// <summary>
/// A payment that is unclear, seen from where it is easy to miss: a repeat that the gateway's own library sends, an invoice
/// with a deposit, and many servers at once.
/// </summary>
[Collection("Integration Tests")]
public class HiddenRepeatTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly ITestOutputHelper _output;
    private readonly CheckoutPaymentTestDriver _shopper;
    private readonly FakeStripeApi _stripe = new();
    private readonly SavedCardTestDriver _savedCards;

    public HiddenRepeatTests(ServiceTestFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
        _shopper = new CheckoutPaymentTestDriver(fixture);
        _savedCards = new SavedCardTestDriver(fixture, _shopper, _stripe.CreateProviderAsync().GetAwaiter().GetResult());
    }

    private static string NewKey() => $"pay_{Guid.NewGuid():N}";

    /// <summary>
    /// Stripe.net repeats a request by itself when the connection breaks (MaxNetworkRetries is 2 by default). The first
    /// request charged, and Stripe throttles the repeat. Both happen in one click, so nothing was known before it.
    /// </summary>
    [Theory]
    [InlineData(2)] // The repeat itself is throttled
    [InlineData(3)] // The repeat is answered, and the lookup that follows it is throttled
    public async Task AnswerLost_AndTheSdksOwnRepeatIsThrottled_IsNoDecline(int throttledRequest)
    {
        var card = await _savedCards.StartAsync();
        var requests = 0;
        _stripe.OnRequest = () =>
        {
            requests++;
            _stripe.LosesAnswers = requests == 1;
            _stripe.Refusal = requests == throttledRequest ? (HttpStatusCode.TooManyRequests, "rate_limit_error") : null;
        };
        var key = NewKey();

        var first = await _savedCards.PayAsync(card, key);

        _output.WriteLine($"requests {requests}: {first.Success} '{first.Status}' over={first.IsPaymentAttemptOver} '{first.ErrorMessage}'");
        _stripe.Charges.Count().ShouldBe(1);
        // The page drops the key of a payment that is over
        await _savedCards.PayAsync(card, first.IsPaymentAttemptOver ? NewKey() : key);
        _stripe.Charges.Count().ShouldBe(1, $"first answer: '{first.Status}', over={first.IsPaymentAttemptOver}, '{first.ErrorMessage}'");
    }

    /// <summary>
    /// Staff recorded a deposit by bank transfer. The shopper pays the rest by card, gets no clear answer, and tries again
    /// with another card or in another tab.
    /// </summary>
    [Theory]
    [InlineData(40)]
    [InlineData(0)] // Control: without the deposit the second payment is refused
    public async Task PartlyPaidInvoice_AnUnclearPaymentHoldsTheNextOne(int deposit)
    {
        var invoice = await OpenCardFormAsync();
        if (deposit > 0)
        {
            var recorded = await _shopper.Payments.RecordManualPaymentAsync(new RecordManualPaymentParameters
            {
                InvoiceId = invoice.Id,
                Amount = deposit,
                PaymentMethod = "Bank transfer"
            });
            recorded.Success.ShouldBeTrue(recorded.Messages.FirstOrDefault()?.Message);
            _fixture.DbContext.ChangeTracker.Clear();
        }

        List<decimal> sent = [];
        _shopper.Gateway
            .Setup(p => p.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessPaymentRequest request, CancellationToken _) =>
            {
                sent.Add(request.Amount!.Value);
                return sent.Count == 1 ? PaymentResult.TransientFailure("No answer") : PaymentResult.Completed("txn_2", request.Amount!.Value);
            });

        var first = await PayByCardAsync(invoice.Id, NewKey());
        var second = await PayByCardAsync(invoice.Id, NewKey());

        first.Status.ShouldBe("unconfirmed", first.ErrorMessage);
        sent.Count.ShouldBe(1, $"the second payment of {sent.LastOrDefault()} was sent without a warning: {second.Success} '{second.ErrorMessage}'");
        _output.WriteLine($"second: '{second.Status}' over={second.IsPaymentAttemptOver} '{second.ErrorMessage}'");
        second.Success.ShouldBeFalse();
    }

    /// <summary>
    /// Many servers start, finish, record and cancel payments of one basket at the same moment.
    /// </summary>
    [Fact]
    public async Task ManyServers_OnlyOneMayCharge_AndNothingFails()
    {
        var log = new List<string>();
        var logger = new Mock<ILogger>();
        logger.Setup(l => l.Log(It.IsAny<LogLevel>(), It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(), It.IsAny<Exception?>(), (Func<It.IsAnyType, Exception?, string>)It.IsAny<object>()))
            .Callback(new InvocationAction(i =>
            {
                if (i.Arguments[0] is >= LogLevel.Error)
                {
                    lock (log)
                    {
                        log.Add($"{i.Arguments[2]} {(i.Arguments[3] as Exception)?.GetBaseException().Message}");
                    }
                }
            }));
        var invoice = await OpenCardFormAsync();
        for (var round = 0; round < 25; round++)
        {
            // Everybody has asked before the first one gets its answer
            var failing = Task.Run(FailOldAsync);
            var started = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(StartAsync)));
            await failing;
            started.Count(c => c.Claim.Attempt != null).ShouldBe(1, $"round {round}");
            var (ledger, claim) = started.Single(c => c.Claim.Attempt != null);
            await Task.WhenAll(
                Task.Run(() => ledger.FinishAsync(claim, PaymentResult.Declined("No"))),
                Task.Run(FailOldAsync),
                Task.Run(FailOldAsync));

            async Task<(PaymentAttemptLedger Ledger, PaymentAttemptClaim Claim)> StartAsync()
            {
                using var scope = _fixture.CreateScope();
                var own = new PaymentAttemptLedger(
                    scope.ServiceProvider.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>(),
                    _fixture.PaymentProviderManagerMock.Object,
                    logger.Object);
                return (own, await own.StartAsync(
                    new PaymentAttemptRequest { InvoiceId = invoice.Id, ProviderAlias = "stripe", Key = NewKey(), IsClientKey = true },
                    CancellationToken.None));
            }

            async Task FailOldAsync()
            {
                using var scope = _fixture.CreateScope();
                await scope.ServiceProvider.GetRequiredService<IPaymentService>().RecordPaymentFailureAsync(new RecordPaymentFailureParameters
                {
                    InvoiceId = invoice.Id,
                    ProviderAlias = "stripe",
                    TransactionId = $"old-{Guid.NewGuid():N}"
                });
            }
        }

        log.ShouldBeEmpty();
        var final = await _shopper.LoadAsync(invoice.Id);
        (await PayByCardWithAsync(final.Id, PaymentResult.Completed("txn", 100m))).Success.ShouldBeTrue("a shopper who was declined can pay at once");
    }

    /// <summary>Control: a declined card, and another one straight after it.</summary>
    [Fact]
    public async Task Declined_TheNextCardIsTakenAtOnce()
    {
        var invoice = await OpenCardFormAsync();
        (await PayByCardWithAsync(invoice.Id, PaymentResult.Failed("Declined"))).IsPaymentAttemptOver.ShouldBeTrue();
        (await PayByCardWithAsync(invoice.Id, PaymentResult.Completed("txn", 100m))).Success.ShouldBeTrue();
    }

    private async Task<Invoice> OpenCardFormAsync()
    {
        await _shopper.StartCheckoutAsync();
        _fixture.PaymentProviderManagerMock
            .Setup(m => m.GetProviderAsync("stripe", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(
                _shopper.Gateway.Object,
                new PaymentProviderSetting { ProviderAlias = "stripe", DisplayName = "Stripe", IsEnabled = true }));
        return await _shopper.OpenPaymentFormForInvoiceAsync();
    }

    private Task<ProcessPaymentResultDto> PayByCardWithAsync(Guid invoiceId, PaymentResult answer)
    {
        _shopper.GatewayAnswers(answer);
        return PayByCardAsync(invoiceId, NewKey());
    }

    private async Task<ProcessPaymentResultDto> PayByCardAsync(Guid invoiceId, string key)
    {
        var result = await _shopper.Orchestration.ProcessPaymentAsync(new ProcessPaymentDto
        {
            InvoiceId = invoiceId,
            ProviderAlias = "stripe",
            MethodAlias = "cards",
            PaymentMethodToken = $"tok_{Guid.NewGuid():N}",
            IdempotencyKey = key
        });
        _fixture.DbContext.ChangeTracker.Clear();
        return result.Payload.ShouldBeOfType<ProcessPaymentResultDto>();
    }
}
