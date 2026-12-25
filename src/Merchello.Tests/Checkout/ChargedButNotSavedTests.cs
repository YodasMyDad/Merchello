using System.Data.Common;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// The gateway answered that it took the money, or that it will, but Merchello could not finish. The shopper is never
/// told that the payment failed, a retry never charges again, and the money ends up on the invoice.
/// </summary>
[Collection("Integration Tests")]
public class ChargedButNotSavedTests : IClassFixture<ServiceTestFixture>
{
    private const string ProviderAlias = "test-gateway";
    private const string TransactionId = "txn_taken";

    private readonly ServiceTestFixture _fixture;
    private readonly IInvoiceService _invoices;
    private readonly IPaymentService _payments;
    private readonly DatabaseOutage _outage = new();
    private readonly Mock<IPaymentProvider> _gateway = new();
    private readonly string _key = $"attempt-{Guid.NewGuid():N}";
    private int _charges;

    public ChargedButNotSavedTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _fixture.MockHttpContext.ClearSession();
        _invoices = fixture.GetService<IInvoiceService>();
        _payments = ActivatorUtilities.CreateInstance<PaymentService>(
            fixture.CreateScope().ServiceProvider,
            InterceptedScopeProviderFactory.Create(fixture, _outage));

        _gateway.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = ProviderAlias,
            DisplayName = "Test gateway",
            SupportsVaultedPayments = true
        });
        _gateway.Setup(p => p.GetAvailablePaymentMethods()).Returns(
        [
            new PaymentMethodDefinition
            {
                Alias = "cards",
                DisplayName = "Cards",
                MethodType = PaymentMethodTypes.Cards,
                IntegrationType = PaymentIntegrationType.DirectForm
            }
        ]);
        _fixture.PaymentProviderManagerMock
            .Setup(m => m.GetProviderAsync(ProviderAlias, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(_gateway.Object, new PaymentProviderSetting
            {
                ProviderAlias = ProviderAlias,
                DisplayName = "Test gateway",
                IsEnabled = true,
                IsVaultingEnabled = true
            }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NewCard_ChargedWhileTheDatabaseFails_IsUnconfirmed_AndTheRetrySavesIt(bool isDatabaseGone)
    {
        var (invoice, _, _) = await SeedAsync();
        GatewayTakesTheMoneyDuringAnOutage(isDatabaseGone);

        var first = await PayAsync();

        first.Success.ShouldBeFalse();
        first.ResultObject!.PaymentResult!.IsTransientFailure.ShouldBeTrue("the card was charged, so this is no decline");
        var waiting = await LoadAsync(invoice.Id);
        waiting.Payments.ShouldBeEmpty();
        if (!isDatabaseGone)
        {
            waiting.ExtendedData.ShouldContainKey(Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc);
            waiting.Notes.ShouldContain(n => !n.VisibleToCustomer && n.Description!.Contains(TransactionId));
        }

        _outage.End();
        (await PayAsync()).Success.ShouldBeTrue();
        (await PayAsync()).Success.ShouldBeTrue();

        _charges.ShouldBe(1);
        (await LoadAsync(invoice.Id)).Payments!.ShouldHaveSingleItem().TransactionId.ShouldBe(TransactionId);

        Task<Core.Shared.Models.CrudResult<Payment>> PayAsync() => _payments.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoice.Id,
            ProviderAlias = ProviderAlias,
            Amount = invoice.Total,
            IdempotencyKey = _key
        });
    }

    /// <summary>The gateway's event can arrive before the answer to the charge.</summary>
    [Fact]
    public async Task WebhookDuringAnOutage_IsRemembered_AndTheRetrySavesIt()
    {
        var (invoice, _, _) = await SeedAsync();
        _outage.Start(isTotal: true);

        await Should.ThrowAsync<InvalidOperationException>(() => _payments.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = ProviderAlias,
            TransactionId = TransactionId,
            Amount = invoice.Total,
            IdempotencyKey = _key,
            WebhookEventId = "evt_1",
            AllowRecordOnExpiredInvoice = true
        }));

        _outage.End();
        (await _payments.RecordUnrecordedChargeAsync(_key)).ShouldNotBeNull().Success.ShouldBeTrue();
        (await LoadAsync(invoice.Id)).Payments!.ShouldHaveSingleItem().TransactionId.ShouldBe(TransactionId);
    }

    /// <summary>
    /// The request after the 3D Secure check has its own key ("K-3ds"), and it took the money. The page then retries with
    /// "K", which must be known as the same payment.
    /// </summary>
    [Fact]
    public async Task NewCard_ChargedAfterThe3dsCheck_ButNotSaved_IsSavedByTheRetry()
    {
        var (invoice, _, _) = await SeedAsync();
        _gateway
            .Setup(p => p.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessPaymentRequest request, CancellationToken _) =>
            {
                if (!request.IdempotencyKey!.EndsWith("-3ds", StringComparison.Ordinal))
                {
                    return PaymentResult.TransientFailure("This reference was used before");
                }

                _charges++;
                _outage.Start(isTotal: false);
                return PaymentResult.Completed(TransactionId, request.Amount!.Value);
            });

        (await PayAsync($"{_key}-3ds")).ResultObject!.PaymentResult!.IsTransientFailure.ShouldBeTrue();
        _outage.End();
        (await PayAsync(_key)).Success.ShouldBeTrue();

        _charges.ShouldBe(1);
        (await LoadAsync(invoice.Id)).Payments!.ShouldHaveSingleItem().TransactionId.ShouldBe(TransactionId);

        Task<Core.Shared.Models.CrudResult<Payment>> PayAsync(string key) => _payments.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoice.Id,
            ProviderAlias = ProviderAlias,
            Amount = invoice.Total,
            IdempotencyKey = key
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SavedCard_ChargedWhileTheDatabaseFails_ThenCancelledByStaff_IsSavedByTheRetry(bool isDatabaseGone)
    {
        var (invoice, savedMethod, memberKey) = await SeedAsync();
        GatewayTakesTheMoneyDuringAnOutage(isDatabaseGone);
        var checkout = CreateSavedPaymentService(memberKey);

        var first = await PayAsync(_key);

        first.StatusCode.ShouldBe(StatusCodes.Status500InternalServerError);
        first.Payload.ShouldBeOfType<ProcessPaymentResultDto>().Status.ShouldBe("unconfirmed");
        var duringOutage = await PayAsync(_key);
        duringOutage.StatusCode.ShouldBe(StatusCodes.Status500InternalServerError, "the checkout keeps its key after a server error");
        duringOutage.Payload.ShouldBeOfType<ProcessPaymentResultDto>().Status.ShouldBe("unconfirmed");

        _outage.End();
        (await _invoices.CancelInvoiceAsync(new CancelInvoiceParameters
        {
            InvoiceId = invoice.Id,
            Reason = "Customer called",
            AuthorName = "Staff"
        })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();

        var retry = await PayAsync(_key);

        retry.StatusCode.ShouldBe(StatusCodes.Status200OK);
        var answer = retry.Payload.ShouldBeOfType<ProcessPaymentResultDto>();
        answer.Success.ShouldBeTrue(answer.ErrorMessage);
        answer.RedirectUrl.ShouldNotBeNull().ShouldContain("return?invoiceId=");
        _charges.ShouldBe(1);
        var stored = await LoadAsync(invoice.Id);
        stored.IsCancelled.ShouldBeTrue();
        stored.Payments!.ShouldHaveSingleItem().TransactionId.ShouldBe(TransactionId);
        stored.Notes.ShouldContain(n => !n.VisibleToCustomer && n.Description!.Contains(TransactionId) && n.Description.Contains("Refund"));

        Task<CheckoutApiResult> PayAsync(string key) => checkout.ProcessSavedPaymentAsync(Request(invoice, savedMethod, key));
    }

    /// <summary>
    /// A bank debit or a payment under review is confirmed later, so it holds the order like any payment in progress.
    /// </summary>
    [Fact]
    public async Task SavedMethod_ConfirmedLater_WaitsAndIsNotChargedAgain()
    {
        var (invoice, savedMethod, memberKey) = await SeedAsync();
        _gateway
            .Setup(p => p.ChargeVaultedMethodAsync(It.IsAny<ChargeVaultedMethodRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => PaymentResult.Pending($"debit_{++_charges}", invoice.Total));
        var checkout = CreateSavedPaymentService(memberKey);

        var first = await checkout.ProcessSavedPaymentAsync(Request(invoice, savedMethod, "attempt-1"));
        var second = await checkout.ProcessSavedPaymentAsync(Request(invoice, savedMethod, "attempt-2"));

        var answer = first.Payload.ShouldBeOfType<ProcessPaymentResultDto>();
        answer.Success.ShouldBeTrue(answer.ErrorMessage);
        answer.Status.ShouldBe("pending");
        answer.RedirectUrl.ShouldNotBeNull().ShouldContain("return?invoiceId=");
        second.Payload.ShouldBeOfType<ProcessPaymentResultDto>().Success.ShouldBeFalse();
        _charges.ShouldBe(1);
        var stored = await LoadAsync(invoice.Id);
        stored.ExtendedData.ShouldContainKey(Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc);
        stored.Payments.ShouldBeEmpty();
    }

    /// <summary>
    /// Closing the page cancels the request. The gateway may have the charge already, so that must run to its end.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShopperClosesThePageDuringTheCharge_ThePaymentIsSaved(bool isSavedCard)
    {
        var (invoice, savedMethod, memberKey) = await SeedAsync();
        using var page = new CancellationTokenSource();
        _gateway
            .Setup(p => p.ChargeVaultedMethodAsync(It.IsAny<ChargeVaultedMethodRequest>(), It.IsAny<CancellationToken>()))
            .Returns((ChargeVaultedMethodRequest _, CancellationToken token) => TakeAsync(token));
        _gateway
            .Setup(p => p.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
            .Returns((ProcessPaymentRequest _, CancellationToken token) => TakeAsync(token));

        if (isSavedCard)
        {
            await CreateSavedPaymentService(memberKey).ProcessSavedPaymentAsync(Request(invoice, savedMethod, _key), page.Token);
        }
        else
        {
            await _payments.ProcessPaymentAsync(new ProcessPaymentRequest
            {
                InvoiceId = invoice.Id,
                ProviderAlias = ProviderAlias,
                Amount = invoice.Total,
                IdempotencyKey = _key
            }, page.Token);
        }

        (await LoadAsync(invoice.Id)).Payments!.ShouldHaveSingleItem().PaymentSuccess.ShouldBeTrue();

        async Task<PaymentResult> TakeAsync(CancellationToken token)
        {
            await page.CancelAsync();
            token.ThrowIfCancellationRequested();
            return PaymentResult.Completed(TransactionId, invoice.Total);
        }
    }

    private void GatewayTakesTheMoneyDuringAnOutage(bool isDatabaseGone)
    {
        _gateway
            .Setup(p => p.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessPaymentRequest request, CancellationToken _) => Take(request.Amount!.Value));
        _gateway
            .Setup(p => p.ChargeVaultedMethodAsync(It.IsAny<ChargeVaultedMethodRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ChargeVaultedMethodRequest request, CancellationToken _) => Take(request.Amount));

        PaymentResult Take(decimal amount)
        {
            _charges++;
            _outage.Start(isDatabaseGone);
            return PaymentResult.Completed(TransactionId, amount);
        }
    }

    private static ProcessSavedPaymentMethodDto Request(Invoice invoice, SavedPaymentMethod savedMethod, string key) => new()
    {
        InvoiceId = invoice.Id,
        SavedPaymentMethodId = savedMethod.Id,
        IdempotencyKey = key,
        AcceptedTerms = true
    };

    private async Task<(Invoice Invoice, SavedPaymentMethod Method, Guid MemberKey)> SeedAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var memberKey = Guid.NewGuid();
        var customer = builder.CreateCustomer("saved@example.com", "Saved", "Shopper");
        customer.MemberKey = memberKey;
        var warehouse = builder.CreateWarehouse("Main", "GB");
        var shipping = builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var invoice = builder.CreateInvoice(total: 50m, customer: customer);
        builder.CreateOrder(invoice, warehouse, shipping, OrderStatus.Pending);
        var savedMethod = builder.CreateSavedPaymentMethod(customer, providerAlias: ProviderAlias, expiryYear: DateTime.UtcNow.Year + 2);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return (invoice, savedMethod, memberKey);
    }

    private CheckoutSavedPaymentService CreateSavedPaymentService(Guid memberKey)
    {
        var members = new Mock<IMemberManager>();
        members
            .Setup(m => m.GetCurrentMemberAsync())
            .ReturnsAsync(new MemberIdentityUser(1) { Key = memberKey, Email = "saved@example.com", UserName = "saved@example.com" });
        var checkout = new Mock<ICheckoutService>();
        checkout
            .Setup(c => c.GetBasket(It.IsAny<GetBasketParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Basket { Id = Guid.NewGuid() });
        return new CheckoutSavedPaymentService(
            _fixture.PaymentProviderManagerMock.Object,
            _payments,
            new SavedPaymentMethodService(
                _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
                _fixture.PaymentProviderManagerMock.Object,
                _fixture.GetService<ICustomerService>(),
                _fixture.GetService<SavedPaymentMethodFactory>(),
                _fixture.GetService<IMerchelloNotificationPublisher>(),
                _fixture.GetService<IPaymentIdempotencyService>(),
                NullLogger<SavedPaymentMethodService>.Instance,
                _payments),
            _invoices,
            checkout.Object,
            _fixture.GetService<ICustomerService>(),
            members.Object,
            new CheckoutPaymentGuardService(
                _payments,
                _fixture.GetService<ICheckoutService>(),
                _fixture.GetService<ICheckoutSessionService>(),
                _fixture.GetService<ICustomerService>(),
                Mock.Of<IPostPurchaseUpsellService>(),
                Mock.Of<IMediaService>(),
                new MediaUrlGeneratorCollection(() => []),
                members.Object,
                _fixture.MockHttpContext,
                NullLogger<CheckoutPaymentGuardService>.Instance),
            NullLogger<CheckoutSavedPaymentService>.Instance);
    }

    private async Task<Invoice> LoadAsync(Guid invoiceId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking().Include(i => i.Payments).SingleAsync(i => i.Id == invoiceId);
    }

    /// <summary>
    /// Fails every command of the payment service, or only those that save a payment.
    /// </summary>
    private sealed class DatabaseOutage : DbCommandInterceptor
    {
        private bool _isRunning;
        private bool _isTotal;

        public void Start(bool isTotal) => (_isRunning, _isTotal) = (true, isTotal);

        public void End() => _isRunning = false;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            FailWhenDown(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            FailWhenDown(command);
            return ValueTask.FromResult(result);
        }

        private void FailWhenDown(DbCommand command)
        {
            if (_isRunning &&
                (_isTotal || command.CommandText.Replace('[', '"').Replace(']', '"').Contains("INSERT INTO \"merchelloPayments\"", StringComparison.Ordinal)))
            {
                throw new InvalidOperationException("The database is not available.");
            }
        }
    }
}
