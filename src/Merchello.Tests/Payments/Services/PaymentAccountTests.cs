using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Services;

/// <summary>
/// A store switches between the global gateway account and one of its own. Only the account that took a payment can refund,
/// capture or void it.
/// </summary>
[Collection("Integration Tests")]
public class PaymentAccountTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly StoreContext _storeContext = new();
    private readonly MerchelloStore _store = new() { Id = Guid.NewGuid(), StoreKey = "uk", DisplayName = "UK", IsActive = true };
    private readonly List<string> _calls = [];
    private readonly PaymentService _payments;
    private bool _hasOwnAccount;

    public PaymentAccountTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        var stores = new Mock<IMerchelloMultiStoreService>();
        stores.Setup(m => m.GetStoreByIdAsync(_store.Id, It.IsAny<CancellationToken>())).ReturnsAsync(_store);
        var global = CreateAccount("global", null);
        var own = CreateAccount("own", _store.Id);
        var providers = new Mock<IPaymentProviderManager>();
        providers
            .Setup(m => m.GetProviderAsync("card", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _hasOwnAccount && !_storeContext.IsAllStoresScope && _storeContext.CurrentStoreId == _store.Id ? own : global);
        _payments = ActivatorUtilities.CreateInstance<PaymentService>(_fixture.ServiceProvider, providers.Object, _storeContext, stores.Object);
    }

    [Theory]
    [InlineData(false, false, "global")]
    [InlineData(false, true, "global")]
    [InlineData(true, true, "own")]
    public async Task Payment_IsRefundedCapturedAndVoided_WithTheAccountThatTookIt(bool hadOwnAccount, bool hasOwnAccount, string expected)
    {
        _hasOwnAccount = hadOwnAccount;
        var refunded = await PayAsync("pay_1", PaymentCaptureStatus.Captured);
        var captured = await PayAsync("pay_2", PaymentCaptureStatus.Authorized);
        var voided = await PayAsync("pay_3", PaymentCaptureStatus.Authorized);
        _hasOwnAccount = hasOwnAccount;

        await RefundAsync(refunded);
        await _payments.CapturePaymentAsync(new CapturePaymentParameters { PaymentId = captured.Id });
        await _payments.VoidAuthorizationAsync(new VoidPaymentParameters { PaymentId = voided.Id, Reason = "Cancelled" });

        _calls.ShouldBe([$"{expected} refund", $"{expected} capture", $"{expected} void"]);
    }

    /// <summary>The credentials of the store are gone. The global account can be the same one, so it is tried.</summary>
    [Fact]
    public async Task AccountOfTheStoreIsGone_StaffReadWhyItFails()
    {
        _hasOwnAccount = true;
        var payment = await PayAsync("pay_1", PaymentCaptureStatus.Captured);
        _hasOwnAccount = false;

        var result = await RefundAsync(payment);

        _calls.ShouldBe(["global refund"]);
        result.Success.ShouldBeFalse();
        result.Messages.First().Message!.ShouldContain("taken with the card account of the store");
    }

    /// <summary>Payments from before the upgrade do not say which account took them.</summary>
    [Fact]
    public async Task OlderPayment_UsesTheAccountOfTheStore()
    {
        var payment = await PayAsync("pay_1", PaymentCaptureStatus.Captured);
        var invoice = await _fixture.DbContext.Invoices.FindAsync(payment.InvoiceId);
        invoice!.ExtendedData.Remove(PaymentAccounts.Key).ShouldBeTrue();
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        _hasOwnAccount = true;

        await RefundAsync(payment);

        _calls.ShouldBe(["own refund"]);
    }

    private RegisteredPaymentProvider CreateAccount(string name, Guid? storeId) => new(
        new AccountProvider(call => _calls.Add($"{name} {call}")),
        new PaymentProviderSetting { ProviderAlias = "card", DisplayName = "Card", IsEnabled = true, StoreId = storeId });

    private async Task<Payment> PayAsync(string transactionId, PaymentCaptureStatus status)
    {
        var data = _fixture.CreateDataBuilder();
        var invoice = data.CreateInvoice(total: 100m);
        invoice.StoreId = _store.Id;
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        var result = await _payments.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id, ProviderAlias = "card", TransactionId = transactionId, Amount = 100m, CaptureStatus = status
        });
        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        _fixture.DbContext.ChangeTracker.Clear();
        return result.ResultObject!;
    }

    private Task<CrudResult<Payment>> RefundAsync(Payment payment) =>
        _payments.ProcessRefundAsync(new ProcessRefundParameters { PaymentId = payment.Id, Amount = 40m, Reason = "Damaged" });

    /// <summary>One account at the gateway. It does not know the payment, so it refuses everything.</summary>
    private sealed class AccountProvider(Action<string> onCall) : PaymentProviderBase
    {
        public override PaymentProviderMetadata Metadata => new()
        {
            Alias = "card", DisplayName = "Card", SupportsRefunds = true, SupportsPartialRefunds = true, SupportsAuthAndCapture = true
        };

        public override IReadOnlyList<PaymentMethodDefinition> GetAvailablePaymentMethods() => [];

        public override Task<PaymentSessionResult> CreatePaymentSessionAsync(PaymentRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public override Task<PaymentResult> ProcessPaymentAsync(ProcessPaymentRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public override Task<RefundResult> RefundPaymentAsync(RefundRequest request, CancellationToken cancellationToken = default)
        {
            onCall("refund");
            return Task.FromResult(RefundResult.Refused("No such payment."));
        }

        public override Task<PaymentCaptureResult> CapturePaymentAsync(string transactionId, decimal? amount = null, CancellationToken cancellationToken = default)
        {
            onCall("capture");
            return Task.FromResult(PaymentCaptureResult.Failure("No such payment."));
        }

        public override Task<PaymentVoidResult> VoidPaymentAsync(string transactionId, CancellationToken cancellationToken = default)
        {
            onCall("void");
            return Task.FromResult(PaymentVoidResult.Failure("No such payment."));
        }
    }
}
