using System.Reflection;
using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Handlers;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Notifications;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.SupplierDirect;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Csv;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Models;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Transport;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Models.Enums;
using Merchello.Services;
using Merchello.Tests.Fulfilment.Providers;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Fulfilment.Services;

/// <summary>
/// The database fails while a paid order is being sent, before the provider is asked. The order must not stay unsent
/// without anybody noticing.
/// </summary>
[Collection("Integration Tests")]
public partial class UnsentPaidOrderTests
{
    private readonly ServiceTestFixture _fixture;
    private readonly TestFulfilmentProvider _provider = new();
    private readonly OrderDatabaseFailure _failure = new();
    private readonly RecordingNotificationPublisher _published;
    private readonly FulfilmentService _fulfilment;
    private readonly FulfilmentSubmissionService _submissions;

    public UnsentPaidOrderTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _published = new RecordingNotificationPublisher(_fixture.GetService<IMerchelloNotificationPublisher>());
        var database = _fixture.CreateScopeProvider(_failure);
        _fulfilment = ActivatorUtilities.CreateInstance<FulfilmentService>(_fixture.ServiceProvider, database, _published);
        _submissions = ActivatorUtilities.CreateInstance<FulfilmentSubmissionService>(_fixture.ServiceProvider, database, _fulfilment, _published);
    }

    public enum Waiting { ManualRelease, NotPaid, OnHold, WaitingForStock, Cancelled, InvoiceCancelled, Pickup, OnlyDigital, NoProvider }

    [Theory]
    [InlineData(SupplierDirectProviderDefaults.ProviderKey, 0)]
    [InlineData(SupplierDirectProviderDefaults.ProviderKey, 1)]
    [InlineData("shipbob", 0)]
    public async Task DatabaseFailsWhileAPaidOrderIsSent_StaffSeeIt_AndTheJobSendsItOnce(string providerKey, int updatesThatPass)
    {
        var orderId = await CreateOrderAsync(providerKey);

        await PayAsync(orderId, () => _failure.FailOrderUpdates(updatesThatPass));

        _provider.SubmittedOrders.ShouldBeEmpty();
        var unsent = await ReadAsync(orderId);
        unsent.Status.ShouldBe(OrderStatus.ReadyToFulfill);
        unsent.FulfilmentProviderConfigurationId.ShouldBeNull();
        unsent.FulfilmentErrorMessage.ShouldNotBeNull().ShouldContain("was not sent");
        unsent.FulfilmentRetryCount.ShouldBe(1);
        _published.Published.OfType<FulfilmentSubmissionAttemptFailedNotification>().Count().ShouldBe(1);

        var shown = await ShowToStaffAsync(unsent.InvoiceId);
        (shown.FulfilmentErrorMessage, shown.CanRetryFulfilment, shown.FulfilmentNeedsConfirmation)
            .ShouldBe((unsent.FulfilmentErrorMessage, true, false));

        await RunJobAsync();
        _provider.SubmittedOrders.ShouldBeEmpty("the first retry waits");
        await MakeOlderAsync(orderId);
        await RunJobAsync();
        await MakeOlderAsync(orderId);
        await RunJobAsync();

        _provider.SubmittedOrders.Single().MayHaveArrivedBefore.ShouldBeFalse("nobody was asked before");
        var sent = await ReadAsync(orderId);
        sent.Status.ShouldBe(OrderStatus.Processing);
        sent.FulfilmentProviderReference.ShouldNotBeNull();
        sent.FulfilmentErrorMessage.ShouldBeNull();
        sent.ExtendedData.ShouldNotContainKey("Fulfilment:NotSent");
    }

    [Fact]
    public async Task UnsentOrder_IsSentByHand()
    {
        var orderId = await CreateUnsentOrderAsync();

        var result = await _submissions.RetryOrderAsync(orderId);

        result.Success.ShouldBeTrue();
        _provider.SubmittedOrders.Count.ShouldBe(1);
        (await ReadAsync(orderId)).FulfilmentErrorMessage.ShouldBeNull();
    }

    [Fact]
    public async Task UnsentOrder_SentByEverybodyAtTheSameMoment_GoesOutOnce()
    {
        var orderId = await CreateUnsentOrderAsync();
        var payment = await PaymentOfAsync(orderId);

        await Task.WhenAll(
            Task.Run(() => _submissions.RetryOrderAsync(orderId)),
            Task.Run(() => _submissions.RetryOrderAsync(orderId)),
            Task.Run(() => Handler().HandleAsync(new PaymentCreatedNotification(payment), CancellationToken.None)),
            Task.Run(() => Handler().HandleAsync(new PaymentCreatedNotification(payment), CancellationToken.None)));

        _provider.SubmittedOrders.Count.ShouldBe(1);
        var order = await ReadAsync(orderId);
        order.FulfilmentProviderReference.ShouldNotBeNull();
        order.FulfilmentErrorMessage.ShouldBeNull();
    }

    /// <summary>The reads before the order is claimed can fail as well, and so can the first tries to record that.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task DatabaseIsAwayForAMoment_OrderIsSentLater(int failingCommands)
    {
        var orderId = await CreateOrderAsync();

        await PayAsync(orderId, () => _failure.FailNextCommands(failingCommands));

        (await ReadAsync(orderId)).FulfilmentErrorMessage.ShouldNotBeNull();
        await MakeOlderAsync(orderId);
        await RunJobAsync();
        _provider.SubmittedOrders.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(Waiting.ManualRelease)]
    [InlineData(Waiting.NotPaid)]
    [InlineData(Waiting.OnHold)]
    [InlineData(Waiting.WaitingForStock)]
    [InlineData(Waiting.Cancelled)]
    [InlineData(Waiting.InvoiceCancelled)]
    [InlineData(Waiting.Pickup)]
    [InlineData(Waiting.OnlyDigital)]
    [InlineData(Waiting.NoProvider)]
    public async Task OrderThatWaitsForAReason_IsLeftAlone_WhenTheDatabaseFails(Waiting reason)
    {
        var orderId = await CreateOrderAsync(waiting: reason);
        _failure.FailNextCommands();

        await Should.ThrowAsync<InvalidOperationException>(() => SubmitAsync(orderId, FulfilmentSubmissionSource.PaymentCreated));

        var order = await ReadAsync(orderId);
        order.FulfilmentErrorMessage.ShouldBeNull();
        order.FulfilmentRetryCount.ShouldBe(0);
        await MakeOlderAsync(orderId);
        await RunJobAsync();
        _provider.SubmittedOrders.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(OrderStatus.OnHold)]
    [InlineData(OrderStatus.AwaitingStock)]
    [InlineData(OrderStatus.Cancelled)]
    [InlineData(OrderStatus.Processing)]
    [InlineData(OrderStatus.PartiallyShipped)]
    [InlineData(OrderStatus.Shipped)]
    [InlineData(OrderStatus.Completed)]
    public async Task UnsentOrder_StaffDecidedOtherwise_JobLeavesIt(OrderStatus status)
    {
        var orderId = await CreateUnsentOrderAsync();
        await _fixture.DbContext.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, status));

        await RunJobAsync();

        _provider.SubmittedOrders.ShouldBeEmpty();
        (await ReadAsync(orderId)).Status.ShouldBe(status);
    }

    [Fact]
    public async Task UnsentOrder_StaffAlreadyMadeAShipment_JobLeavesIt()
    {
        var orderId = await CreateUnsentOrderAsync();
        var data = _fixture.CreateDataBuilder();
        var order = await _fixture.DbContext.Orders.Include(o => o.LineItems).SingleAsync(o => o.Id == orderId);
        data.CreateShipment(order, await _fixture.DbContext.Warehouses.SingleAsync(w => w.Id == order.WarehouseId));
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        await RunJobAsync();

        _provider.SubmittedOrders.ShouldBeEmpty();
    }

    /// <summary>The order now waits for another reason, so it no longer counts as forgotten.</summary>
    [Fact]
    public async Task UnsentOrder_IsNotPaidAnyMore_IsNotSent_AndTheNextPaymentSendsIt()
    {
        var orderId = await CreateUnsentOrderAsync();
        var invoiceId = (await ReadAsync(orderId)).InvoiceId;
        await _fixture.DbContext.Invoices.Where(i => i.Id == invoiceId).ExecuteUpdateAsync(s => s.SetProperty(i => i.Total, i => i.Total + 10m));

        await RunJobAsync();

        _provider.SubmittedOrders.ShouldBeEmpty();
        var order = await ReadAsync(orderId);
        order.FulfilmentErrorMessage.ShouldBeNull();
        order.FulfilmentRetryCount.ShouldBe(0);
        order.ExtendedData.ShouldNotContainKey("Fulfilment:NotSent");

        await _fixture.DbContext.Invoices.Where(i => i.Id == invoiceId).ExecuteUpdateAsync(s => s.SetProperty(i => i.Total, i => i.Total - 10m));
        await PayAsync(orderId);
        _provider.SubmittedOrders.Count.ShouldBe(1);
    }

    /// <summary>A full refund stops everything that nobody asked for. The money back for one item does not.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RefundedOrder_JobSendsItOnlyAfterAPartialRefund_AndStaffCanAlwaysSendIt(bool isPartial, bool failedAtTheProvider)
    {
        var orderId = await CreateOrderAsync();
        if (failedAtTheProvider)
        {
            _provider.NextSubmitOrderResult = FulfilmentOrderResult.Refused("Try again later");
        }

        await PayAsync(orderId, failedAtTheProvider ? null : () => _failure.FailOrderUpdates());
        _provider.NextSubmitOrderResult = null;
        _provider.SubmittedOrders.Clear();
        await RefundAsync(orderId, isPartial ? 5m : 40m);
        await MakeOlderAsync(orderId);

        await RunJobAsync();
        await MakeOlderAsync(orderId);
        await RunJobAsync();

        if (isPartial)
        {
            _provider.SubmittedOrders.Count.ShouldBe(1);
            return;
        }

        _provider.SubmittedOrders.ShouldBeEmpty();
        var order = await ReadAsync(orderId);
        order.FulfilmentErrorMessage.ShouldNotBeNull().ShouldContain("refunded in full");
        order.FulfilmentRetryCount.ShouldBe(1, "a stop is no attempt");
        (await _fulfilment.GetOrdersReadyForRetryAsync()).ShouldBeEmpty();
        var shown = await ShowToStaffAsync(order.InvoiceId);
        (shown.CanRetryFulfilment, shown.FulfilmentNeedsConfirmation).ShouldBe((true, false));

        (await _submissions.RetryOrderAsync(orderId)).Success.ShouldBeTrue();
        _provider.SubmittedOrders.Count.ShouldBe(1);
        var sent = await ReadAsync(orderId);
        sent.FulfilmentErrorMessage.ShouldBeNull();
        sent.ExtendedData.ShouldNotContainKey("Fulfilment:NotSent");
    }

    /// <summary>The attempt may have arrived, so staff must ask the provider, not only read that nothing was sent.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefundedOrder_AttemptWasInterrupted_IsNotSentAgain_AndStaffAreWarned(bool recognisesRepeatedOrders)
    {
        _provider.RecognisesRepeatedOrders = recognisesRepeatedOrders;
        var orderId = await CreateOrderAsync();
        var warehouseId = (await ReadAsync(orderId)).WarehouseId;
        var configId = await _fixture.DbContext.Warehouses.Where(w => w.Id == warehouseId).Select(w => w.FulfilmentProviderConfigurationId).SingleAsync();
        await _fixture.DbContext.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(s => s
            .SetProperty(o => o.Status, OrderStatus.Processing)
            .SetProperty(o => o.FulfilmentProviderConfigurationId, configId));
        await RefundAsync(orderId, 40m);
        await MakeOlderAsync(orderId);

        await RunJobAsync();

        _provider.SubmittedOrders.ShouldBeEmpty();
        var order = await ReadAsync(orderId);
        order.FulfilmentErrorMessage.ShouldNotBeNull().ShouldContain("not certain");
        (await ShowToStaffAsync(order.InvoiceId)).FulfilmentNeedsConfirmation.ShouldBeTrue();
        (await _submissions.RetryOrderAsync(new RetryFulfilmentOrderParameters { OrderId = orderId, IsConfirmedNotReceived = true }))
            .Success.ShouldBeTrue();
        _provider.SubmittedOrders.Count.ShouldBe(1);
    }

    [Fact]
    public async Task UnsentOrder_SupplierNowNeedsAManualRelease_StaffAreTold_AndCanReleaseIt()
    {
        var orderId = await CreateUnsentOrderAsync();
        var warehouseId = (await ReadAsync(orderId)).WarehouseId;
        var supplier = await _fixture.DbContext.Warehouses.Where(w => w.Id == warehouseId).Select(w => w.Supplier!).SingleAsync();
        supplier.ExtendedData[SupplierDirectExtendedDataKeys.Profile] = Profile(SupplierDirectSubmissionTrigger.ExplicitRelease);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var retry = await _submissions.RetryOrderAsync(orderId);

        retry.Success.ShouldBeFalse("nothing was sent");
        retry.Messages.ShouldContain(m => m.Message!.Contains("explicit release"));
        _provider.SubmittedOrders.ShouldBeEmpty();
        (await SubmitAsync(orderId, FulfilmentSubmissionSource.ExplicitRelease)).Success.ShouldBeTrue();
        _provider.SubmittedOrders.Count.ShouldBe(1);
    }

    /// <summary>Nothing fails in the database here, but the provider is not asked either.</summary>
    [Fact]
    public async Task UnsentOrder_ProviderIsSwitchedOff_IsNotTriedForEver_AndCanBeSentWhenItIsOnAgain()
    {
        var orderId = await CreateUnsentOrderAsync();
        var config = await _fixture.DbContext.ProviderConfigurations.AsNoTracking().OfType<FulfilmentProviderConfiguration>().SingleAsync();
        void SwitchTo(bool isEnabled)
        {
            config.IsEnabled = isEnabled;
            _fixture.FulfilmentProviderManagerMock
                .Setup(x => x.GetConfiguredProviderAsync(config.Id, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new RegisteredFulfilmentProvider(_provider, config));
        }

        SwitchTo(false);
        for (var i = 0; i < 6; i++)
        {
            await MakeOlderAsync(orderId);
            await RunJobAsync();
        }

        _provider.SubmittedOrders.ShouldBeEmpty();
        var order = await ReadAsync(orderId);
        (order.Status, order.FulfilmentRetryCount).ShouldBe((OrderStatus.FulfilmentFailed, 5));
        (_published.Published.OfType<FulfilmentSubmissionAttemptFailedNotification>().Count(),
         _published.Published.OfType<FulfilmentSubmissionFailedNotification>().Count()).ShouldBe((4, 1), "one for each attempt");

        SwitchTo(true);
        (await _submissions.RetryOrderAsync(orderId)).Success.ShouldBeTrue();
        _provider.SubmittedOrders.Count.ShouldBe(1);
    }

    [Fact]
    public async Task UnsentOrder_HoldEnds_IsSentOnce()
    {
        var orderId = await CreateUnsentOrderAsync();
        var order = await ReadAsync(orderId);
        var release = ActivatorUtilities.CreateInstance<FulfilmentHoldReleaseHandler>(_fixture.ServiceProvider, _submissions);

        await release.HandleAsync(
            new OrderStatusChangedNotification(order, OrderStatus.OnHold, OrderStatus.ReadyToFulfill, null), CancellationToken.None);
        await MakeOlderAsync(orderId);
        await RunJobAsync();

        _provider.SubmittedOrders.Count.ShouldBe(1);
    }

    /// <summary>One order that can never be saved must not be tried for ever.</summary>
    [Fact]
    public async Task DatabaseKeepsFailing_JobGivesUp_AndStaffCanStillSendIt()
    {
        var orderId = await CreateUnsentOrderAsync();
        for (var i = 0; i < 6; i++)
        {
            _failure.FailOrderUpdates();
            await MakeOlderAsync(orderId);
            await RunJobAsync();
        }

        _failure.End();
        var order = await ReadAsync(orderId);
        order.FulfilmentRetryCount.ShouldBe(5);
        order.Status.ShouldBe(OrderStatus.FulfilmentFailed);
        order.FulfilmentErrorMessage.ShouldNotBeNull().ShouldContain("was not sent");
        _published.Published.OfType<FulfilmentSubmissionFailedNotification>().Count().ShouldBe(1);
        var change = _published.Published.OfType<OrderStatusChangedNotification>().Single();
        (change.OldStatus, change.NewStatus, change.SuppressCustomerMessages)
            .ShouldBe((OrderStatus.ReadyToFulfill, OrderStatus.FulfilmentFailed, true));
        _provider.SubmittedOrders.ShouldBeEmpty();

        (await _submissions.RetryOrderAsync(orderId)).Success.ShouldBeTrue();
        _provider.SubmittedOrders.Count.ShouldBe(1);
        (await ReadAsync(orderId)).Status.ShouldBe(OrderStatus.Processing);
    }

    /// <summary>
    /// Orders from before this rule have no record of a failed attempt. Whatever they look like, the job must not start
    /// to send them after an upgrade.
    /// </summary>
    [Theory]
    [InlineData(OrderStatus.Pending, null)]
    [InlineData(OrderStatus.ReadyToFulfill, null)]
    [InlineData(OrderStatus.Processing, null)]
    [InlineData(OrderStatus.FulfilmentFailed, null)]
    [InlineData(OrderStatus.ReadyToFulfill, "An old error")]
    [InlineData(OrderStatus.Processing, "An old error")]
    [InlineData(OrderStatus.FulfilmentFailed, "An old error")]
    public async Task OlderPaidOrderThatWasNeverSent_IsNotSentByTheJob(OrderStatus status, string? error)
    {
        var orderId = await CreateOrderAsync();
        await _fixture.DbContext.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(s => s
            .SetProperty(o => o.Status, status)
            .SetProperty(o => o.FulfilmentErrorMessage, error));
        await MakeOlderAsync(orderId);

        await RunJobAsync();

        _provider.SubmittedOrders.ShouldBeEmpty();
    }

    /// <summary>The claim is saved in two steps. When the second one fails, the first one must not stay behind.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ClaimOfAManualReleaseFails_NoEmail_OrderUnchanged_AndTheNextReleaseWorks(int updatesThatPass)
    {
        var orderId = await CreateOrderAsync(waiting: Waiting.ManualRelease);
        var emails = await UseRealSupplierDirectAsync(orderId);
        var before = await ReadAsync(orderId);
        _failure.FailOrderUpdates(updatesThatPass);

        (await Should.ThrowAsync<Exception>(() => SubmitAsync(orderId, FulfilmentSubmissionSource.ExplicitRelease)))
            .GetBaseException().Message.ShouldContain("connection to the database");

        emails.ShouldBeEmpty();
        var after = await ReadAsync(orderId);
        (after.Status, after.FulfilmentProviderConfigurationId, after.FulfilmentErrorMessage, after.FulfilmentRetryCount, after.DateUpdated)
            .ShouldBe((before.Status, null, null, 0, before.DateUpdated));
        after.ExtendedData.Keys.ShouldBe(before.ExtendedData.Keys);

        (await SubmitAsync(orderId, FulfilmentSubmissionSource.ExplicitRelease)).Success.ShouldBeTrue();
        emails.Count.ShouldBe(1);
        (await ReadAsync(orderId)).FulfilmentProviderReference.ShouldNotBeNull().ShouldStartWith("email:");
    }

    private async Task<Guid> CreateUnsentOrderAsync()
    {
        var orderId = await CreateOrderAsync();
        await PayAsync(orderId, () => _failure.FailOrderUpdates());
        (await ReadAsync(orderId)).FulfilmentErrorMessage.ShouldNotBeNull();
        _provider.SubmittedOrders.ShouldBeEmpty();
        await MakeOlderAsync(orderId);
        return orderId;
    }

    private async Task<Guid> CreateOrderAsync(
        string providerKey = SupplierDirectProviderDefaults.ProviderKey,
        Waiting? waiting = null)
    {
        var data = _fixture.CreateDataBuilder();
        var supplier = data.CreateSupplier();
        supplier.ExtendedData[SupplierDirectExtendedDataKeys.Profile] = Profile(
            waiting == Waiting.ManualRelease ? SupplierDirectSubmissionTrigger.ExplicitRelease : SupplierDirectSubmissionTrigger.OnPaid);
        var config = data.CreateFulfilmentProviderConfiguration(providerKey, "Belts Co");
        var warehouse = data.CreateWarehouse(supplier: supplier);
        if (waiting != Waiting.NoProvider)
        {
            data.AssignFulfilmentProviderToWarehouse(warehouse, config);
        }

        var invoice = data.CreateInvoice(total: 40m);
        invoice.IsCancelled = waiting == Waiting.InvoiceCancelled;
        var order = data.CreateOrder(invoice, warehouse, data.CreateShippingOption(warehouse: warehouse), waiting switch
        {
            Waiting.OnHold => OrderStatus.OnHold,
            Waiting.WaitingForStock => OrderStatus.AwaitingStock,
            Waiting.Cancelled => OrderStatus.Cancelled,
            _ => OrderStatus.ReadyToFulfill
        });
        order.FulfillmentType = waiting == Waiting.Pickup ? ShipmentType.LocalPickup : order.FulfillmentType;
        var line = data.CreateLineItem(order, name: "Belt", amount: 40m);
        if (waiting == Waiting.OnlyDigital)
        {
            line.ExtendedData[Constants.ExtendedDataKeys.IsDigital] = true;
        }

        if (waiting != Waiting.NotPaid)
        {
            data.CreatePayment(invoice, amount: invoice.Total);
        }

        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        _fixture.FulfilmentProviderManagerMock
            .Setup(x => x.GetConfiguredProviderAsync(config.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredFulfilmentProvider(_provider, config));
        return order.Id;
    }

    /// <summary>Returns the emails to the supplier.</summary>
    private async Task<List<SupplierOrderNotification>> UseRealSupplierDirectAsync(Guid orderId)
    {
        List<SupplierOrderNotification> emails = [];
        var topics = new Mock<IEmailConfigurationService>();
        topics
            .Setup(x => x.GetEnabledByTopicAsync(Constants.EmailTopics.FulfilmentSupplierOrder, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new EmailConfiguration { Id = Guid.NewGuid(), Name = "Supplier order", Enabled = true, TemplatePath = "SupplierOrder.cshtml" }]);
        var queue = new Mock<IEmailService>();
        queue
            .Setup(x => x.QueueDeliveryAsync(
                It.IsAny<EmailConfiguration>(), It.IsAny<SupplierOrderNotification>(), It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback((EmailConfiguration _, SupplierOrderNotification email, Guid? _, string? _, CancellationToken _) => emails.Add(email))
            .ReturnsAsync(() => new OutboundDelivery { Id = Guid.NewGuid(), Status = OutboundDeliveryStatus.Pending });
        var provider = new SupplierDirectFulfilmentProvider(
            topics.Object, queue.Object, Mock.Of<IFtpClientFactory>(), new SupplierDirectCsvGenerator(),
            NullLogger<SupplierDirectFulfilmentProvider>.Instance);
        var warehouseId = (await ReadAsync(orderId)).WarehouseId;
        var config = await _fixture.DbContext.Warehouses.AsNoTracking()
            .Where(w => w.Id == warehouseId)
            .Select(w => w.FulfilmentProviderConfiguration!)
            .SingleAsync();
        await provider.ConfigureAsync(config);
        _fixture.FulfilmentProviderManagerMock
            .Setup(x => x.GetConfiguredProviderAsync(config.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredFulfilmentProvider(provider, config));
        return emails;
    }

    private static string Profile(SupplierDirectSubmissionTrigger trigger) => new SupplierDirectProfile
    {
        SubmissionTrigger = trigger,
        DeliveryMethod = SupplierDirectDeliveryMethod.Email,
        EmailSettings = new EmailDeliverySettings { RecipientEmail = "orders@belts.test" }
    }.ToJson();

    private FulfilmentOrderSubmissionHandler Handler() =>
        ActivatorUtilities.CreateInstance<FulfilmentOrderSubmissionHandler>(_fixture.ServiceProvider, _submissions);

    private async Task PayAsync(Guid orderId, Action? fail = null)
    {
        var payment = await PaymentOfAsync(orderId);
        fail?.Invoke();
        await Handler().HandleAsync(new PaymentCreatedNotification(payment), CancellationToken.None);
        _failure.End();
    }

    private async Task RefundAsync(Guid orderId, decimal amount)
    {
        var payment = await PaymentOfAsync(orderId);
        var refund = _fixture.GetService<PaymentFactory>().CreateRefund(
            payment, amount, "Customer asked", $"refund-{Guid.NewGuid():N}", payment.CurrencyCode, payment.CurrencyCode, null, isPartialRefund: amount < payment.Amount);
        var invoice = await _fixture.DbContext.Invoices.SingleAsync(i => i.Id == payment.InvoiceId);
        await RefundedMoney.KeepAsync(_fixture.DbContext, _fixture.GetService<IPaymentService>(), invoice, refund, CancellationToken.None);
        _fixture.DbContext.Payments.Add(refund);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<Payment> PaymentOfAsync(Guid orderId)
    {
        var invoiceId = (await ReadAsync(orderId)).InvoiceId;
        return await _fixture.DbContext.Payments.AsNoTracking().FirstAsync(p => p.InvoiceId == invoiceId && p.Amount > 0m);
    }

    private Task<CrudResult<Order>> SubmitAsync(Guid orderId, FulfilmentSubmissionSource source) =>
        _submissions.SubmitOrderAsync(new SubmitFulfilmentOrderParameters { OrderId = orderId, Source = source, RequirePaidInvoice = true });

    private async Task RunJobAsync()
    {
        await using var services = new ServiceCollection()
            .AddSingleton<IFulfilmentService>(_fulfilment)
            .AddSingleton<IFulfilmentSubmissionService>(_submissions)
            .AddSingleton<IMerchelloNotificationPublisher>(_published)
            .BuildServiceProvider();
        var job = new FulfilmentRetryJob(
            services.GetRequiredService<IServiceScopeFactory>(),
            Mock.Of<ISeedDataInstallationState>(),
            Options.Create(new FulfilmentSettings()),
            Mock.Of<IRuntimeState>(),
            NullLogger<FulfilmentRetryJob>.Instance);

        // The public loop starts with a delay of two minutes.
        var processQueue = typeof(FulfilmentRetryJob).GetMethod("ProcessRetryQueueAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task)processQueue.Invoke(job, [CancellationToken.None])!;
    }

    private async Task<FulfillmentOrderDto> ShowToStaffAsync(Guid invoiceId, IReadOnlyList<OrderHold>? holds = null)
    {
        var invoice = await _fixture.GetService<IInvoiceService>().GetInvoiceAsync(invoiceId);
        var detail = await ActivatorUtilities.CreateInstance<OrdersDtoMapper>(_fixture.ServiceProvider)
            .MapToDetailAsync(invoice!, new Dictionary<Guid, string>(), new Dictionary<Guid, string?>());
        detail.AddHolds(holds ?? []);
        return detail.Orders.Single();
    }

    private Task<Order> ReadAsync(Guid orderId) => _fixture.DbContext.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId);

    private Task MakeOlderAsync(Guid orderId)
    {
        var then = DateTime.UtcNow.AddDays(-1);
        return _fixture.DbContext.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(s => s.SetProperty(o => o.DateUpdated, then));
    }
}
