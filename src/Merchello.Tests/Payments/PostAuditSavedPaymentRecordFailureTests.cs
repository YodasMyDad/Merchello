using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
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
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Payments;

/// <summary>
/// SF-6: a saved-card charge that succeeds at the gateway but fails to record must be answered ambiguously (5xx) so the
/// checkout client keeps its idempotency key, and the same-key retry must re-record that charge, never charge again.
/// </summary>
[Collection("Integration Tests")]
public class PostAuditSavedPaymentRecordFailureTests : IClassFixture<ServiceTestFixture>
{
    private const string ProviderAlias = "vault-sf6";

    private readonly ServiceTestFixture _fixture;

    public PostAuditSavedPaymentRecordFailureTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.MockHttpContext.ClearSession();
    }

    [Fact]
    public async Task SF6_ChargedButNotRecorded_Returns5xx_AndSameKeyRetryRecordsWithoutChargingAgain()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var memberKey = Guid.NewGuid();
        var customer = dataBuilder.CreateCustomer("saved-sf6@example.com", "Saved", "Retry");
        customer.MemberKey = memberKey;
        var invoice = dataBuilder.CreateInvoice(total: 50m, customer: customer);
        var savedMethod = dataBuilder.CreateSavedPaymentMethod(
            customer,
            providerAlias: ProviderAlias,
            expiryYear: DateTime.UtcNow.Year + 2);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Gateway: every call is a real charge
        var providerCharges = 0;
        var providerMock = new Mock<IPaymentProvider>();
        providerMock.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = ProviderAlias,
            DisplayName = "Vault SF6",
            SupportsVaultedPayments = true
        });
        providerMock.Setup(p => p.GetAvailablePaymentMethods()).Returns(
        [
            new PaymentMethodDefinition
            {
                Alias = "cards",
                DisplayName = "Cards",
                MethodType = PaymentMethodTypes.Cards,
                IntegrationType = PaymentIntegrationType.DirectForm
            }
        ]);
        providerMock
            .Setup(p => p.ChargeVaultedMethodAsync(It.IsAny<ChargeVaultedMethodRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                Interlocked.Increment(ref providerCharges);
                return PaymentResult.Completed("txn-sf6-charge", 50m);
            });
        var providerManagerMock = new Mock<IPaymentProviderManager>();
        providerManagerMock
            .Setup(m => m.GetProviderAsync(ProviderAlias, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(providerMock.Object, new PaymentProviderSetting
            {
                ProviderAlias = ProviderAlias,
                DisplayName = "Vault SF6",
                IsEnabled = true,
                IsVaultingEnabled = true
            }));

        // Payment service: the first RecordPaymentAsync fails (DB outage), everything else is the real service
        var realPaymentService = _fixture.GetService<IPaymentService>();
        var recordAttempts = 0;
        var paymentServiceMock = new Mock<IPaymentService>();
        paymentServiceMock
            .Setup(p => p.RecordPaymentAsync(It.IsAny<RecordPaymentParameters>(), It.IsAny<CancellationToken>()))
            .Returns((RecordPaymentParameters p, CancellationToken ct) =>
            {
                if (Interlocked.Increment(ref recordAttempts) == 1)
                {
                    var failed = new CrudResult<Payment>();
                    failed.AddErrorMessage("Database unavailable.");
                    return Task.FromResult(failed);
                }

                return realPaymentService.RecordPaymentAsync(p, ct);
            });
        paymentServiceMock
            .Setup(p => p.CalculatePaymentStatus(It.IsAny<CalculatePaymentStatusParameters>()))
            .Returns((CalculatePaymentStatusParameters p) => realPaymentService.CalculatePaymentStatus(p));
        paymentServiceMock
            .Setup(p => p.GetInvoicePaymentStatusAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns((Guid id, CancellationToken ct) => realPaymentService.GetInvoicePaymentStatusAsync(id, ct));
        paymentServiceMock
            .Setup(p => p.GetPaymentsForInvoiceAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns((Guid id, CancellationToken ct) => realPaymentService.GetPaymentsForInvoiceAsync(id, ct));

        var savedMethodService = new SavedPaymentMethodService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            providerManagerMock.Object,
            _fixture.GetService<ICustomerService>(),
            _fixture.GetService<SavedPaymentMethodFactory>(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            _fixture.GetService<IPaymentIdempotencyService>(),
            NullLogger<SavedPaymentMethodService>.Instance,
            paymentServiceMock.Object);

        var memberManagerMock = new Mock<IMemberManager>();
        memberManagerMock
            .Setup(m => m.GetCurrentMemberAsync())
            .ReturnsAsync(new MemberIdentityUser(1) { Key = memberKey, Email = customer.Email, UserName = customer.Email });

        var checkoutServiceMock = new Mock<ICheckoutService>();
        checkoutServiceMock
            .Setup(c => c.GetBasket(It.IsAny<GetBasketParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Basket { Id = Guid.NewGuid() });

        var service = new CheckoutSavedPaymentService(
            providerManagerMock.Object,
            paymentServiceMock.Object,
            savedMethodService,
            _fixture.GetService<IInvoiceService>(),
            checkoutServiceMock.Object,
            _fixture.GetService<ICustomerService>(),
            memberManagerMock.Object,
            CreateGuardService(memberManagerMock.Object),
            Mock.Of<ILogger<CheckoutSavedPaymentService>>());

        var request = new ProcessSavedPaymentMethodDto
        {
            InvoiceId = invoice.Id,
            SavedPaymentMethodId = savedMethod.Id,
            IdempotencyKey = "saved-sf6-retry-key",
            AcceptedTerms = true
        };

        // 1st press: the gateway charges, recording fails -> the answer must be ambiguous (5xx), not a clean decline
        var first = await service.ProcessSavedPaymentAsync(request);
        providerCharges.ShouldBe(1);
        first.StatusCode.ShouldBe(StatusCodes.Status500InternalServerError);
        first.Payload.ShouldBeOfType<ProcessPaymentResultDto>().Success.ShouldBeFalse();

        // 2nd press with the SAME idempotency key: the charge is recorded, the gateway is NOT charged again
        var second = await service.ProcessSavedPaymentAsync(request);
        providerCharges.ShouldBe(1, "a same-key retry after a charged-but-unrecorded attempt must not charge the card again");
        second.StatusCode.ShouldBe(StatusCodes.Status200OK);
        var secondDto = second.Payload.ShouldBeOfType<ProcessPaymentResultDto>();
        secondDto.Success.ShouldBeTrue(secondDto.ErrorMessage);
        secondDto.InvoiceId.ShouldBe(invoice.Id);

        _fixture.DbContext.ChangeTracker.Clear();
        var recorded = await _fixture.DbContext.Payments
            .AsNoTracking()
            .Where(p => p.InvoiceId == invoice.Id && p.PaymentSuccess)
            .ToListAsync();
        recorded.Count.ShouldBe(1);
        recorded[0].TransactionId.ShouldBe("txn-sf6-charge");
        recorded[0].Amount.ShouldBe(50m);
    }

    private CheckoutPaymentGuardService CreateGuardService(IMemberManager memberManager) =>
        new(
            _fixture.GetService<IPaymentService>(),
            _fixture.GetService<ICheckoutService>(),
            _fixture.GetService<ICheckoutSessionService>(),
            _fixture.GetService<ICustomerService>(),
            Mock.Of<IPostPurchaseUpsellService>(),
            Mock.Of<IMediaService>(),
            new MediaUrlGeneratorCollection(() => []),
            memberManager,
            _fixture.GetService<IHttpContextAccessor>(),
            Mock.Of<ILogger<CheckoutPaymentGuardService>>(),
            new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(),
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<IOptions<MerchelloSettings>>());
}
