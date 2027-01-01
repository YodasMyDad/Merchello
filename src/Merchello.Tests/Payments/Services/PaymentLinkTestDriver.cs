using System.Globalization;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;

namespace Merchello.Tests.Payments.Services;

/// <summary>
/// A payment provider with payment links that a test can keep open, and an invoice to pay with them.
/// </summary>
internal sealed class PaymentLinkTestDriver
{
    internal const string Alias = "linktest";
    private readonly ServiceTestFixture _fixture;
    private readonly Mock<IPaymentProvider> _provider = new();
    private readonly HashSet<string> _live = [];
    private int _created;

    internal PaymentLinkTestDriver(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _provider.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata { Alias = Alias, DisplayName = "Link Gateway", SupportsPaymentLinks = true });
        _provider
            .Setup(p => p.CreatePaymentLinkAsync(It.IsAny<PaymentLinkRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                var id = $"link_{++_created}";
                _live.Add(id);
                OnLinkCreated?.Invoke();
                return new PaymentLinkResult { Success = true, PaymentUrl = $"https://pay.example/{id}", ProviderLinkId = id };
            });
        _provider
            .Setup(p => p.DeactivatePaymentLinkAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) =>
            {
                CloseRequests.Add(id);
                if (ThrowsOnClose)
                {
                    throw new HttpRequestException("No connection.");
                }

                return !Unclosable.Contains(id) && (_live.Remove(id) || true);
            });
        _provider
            .Setup(p => p.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => NextPayment);
        fixture.PaymentProviderManagerMock
            .Setup(m => m.GetProviderAsync(Alias, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => IsInstalled
                ? new RegisteredPaymentProvider(_provider.Object, new PaymentProviderSetting { ProviderAlias = Alias, DisplayName = "Link Gateway", IsEnabled = true })
                : null);
    }

    /// <summary>The links a customer can pay with.</summary>
    internal IReadOnlyCollection<string> Live => _live;

    internal HashSet<string> Unclosable { get; } = [];

    internal List<string> CloseRequests { get; } = [];

    internal bool ThrowsOnClose { get; set; }

    internal bool IsInstalled { get; set; } = true;

    internal Action? OnLinkCreated { get; set; }

    internal PaymentResult NextPayment { get; set; } = PaymentResult.TransientFailure("No answer.");

    internal IPaymentLinkService Links => _fixture.GetService<IPaymentLinkService>();

    internal IPaymentLinkConfirmationService Confirmations => (IPaymentLinkConfirmationService)Links;

    internal IPaymentService Payments => _fixture.GetService<IPaymentService>();

    internal async Task<Invoice> CreateInvoiceAsync(decimal total = 100m, Guid? basketId = null, OrderStatus? orderStatus = null)
    {
        var data = _fixture.CreateDataBuilder();
        var invoice = data.CreateInvoice($"link-{Guid.NewGuid():N}@example.com", total: total);
        invoice.BasketId = basketId ?? Guid.NewGuid();
        if (orderStatus is { } status)
        {
            var warehouse = data.CreateWarehouse("Main", "GB");
            var order = data.CreateOrder(invoice, warehouse, data.CreateShippingOption("Free", warehouse, fixedCost: 0m), status);
            data.CreateLineItem(order, name: "Goods", quantity: 1, amount: total, isTaxable: false, taxRate: 0m);
        }

        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return invoice;
    }

    internal Task<CrudResult<PaymentLinkInfo>> CreateLinkAsync(Invoice invoice) => Links.CreatePaymentLinkAsync(invoice.Id, Alias, "Sam");

    internal Task<CrudResult<Payment>> PayAsync(Invoice invoice, PaymentResult answer)
    {
        NextPayment = answer;
        return Payments.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoice.Id,
            ProviderAlias = Alias,
            PaymentMethodToken = "tok",
            Amount = invoice.Total,
            IdempotencyKey = Guid.NewGuid().ToString("N")
        });
    }

    /// <summary>The order was placed with a purchase order number, so nothing is paid yet.</summary>
    internal async Task PlacePurchaseOrderAsync(Invoice invoice)
    {
        const string manual = Constants.PaymentProviders.Aliases.Manual;
        var provider = new Mock<IPaymentProvider>();
        provider.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata { Alias = manual, DisplayName = "Manual Payment" });
        provider
            .Setup(p => p.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaymentResult { Success = true, Status = PaymentResultStatus.Pending, TransactionId = "po_1", Amount = invoice.Total, SkipPaymentRecording = true });
        _fixture.PaymentProviderManagerMock
            .Setup(m => m.GetProviderAsync(manual, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(provider.Object, new PaymentProviderSetting { ProviderAlias = manual, DisplayName = "Manual Payment", IsEnabled = true }));
        var accepted = await Payments.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoice.Id,
            ProviderAlias = manual,
            MethodAlias = Constants.PaymentProviders.Aliases.PurchaseOrder,
            Amount = invoice.Total,
            IdempotencyKey = Guid.NewGuid().ToString("N")
        });
        accepted.Success.ShouldBeTrue(Text(accepted));
    }

    internal Task<CrudResult<Payment>> RecordAsync(
        Invoice invoice,
        decimal amount,
        string alias = Alias,
        string transactionId = "tx_1",
        PaymentCaptureStatus status = PaymentCaptureStatus.Captured,
        string? webhookEventId = null) =>
        Payments.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = alias,
            TransactionId = transactionId,
            Amount = amount,
            CurrencyCode = invoice.CurrencyCode,
            CaptureStatus = status,
            WebhookEventId = webhookEventId,
            AllowRecordOnExpiredInvoice = webhookEventId != null
        });

    internal async Task LetTimePassAsync(Invoice invoice, TimeSpan time)
    {
        await using var db = _fixture.CreateDbContext();
        var tracked = await db.Invoices.SingleAsync(i => i.Id == invoice.Id);
        tracked.ExtendedData[Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc] = (DateTime.UtcNow - time).ToString("O", CultureInfo.InvariantCulture);
        await db.SaveChangesAsync();
    }

    /// <summary>The gateway took money that could not be matched, and staff recorded it on the order.</summary>
    internal async Task<(Invoice Invoice, Payment Payment)> RecordUnmatchedMoneyAsync()
    {
        var invoice = await CreateInvoiceAsync();
        await PayAsync(invoice, new PaymentResult { Success = false, IsTransientFailure = true, NeedsSettlement = true, TransactionId = "odd", ErrorMessage = "Taken, not matched" });
        await LetTimePassAsync(invoice, TimeSpan.FromHours(2));
        (await Links.GetPaymentLinkForInvoiceAsync(invoice.Id)).ShouldNotBeNull().PaymentHold.ShouldNotBeNull().Reason.ShouldBe(PaymentLinkHoldReason.NeedsCheck);
        return (invoice, Ok(await Payments.RecordManualPaymentAsync(new RecordManualPaymentParameters { InvoiceId = invoice.Id, Amount = 100m, PaymentMethod = "Gateway" })));
    }

    internal async Task<Invoice> ReadAsync(Invoice invoice)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking().Include(i => i.Orders).Include(i => i.Payments).SingleAsync(i => i.Id == invoice.Id);
    }

    internal static string Text<T>(CrudResult<T> result) => string.Join(" ", result.Messages.Select(m => m.Message));

    internal static T Ok<T>(CrudResult<T> result)
    {
        result.Success.ShouldBeTrue(Text(result));
        return result.ResultObject!;
    }
}
