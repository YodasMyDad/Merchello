using Merchello.Core.Accounting.Models;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shipping.Factories;
using Merchello.Tests.Fulfilment.Providers;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Merchello.Core.Data;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Fulfilment.Services;

/// <summary>
/// An order that may already be at the provider is not sent a second time before the provider or a person has checked it.
/// </summary>
[Collection("Integration Tests")]
public class InterruptedSubmissionTests
{
    private readonly ServiceTestFixture _fixture;
    private readonly TestFulfilmentProvider _provider = new();
    private readonly FulfilmentProviderConfiguration _config;

    public InterruptedSubmissionTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _config = _fixture.CreateDataBuilder().CreateFulfilmentProviderConfiguration();
    }

    /// <summary>The status does not matter: staff may have changed it after the interruption.</summary>
    [Theory]
    [InlineData(OrderStatus.Processing)]
    [InlineData(OrderStatus.ReadyToFulfill)]
    public async Task InterruptedAttempt_ProviderCannotRecogniseTheOrder_WaitsForAPerson(OrderStatus status)
    {
        var orderId = await CreateInterruptedOrderAsync(status);

        var result = await Service().SubmitOrderAsync(orderId);

        result.Success.ShouldBeFalse();
        _provider.SubmittedOrders.ShouldBeEmpty();
        var order = await ReadAsync(orderId);
        order.Status.ShouldBe(OrderStatus.FulfilmentFailed);
        order.FulfilmentErrorMessage!.ShouldContain("not certain");

        (await Service().GetOrdersReadyForRetryAsync()).ShouldBeEmpty();
        (await Service().RetrySubmissionAsync(orderId)).Success.ShouldBeFalse();
        _provider.SubmittedOrders.ShouldBeEmpty();
    }

    [Fact]
    public async Task InterruptedAttempt_PersonConfirms_IsSentOnce()
    {
        var orderId = await CreateInterruptedOrderAsync();
        await Service().SubmitOrderAsync(orderId);

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => Service().SubmitOrderAsync(
            new SendOrderToProviderParameters { OrderId = orderId, IsConfirmedNotReceived = true }))));

        results.ShouldAllBe(r => r.Success);
        _provider.SubmittedOrders.Single().MayHaveArrivedBefore.ShouldBeFalse();
        var order = await ReadAsync(orderId);
        order.Status.ShouldBe(OrderStatus.Processing);
        order.FulfilmentErrorMessage.ShouldBeNull();
        order.FulfilmentProviderReference.ShouldNotBeNull();
        UnclearSubmission.NeedsConfirmation(order).ShouldBeFalse();
    }

    [Fact]
    public async Task InterruptedAttempt_ProviderRecognisesTheOrder_IsAskedToCheck()
    {
        _provider.RecognisesRepeatedOrders = true;
        var orderId = await CreateInterruptedOrderAsync();

        (await Service().SubmitOrderAsync(orderId)).Success.ShouldBeTrue();

        _provider.SubmittedOrders.Single().MayHaveArrivedBefore.ShouldBeTrue();
    }

    [Fact]
    public async Task FirstAttempt_IsNotMarkedAsRepeated()
    {
        _provider.RecognisesRepeatedOrders = true;
        var orderId = await CreateOrderAsync(OrderStatus.ReadyToFulfill, _ => { });

        (await Service().SubmitOrderAsync(orderId)).Success.ShouldBeTrue();

        _provider.SubmittedOrders.Single().MayHaveArrivedBefore.ShouldBeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnswerOfTheProviderIsLost_IsNotRetriedByTheJob(bool throws)
    {
        var orderId = await CreateOrderAsync(OrderStatus.ReadyToFulfill, _ => { });
        _provider.ExceptionToThrow = throws ? new TaskCanceledException("The request timed out") : null;
        _provider.NextSubmitOrderResult = FulfilmentOrderResult.Unclear("The request timed out");

        (await Service().SubmitOrderAsync(orderId)).Success.ShouldBeFalse();

        var order = await ReadAsync(orderId);
        order.Status.ShouldBe(OrderStatus.FulfilmentFailed);
        order.FulfilmentErrorMessage!.ShouldContain("timed out");
        order.FulfilmentRetryCount.ShouldBe(1);
        await MakeOlderAsync(orderId, 600);
        (await Service().GetOrdersReadyForRetryAsync()).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProviderCouldNotBeReachedOrSaidNo_IsRetriedByTheJob(bool throws)
    {
        var orderId = await CreateOrderAsync(OrderStatus.ReadyToFulfill, _ => { });
        _provider.ExceptionToThrow = throws
            ? new HttpRequestException(HttpRequestError.ConnectionError, "No connection could be made")
            : null;
        _provider.NextSubmitOrderResult = FulfilmentOrderResult.Failed("Try again later");

        (await Service().SubmitOrderAsync(orderId)).Success.ShouldBeFalse();

        (await ReadAsync(orderId)).Status.ShouldBe(OrderStatus.Processing);
        await MakeOlderAsync(orderId, 600);
        (await Service().GetOrdersReadyForRetryAsync()).ShouldContain(o => o.Id == orderId);
    }

    /// <summary>The first attempt was only slow. When it finishes, its reference counts and nobody has to check anything.</summary>
    [Fact]
    public async Task SlowFirstAttemptFinishesAfterItWasGivenUp_ItsReferenceIsSaved()
    {
        var orderId = await CreateOrderAsync(OrderStatus.ReadyToFulfill, _ => { });
        var (first, finish) = await StartSlowAttemptAsync(orderId);
        await MakeOlderAsync(orderId, 16);
        (await Service().SubmitOrderAsync(orderId)).Success.ShouldBeFalse();

        finish.SetResult(FulfilmentOrderResult.Succeeded("LATE-REF"));
        (await first).Success.ShouldBeTrue();

        _provider.SubmittedOrders.ShouldBeEmpty();
        var order = await ReadAsync(orderId);
        order.FulfilmentProviderReference.ShouldBe("LATE-REF");
        order.Status.ShouldBe(OrderStatus.Processing);
        order.FulfilmentErrorMessage.ShouldBeNull();
        UnclearSubmission.NeedsConfirmation(order).ShouldBeFalse();
    }

    /// <summary>A failure that arrives late says nothing about the attempt that succeeded in the meantime.</summary>
    [Fact]
    public async Task SlowFirstAttemptFailsAfterAnotherSucceeded_TheOrderStaysSent()
    {
        _provider.RecognisesRepeatedOrders = true;
        var orderId = await CreateOrderAsync(OrderStatus.ReadyToFulfill, _ => { });
        var (first, finish) = await StartSlowAttemptAsync(orderId);
        await MakeOlderAsync(orderId, 16);
        (await Service().SubmitOrderAsync(orderId)).Success.ShouldBeTrue();

        finish.SetResult(FulfilmentOrderResult.Failed("Too late"));
        await first;

        var order = await ReadAsync(orderId);
        order.FulfilmentProviderReference.ShouldNotBeNull();
        order.FulfilmentErrorMessage.ShouldBeNull();
        order.Status.ShouldBe(OrderStatus.Processing);
    }

    /// <summary>
    /// The first attempt hangs and is given up, and a second one is on its way when the first one fails after all. That
    /// says nothing about the second one, so nobody may start a third.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SlowFirstAttemptFailsWhileAnotherRuns_NoThirdOneStarts(bool recognisesRepeatedOrders)
    {
        _provider.RecognisesRepeatedOrders = recognisesRepeatedOrders;
        var orderId = await CreateOrderAsync(OrderStatus.ReadyToFulfill, _ => { });
        var (first, finishFirst) = await StartSlowAttemptAsync(orderId);
        await MakeOlderAsync(orderId, 16);
        if (!recognisesRepeatedOrders)
        {
            (await Service().SubmitOrderAsync(orderId)).Success.ShouldBeFalse();
        }

        var (second, finishSecond) = await StartSlowAttemptAsync(orderId, isConfirmedNotReceived: !recognisesRepeatedOrders);
        finishFirst.SetResult(FulfilmentOrderResult.Refused("No"));
        (await first).Success.ShouldBeFalse();
        await MakeOlderAsync(orderId, 14); // The wait for a retry is over, the time for a running attempt is not.

        (await Service().GetOrdersReadyForRetryAsync()).ShouldBeEmpty();
        await Service().SubmitOrderAsync(orderId);
        _provider.SubmittedOrders.ShouldBeEmpty();
        finishSecond.SetResult(FulfilmentOrderResult.Succeeded("SECOND"));
        (await second).Success.ShouldBeTrue();
        var order = await ReadAsync(orderId);
        (order.FulfilmentProviderReference, order.Status, order.FulfilmentErrorMessage).ShouldBe(("SECOND", OrderStatus.Processing, null));
    }

    /// <summary>
    /// The second attempt was certainly refused, but the first one may have arrived: its answer got lost while the second
    /// one ran, or after it ended.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnswerOfTheSlowFirstAttemptIsLost_TheSecondIsRefused_WaitsForAPerson(bool isFirstLostBefore)
    {
        var orderId = await CreateOrderAsync(OrderStatus.ReadyToFulfill, _ => { });
        var (first, finishFirst) = await StartSlowAttemptAsync(orderId);
        await MakeOlderAsync(orderId, 16);
        (await Service().SubmitOrderAsync(orderId)).Success.ShouldBeFalse();
        var (second, finishSecond) = await StartSlowAttemptAsync(orderId, isConfirmedNotReceived: true);

        async Task LoseFirstAsync()
        {
            finishFirst.SetResult(FulfilmentOrderResult.Unclear("The request timed out"));
            (await first).Success.ShouldBeFalse();
        }

        async Task RefuseSecondAsync()
        {
            finishSecond.SetResult(FulfilmentOrderResult.Refused("Try again later"));
            (await second).Success.ShouldBeFalse();
        }

        await (isFirstLostBefore ? LoseFirstAsync() : RefuseSecondAsync());
        await (isFirstLostBefore ? RefuseSecondAsync() : LoseFirstAsync());

        await MakeOlderAsync(orderId, 600);
        (await Service().GetOrdersReadyForRetryAsync()).ShouldBeEmpty();
        (await Service().SubmitOrderAsync(orderId)).Success.ShouldBeFalse();
        _provider.SubmittedOrders.ShouldBeEmpty();
        var order = await ReadAsync(orderId);
        order.Status.ShouldBe(OrderStatus.FulfilmentFailed);
        UnclearSubmission.NeedsConfirmation(order).ShouldBeTrue();
    }

    /// <summary>The first attempt was given up while it was still the only one. Its certain "no" ends the uncertainty.</summary>
    [Fact]
    public async Task SlowFirstAttemptIsRefusedAfterItWasGivenUp_NobodyHasToCheck()
    {
        var orderId = await CreateOrderAsync(OrderStatus.ReadyToFulfill, _ => { });
        var (first, finish) = await StartSlowAttemptAsync(orderId);
        await MakeOlderAsync(orderId, 16);
        (await Service().SubmitOrderAsync(orderId)).Success.ShouldBeFalse();

        finish.SetResult(FulfilmentOrderResult.Refused("Unknown product"));
        (await first).Success.ShouldBeFalse();

        var order = await ReadAsync(orderId);
        order.FulfilmentErrorMessage.ShouldBe("Unknown product");
        UnclearSubmission.NeedsConfirmation(order).ShouldBeFalse();
    }

    /// <summary>Another provider cannot recognise an order that the first one may have.</summary>
    [Fact]
    public async Task InterruptedAttemptAtAnotherProvider_WaitsForAPerson()
    {
        _provider.RecognisesRepeatedOrders = true;
        var other = _fixture.CreateDataBuilder().CreateFulfilmentProviderConfiguration("other-3pl", "Other 3PL");
        var orderId = await CreateInterruptedOrderAsync(OrderStatus.Processing, other.Id);

        (await Service().SubmitOrderAsync(orderId)).Success.ShouldBeFalse();

        _provider.SubmittedOrders.ShouldBeEmpty();
        UnclearSubmission.NeedsConfirmation(await ReadAsync(orderId)).ShouldBeTrue();
    }

    private async Task<(Task<CrudResult<Order>> Attempt, TaskCompletionSource<FulfilmentOrderResult> Finish)> StartSlowAttemptAsync(
        Guid orderId,
        bool isConfirmedNotReceived = false)
    {
        var started = new TaskCompletionSource();
        var finish = new TaskCompletionSource<FulfilmentOrderResult>();
        var slow = new Mock<IFulfilmentProvider>();
        slow.SetupGet(p => p.Metadata).Returns(_provider.Metadata);
        slow.Setup(p => p.SubmitOrderAsync(It.IsAny<FulfilmentOrderRequest>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                started.SetResult();
                return finish.Task;
            });
        var attempt = Task.Run(() => Service(slow.Object).SubmitOrderAsync(
            new SendOrderToProviderParameters { OrderId = orderId, IsConfirmedNotReceived = isConfirmedNotReceived }));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        return (attempt, finish);
    }

    private Task<Guid> CreateInterruptedOrderAsync(OrderStatus status = OrderStatus.Processing, Guid? configurationId = null) =>
        CreateOrderAsync(status, order =>
        {
            order.FulfilmentProviderConfigurationId = configurationId ?? _config.Id;
            order.DateUpdated = DateTime.UtcNow.AddMinutes(-16);
        });

    private async Task<Guid> CreateOrderAsync(OrderStatus status, Action<Order> change)
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse();
        data.AssignFulfilmentProviderToWarehouse(warehouse, _config);
        var order = data.CreateOrder(data.CreateInvoice(), warehouse, data.CreateShippingOption(warehouse: warehouse), status);
        data.CreateLineItem(order, name: "Product", amount: 10m);
        change(order);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return order.Id;
    }

    private Task<Order> ReadAsync(Guid orderId) => _fixture.DbContext.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId);

    private Task MakeOlderAsync(Guid orderId, int minutes)
    {
        var then = DateTime.UtcNow.AddMinutes(-minutes);
        return _fixture.DbContext.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(s => s.SetProperty(o => o.DateUpdated, then));
    }

    private FulfilmentService Service(IFulfilmentProvider? provider = null)
    {
        var manager = new Mock<IFulfilmentProviderManager>();
        manager.Setup(m => m.GetConfiguredProviderAsync(_config.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredFulfilmentProvider(provider ?? _provider, _config));
        return new FulfilmentService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            manager.Object,
            new ShipmentFactory(),
            Options.Create(new FulfilmentSettings { MaxRetryAttempts = 5 }),
            NullLogger<FulfilmentService>.Instance);
    }
}
