using System.Reflection;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Proposals;
using Merchello.Core.Mcp.Proposals.Handlers;
using Merchello.Core.Mcp.Services;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Factories;
using Merchello.Core.Shipping.Models;
using Merchello.Tests.Fulfilment.Providers;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.MultiStore;

/// <summary>
/// An order stays at the 3PL account that received it. A store cannot move to another account while the current one holds
/// its open orders, and an order that was sent before the store had its own row is still tracked.
/// </summary>
[Collection("Integration Tests")]
public class StoreFulfilmentAccountTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public StoreFulfilmentAccountTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    // "Row" is what the store has now: its own account, a row that uses the global account, or no row.
    [Theory]
    [InlineData("own", "page", OrderStatus.Processing, false)]
    [InlineData("own", "page", OrderStatus.OnHold, false)]
    [InlineData("own", "page", OrderStatus.Completed, true)]
    [InlineData("own", "delete", OrderStatus.Processing, false)]
    [InlineData("own", "delete", OrderStatus.Cancelled, true)]
    [InlineData("global", "page", OrderStatus.Processing, false)]
    [InlineData("global", "page", OrderStatus.Shipped, true)]
    [InlineData("global", "handoff", OrderStatus.Processing, false)]
    [InlineData("global", "handoff", OrderStatus.Completed, true)]
    [InlineData("global, older order", "page", OrderStatus.Processing, false)]
    [InlineData("none", "page", OrderStatus.Processing, false)]
    [InlineData("none", "page", OrderStatus.Completed, true)]
    [InlineData("none", "handoff", OrderStatus.Processing, false)]
    public async Task ChangingTheAccount_IsRefusedWhileTheCurrentOneHoldsOpenOrders(
        string row, string way, OrderStatus status, bool isAllowed)
    {
        var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Fulfilment);
        var store = await harness.CreateStoreAsync("uk");
        var otherStore = await harness.CreateStoreAsync("fr");
        var secretKey = await harness.GetSecretKeyAsync();
        var globalId = await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"));
        var rowId = row == "none"
            ? (Guid?)null
            : await harness.SeedRowAsync(store.Id, row == "own" ? await harness.CreateValuesAsync("UK") : null);
        await CreateOrderAsync(store.Id, row == "global, older order" ? globalId : rowId ?? globalId, status);
        // Another store's open order at the global account is no reason to refuse.
        await CreateOrderAsync(otherStore.Id, globalId, OrderStatus.Processing);
        var holder = row == "own" ? "UK" : "GLOBAL";
        var next = row == "own" ? "GLOBAL" : "UK";

        using var scope = harness.Enter(store);
        var message = way switch
        {
            "delete" => await DeleteAsync(harness, rowId!.Value),
            "handoff" => await HandOffAsync(harness),
            _ => (row == "own"
                ? await harness.PutAsync(useGlobal: true)
                : await harness.PutAsync(await harness.CreateValuesAsync("UK"), useGlobal: false)) is BadRequestObjectResult refused
                ? (string)refused.Value!
                : null
        };

        (await harness.GetInstanceValueAsync(secretKey)).ShouldBe($"{(isAllowed ? next : holder)}-{secretKey}");
        if (isAllowed)
        {
            message.ShouldBeNull();
        }
        else
        {
            message.ShouldNotBeNull().ShouldContain("open orders");
            message.ShouldContain("switch the provider off");
        }
    }

    // Entering the right account and sending again is the way out when the global account is closed.
    [Theory]
    [InlineData(OrderStatus.FulfilmentFailed, 1, true)]
    [InlineData(OrderStatus.Processing, 1, true)]
    [InlineData(OrderStatus.Processing, 2, false)]
    public async Task OrderThatTheAccountRefusedInAnOlderVersion_OnlyLetsTheStoreGo_AfterASingleAttempt(
        OrderStatus status, int attempts, bool isAllowed)
    {
        var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Fulfilment);
        var store = await harness.CreateStoreAsync("uk");
        var globalId = await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"));
        var orderId = await CreateOrderAsync(store.Id, globalId, status, reference: null, error: "401 Unauthorized");
        await ChangeOrderAsync(orderId, o => o.FulfilmentRetryCount = attempts);

        using var scope = harness.Enter(store);
        ((await EnterOwnAccountAsync(harness)) == null).ShouldBe(isAllowed);
    }

    [Theory]
    [InlineData(OrderStatus.Processing, null)]
    [InlineData(OrderStatus.OnHold, "")]
    [InlineData(OrderStatus.FulfilmentFailed, "Request timed out")]
    [InlineData(OrderStatus.FulfilmentFailed, "HTTP 503 error")]
    [InlineData(OrderStatus.FulfilmentFailed, "The answer for order 401 could not be read")]
    public async Task OrderWithoutAReferenceThatMayHaveArrived_StillCounts(OrderStatus status, string? error)
    {
        var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Fulfilment);
        var store = await harness.CreateStoreAsync("uk");
        var globalId = await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"));
        var orderId = await CreateOrderAsync(store.Id, globalId, status, reference: null, error);
        await ChangeOrderAsync(orderId, o => o.FulfilmentRetryCount = error is { Length: > 0 } ? 1 : 0);

        using var scope = harness.Enter(store);
        (await EnterOwnAccountAsync(harness)).ShouldNotBeNull().ShouldContain("open orders");
    }

    [Theory]
    [InlineData(true, "refused")]
    [InlineData(true, "refused", "refused")]
    [InlineData(false, "sent, then refused")]
    [InlineData(false, "sent, then not signed in")]
    [InlineData(false, "failed")]
    [InlineData(false, "timeout")]
    [InlineData(false, "timeout", "refused")]
    [InlineData(false, "refused", "timeout")]
    [InlineData(false, "refused", "timeout", "refused")]
    [InlineData(false, "interrupted", "refused")]
    public async Task FailedOrder_OnlyLetsTheStoreGo_WhenNoAttemptCanHaveArrived_AndIsThenSentToTheNewAccount(
        bool isAllowed, params string[] attempts)
    {
        using var package = new OtherPackage(typeof(OtherPackageFulfilmentProvider));
        var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Fulfilment, OtherPackageFulfilmentProvider.Alias);
        var store = await harness.CreateStoreAsync("uk");
        var globalId = await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"));
        var orderId = await CreateOrderToSendAsync(store.Id, globalId);

        using var scope = harness.Enter(store);
        foreach (var attempt in attempts)
        {
            await AttemptAsync(harness, orderId, globalId, attempt);
        }

        var message = await EnterOwnAccountAsync(harness);
        if (!isAllowed)
        {
            message.ShouldNotBeNull().ShouldContain("open orders");
            return;
        }

        message.ShouldBeNull();
        OtherPackageFulfilmentProvider.Answer = FulfilmentOrderResult.Succeeded;
        (await UseFulfilmentServiceAsync(harness, s => s.RetrySubmissionAsync(orderId))).Success.ShouldBeTrue();
        await ShouldBeAtTheNewAccountAsync(harness, orderId);
    }

    [Fact]
    public async Task RetryJob_SendsARefusedOrderToTheNewAccount()
    {
        using var package = new OtherPackage(typeof(OtherPackageFulfilmentProvider));
        var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Fulfilment, OtherPackageFulfilmentProvider.Alias);
        var store = await harness.CreateStoreAsync("uk");
        var globalId = await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"));
        var orderId = await CreateOrderToSendAsync(store.Id, globalId);
        using (harness.Enter(store))
        {
            await AttemptAsync(harness, orderId, globalId, "refused");
            (await EnterOwnAccountAsync(harness)).ShouldBeNull();
        }

        await ChangeOrderAsync(orderId, o => o.DateUpdated = DateTime.UtcNow.AddDays(-2));
        OtherPackageFulfilmentProvider.Answer = FulfilmentOrderResult.Succeeded;
        await UseFulfilmentServiceAsync(harness, async fulfilmentService =>
        {
            await using var services = new ServiceCollection()
                .AddSingleton<IFulfilmentService>(fulfilmentService)
                .AddSingleton(Mock.Of<IMerchelloNotificationPublisher>())
                .AddSingleton(_fixture.GetService<IStoreContext>())
                .AddSingleton(_fixture.GetService<IMerchelloMultiStoreService>())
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
            return true;
        });

        using var scope = harness.Enter(store);
        await ShouldBeAtTheNewAccountAsync(harness, orderId);
    }

    // Staff cannot open the order of a deleted invoice, so they could never ship or cancel it.
    [Theory]
    [InlineData(null, true)]
    [InlineData(ShipmentStatus.Shipped, true)]
    [InlineData(ShipmentStatus.Preparing, false)]
    public async Task OrderOfADeletedInvoice_OnlyCountsWhileTheAccountHoldsAParcel(ShipmentStatus? parcel, bool isAllowed)
    {
        var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Fulfilment);
        var store = await harness.CreateStoreAsync("uk");
        var globalId = await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"));
        var orderId = await CreateOrderAsync(store.Id, globalId, OrderStatus.Processing, "3PL-77", parcel: parcel);

        using var scope = harness.Enter(store);
        var invoices = _fixture.GetService<IInvoiceService>();
        Guid invoiceId;
        await using (var db = _fixture.CreateDbContext())
        {
            invoiceId = (await db.Orders.SingleAsync(o => o.Id == orderId)).InvoiceId;
        }

        (await invoices.SoftDeleteInvoicesAsync([invoiceId])).ShouldBe(1);
        (await invoices.GetInvoiceAsync(invoiceId)).ShouldBeNull();

        var message = await EnterOwnAccountAsync(harness);
        if (isAllowed)
        {
            message.ShouldBeNull();
            return;
        }

        message.ShouldNotBeNull().ShouldContain("3PL-77");
        message.ShouldContain("fulfilment provider's own system");

        // Staff do what the message says, and the provider reports it.
        (await UseFulfilmentServiceAsync(harness, s => s.ProcessStatusUpdateAsync(new FulfilmentStatusUpdate
        {
            ProviderReference = "3PL-77",
            ProviderStatus = "Cancelled",
            MappedStatus = OrderStatus.Cancelled,
            StatusDate = DateTime.UtcNow,
            ProviderConfigurationId = globalId,
            ProviderKey = harness.Alias
        }))).Success.ShouldBeTrue();
        (await EnterOwnAccountAsync(harness)).ShouldBeNull();
    }

    // The order stays partly shipped, so no later update can end it.
    [Theory]
    [InlineData(OrderStatus.PartiallyShipped, ShipmentStatus.Cancelled, false, true)]
    [InlineData(OrderStatus.PartiallyShipped, ShipmentStatus.Preparing, false, false)]
    [InlineData(OrderStatus.PartiallyShipped, ShipmentStatus.Preparing, true, true)]
    // On hold, deleting the invoice cancels the waiting parcel in Merchello, and the 3PL still has it.
    [InlineData(OrderStatus.OnHold, ShipmentStatus.Preparing, false, false)]
    [InlineData(OrderStatus.OnHold, ShipmentStatus.Preparing, true, true)]
    [InlineData(OrderStatus.OnHold, ShipmentStatus.Cancelled, true, true)]
    public async Task PartlySentOrderOfADeletedInvoice_StopsCountingWhenTheAccountCancelledTheRest(
        OrderStatus status, ShipmentStatus rest, bool isReportedAsCancelled, bool isAllowed)
    {
        var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Fulfilment);
        var store = await harness.CreateStoreAsync("uk");
        var globalId = await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"));
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice();
        invoice.StoreId = store.Id;
        var order = builder.CreateOrder(invoice, status: status);
        order.StoreId = store.Id;
        order.FulfilmentProviderConfigurationId = globalId;
        order.FulfilmentProviderReference = "3PL-7";
        foreach (var (id, parcelStatus) in new[] { ("sent", ShipmentStatus.Shipped), ("rest", rest) })
        {
            var parcel = builder.CreateShipment(order);
            parcel.ProviderShipmentId = id;
            parcel.Status = parcelStatus;
        }

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        using var scope = harness.Enter(store);
        (await _fixture.GetService<IInvoiceService>().SoftDeleteInvoicesAsync([invoice.Id])).ShouldBe(1);
        if (isReportedAsCancelled)
        {
            await UseFulfilmentServiceAsync(harness, s => s.ProcessShipmentUpdateAsync(new FulfilmentShipmentUpdate
            {
                ProviderReference = "3PL-7",
                ProviderShipmentId = "rest",
                OrderId = order.Id,
                IsCancelled = true,
                ProviderConfigurationId = globalId,
                ProviderKey = harness.Alias
            }));
        }

        ((await EnterOwnAccountAsync(harness)) == null).ShouldBe(isAllowed);
    }

    [Theory]
    [InlineData("own")]
    [InlineData("global")]
    public async Task OtherChanges_AreAllowedWhileTheAccountHoldsOpenOrders(string row)
    {
        var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Fulfilment);
        var store = await harness.CreateStoreAsync("uk");
        await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"));
        var rowId = await harness.SeedRowAsync(store.Id, row == "own" ? await harness.CreateValuesAsync("UK") : null);
        await CreateOrderAsync(store.Id, rowId, OrderStatus.Processing);

        using var scope = harness.Enter(store);
        (await harness.PutAsync(displayName: "Renamed")).ShouldBeOfType<OkObjectResult>();
        await harness.SwitchAsync(false);
        await harness.SwitchAsync(true);
        (await harness.IsOnAsync()).ShouldBeTrue();
        if (row == "own")
        {
            (await harness.PutAsync(await harness.CreateValuesAsync("UK2"))).ShouldBeOfType<OkObjectResult>("a new token of the same account");
        }
    }

    /// <summary>
    /// The global account also holds the orders of stores that use the global settings, with or without a row of their own.
    /// </summary>
    [Theory]
    [InlineData("delete", "global", OrderStatus.Processing, false)]
    [InlineData("delete", "global", OrderStatus.Completed, true)]
    [InlineData("delete", "store on global", OrderStatus.OnHold, false)]
    [InlineData("delete", "store on own", OrderStatus.Processing, true)]
    [InlineData("other channel", "global", OrderStatus.Processing, false)]
    [InlineData("other channel", "store on global", OrderStatus.Processing, false)]
    [InlineData("other channel", "store on own", OrderStatus.Processing, true)]
    [InlineData("other channel", "global", OrderStatus.Shipped, true)]
    [InlineData("new token", "global", OrderStatus.Processing, true)]
    public async Task ChangingTheGlobalAccount_IsRefusedWhileItHoldsOpenOrders(
        string change, string holder, OrderStatus status, bool isAllowed)
    {
        var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Fulfilment);
        var store = await harness.CreateStoreAsync("uk");
        var values = await harness.CreateValuesAsync("GLOBAL");
        var globalId = await harness.SeedRowAsync(null, values);
        var rowId = holder == "global"
            ? globalId
            : await harness.SeedRowAsync(store.Id, holder == "store on own" ? await harness.CreateValuesAsync("UK") : null);
        var orderId = await CreateOrderAsync(store.Id, rowId, status);

        string? message = null;
        if (change == "delete")
        {
            message = await DeleteAsync(harness, globalId);
        }
        else
        {
            values[change == "new token" ? await harness.GetSecretKeyAsync() : "ChannelId"] = "43";
            message = await harness.UseFulfilmentManagerAsync(async m =>
            {
                var row = (await m.GetConfiguredProviderAsync(globalId))!.Configuration!;
                try
                {
                    await m.SaveConfigurationAsync(new FulfilmentProviderConfiguration
                    {
                        Id = globalId,
                        ProviderKey = row.ProviderKey,
                        DisplayName = row.DisplayName,
                        IsEnabled = row.IsEnabled,
                        SettingsJson = JsonSerializer.Serialize(values)
                    });
                    return null;
                }
                catch (FulfilmentAccountInUseException ex)
                {
                    return ex.Message;
                }
            });
        }

        await using var db = _fixture.CreateDbContext();
        (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId)).FulfilmentProviderConfigurationId
            .ShouldBe(isAllowed && change == "delete" && holder == "global" ? null : rowId);
        if (isAllowed)
        {
            message.ShouldBeNull();
        }
        else
        {
            message.ShouldNotBeNull().ShouldContain("every store that uses the global settings");
        }
    }

    /// <summary>
    /// Such a provider can be deleted while it has orders. The order then no longer says that it was being sent there, so
    /// it must wait for a person before it goes to the next provider. A certain refusal needs no check.
    /// </summary>
    [Theory]
    [InlineData("interrupted", false)]
    [InlineData("refused", true)]
    public async Task ProviderThatCannotTrackOrders_IsDeleted_InterruptedOrderIsNotSentAgainUnchecked(string outcome, bool isSentAgain)
    {
        using var package = new OtherPackage(typeof(OtherPackageFulfilmentProvider));
        var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Fulfilment, OtherPackageFulfilmentProvider.Alias);
        var store = await harness.CreateStoreAsync("uk");
        var globalId = await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"));
        var orderId = await CreateOrderToSendAsync(store.Id, globalId);
        await AttemptAsync(harness, orderId, globalId, outcome);

        (await DeleteAsync(harness, globalId)).ShouldBeNull();
        List<string> sentTo = [];
        OtherPackageFulfilmentProvider.Answer = account =>
        {
            sentTo.Add(account);
            return FulfilmentOrderResult.Succeeded(account);
        };
        var newId = await harness.SeedRowAsync(null, await harness.CreateValuesAsync("NEW"));
        await using var db = _fixture.CreateDbContext();
        await db.Warehouses.ExecuteUpdateAsync(s => s.SetProperty(w => w.FulfilmentProviderConfigurationId, newId));
        await UseFulfilmentServiceAsync(harness, s => s.SubmitOrderAsync(orderId));

        sentTo.Count.ShouldBe(isSentAgain ? 1 : 0);
        var order = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId);
        UnclearSubmission.NeedsConfirmation(order).ShouldBe(!isSentAgain);
    }

    [Theory]
    [InlineData(OrderStatus.Processing, false)]
    [InlineData(OrderStatus.Completed, true)]
    public async Task AStoresOwnChannel_CannotChangeWhileItHoldsOpenOrders(OrderStatus status, bool isAllowed)
    {
        var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Fulfilment);
        var store = await harness.CreateStoreAsync("uk");
        await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"));
        var values = await harness.CreateValuesAsync("UK");
        await CreateOrderAsync(store.Id, await harness.SeedRowAsync(store.Id, values), status);
        values["ChannelId"] = "43";

        using var scope = harness.Enter(store);
        ((await harness.PutAsync(values)) is OkObjectResult).ShouldBe(isAllowed);
    }

    [Fact]
    public async Task OverrideOfAProviderWithoutAnAccount_CanBeRemovedWithOpenOrders()
    {
        var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Fulfilment, "supplier-direct");
        var store = await harness.CreateStoreAsync("uk");
        var globalId = await harness.SeedRowAsync(null, values: null);
        var rowId = await harness.SeedRowAsync(store.Id, values: null);
        var orderId = await CreateOrderAsync(store.Id, rowId, OrderStatus.Processing);

        using var scope = harness.Enter(store);
        (await DeleteAsync(harness, rowId)).ShouldBeNull();

        await using var db = _fixture.CreateDbContext();
        (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId)).FulfilmentProviderConfigurationId.ShouldBe(globalId);
    }

    [Fact]
    public async Task OrdersSentBeforeTheStoreHadARow_AreStillPolledAndUpdated()
    {
        var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Fulfilment);
        var store = await harness.CreateStoreAsync("uk");
        var otherStore = await harness.CreateStoreAsync("fr");
        var globalId = await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"));
        var orderId = await CreateOrderAsync(store.Id, globalId, OrderStatus.Processing);
        await CreateOrderAsync(otherStore.Id, globalId, OrderStatus.Processing, "3PL-2");

        using (harness.Enter(store))
        {
            (await PolledAsync()).ShouldBe([orderId]);
            await harness.ReorderAsync(globalId);
            (await PolledAsync()).ShouldBe([orderId], "changing the order of providers must not stop tracking");

            var rowId = (await harness.GetRowAsync())!.Id;
            rowId.ShouldNotBe(globalId);
            var updated = await UseFulfilmentServiceAsync(harness, s => s.ProcessStatusUpdateAsync(new FulfilmentStatusUpdate
            {
                ProviderReference = "3PL-1",
                ProviderStatus = "Completed",
                MappedStatus = OrderStatus.Shipped,
                StatusDate = DateTime.UtcNow,
                ProviderConfigurationId = rowId,
                ProviderKey = harness.Alias
            }));
            updated.Success.ShouldBeTrue();
        }

        // A store with its own account does not ask that account about orders it never received.
        var ownRowId = await harness.SeedRowAsync(otherStore.Id, await harness.CreateValuesAsync("FR"));
        using (harness.Enter(otherStore))
        {
            (await harness.GetRowAsync())!.Id.ShouldBe(ownRowId);
            (await PolledAsync()).ShouldBeEmpty();
        }

        async Task<List<Guid>> PolledAsync()
        {
            var rowId = (await harness.GetRowAsync())!.Id;
            return (await UseFulfilmentServiceAsync(harness, s => s.GetOrdersForPollingAsync(rowId))).Select(o => o.Id).ToList();
        }
    }

    // The shipping method mapping is part of the settings. A row that uses the global ones needs the global mapping.
    [Fact]
    public async Task StoreRowOnTheGlobalAccount_KeepsTheGlobalShippingMethodMapping_WithoutItsSecrets()
    {
        var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Fulfilment);
        var store = await harness.CreateStoreAsync("uk");
        var values = await harness.CreateValuesAsync("GLOBAL");
        values["DefaultShippingMethod"] = "Mapped";
        await harness.SeedRowAsync(null, values);
        await harness.SeedRowAsync(store.Id, values: null);

        using var scope = harness.Enter(store);
        var row = (FulfilmentProviderConfiguration)(await harness.GetRowAsync())!;

        FulfilmentService.ResolveShippingServiceCode(new Order { ShippingServiceCode = "raw" }, row.GlobalSettingsWithoutSecretsJson).ShouldBe("Mapped");
        row.SettingsJson.ShouldBeNull();
        row.GlobalSettingsWithoutSecretsJson!.ShouldNotContain($"GLOBAL-{await harness.GetSecretKeyAsync()}");
    }

    private static async Task<string?> EnterOwnAccountAsync(StoreProviderHarness harness) =>
        await harness.PutAsync(await harness.CreateValuesAsync("UK"), useGlobal: false) is BadRequestObjectResult refused
            ? (string)refused.Value!
            : null;

    private async Task AttemptAsync(StoreProviderHarness harness, Guid orderId, Guid globalId, string outcome)
    {
        if (outcome == "interrupted")
        {
            // The site stopped while the order was being sent.
            await ChangeOrderAsync(orderId, o =>
            {
                o.Status = OrderStatus.Processing;
                o.FulfilmentProviderConfigurationId = globalId;
                o.DateUpdated = DateTime.UtcNow.AddHours(-1);
            });
            return;
        }

        OtherPackageFulfilmentProvider.Answer = account =>
        {
            account.ShouldStartWith("GLOBAL");
            return outcome switch
            {
                "refused" => FulfilmentOrderResult.Refused("The account is closed."),
                "sent, then refused" => FulfilmentOrderResult.Failed("The order was created, but its label could not be made: 403 Forbidden"),
                "sent, then not signed in" => FulfilmentOrderResult.Failed("Reading the order back failed: Response status code does not indicate success: 401 (Unauthorized)."),
                "failed" => FulfilmentOrderResult.Failed("The account is closed."),
                _ => throw new TimeoutException("No answer.")
            };
        };
        (await UseFulfilmentServiceAsync(harness, s => s.SubmitOrderAsync(orderId))).Success.ShouldBeFalse();
    }

    private async Task ShouldBeAtTheNewAccountAsync(StoreProviderHarness harness, Guid orderId)
    {
        await using var db = _fixture.CreateDbContext();
        var order = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId);
        order.FulfilmentProviderReference.ShouldBe("UK-apiKey");
        order.FulfilmentProviderConfigurationId.ShouldBe((await harness.GetRowAsync())!.Id);
        order.ExtendedData.Keys.ShouldNotContain("Fulfilment:EveryAttemptRefused");
    }

    private async Task ChangeOrderAsync(Guid orderId, Action<Order> change)
    {
        await using var db = _fixture.CreateDbContext();
        change(await db.Orders.SingleAsync(o => o.Id == orderId));
        await db.SaveChangesAsync();
    }

    private async Task<Guid> CreateOrderToSendAsync(Guid storeId, Guid globalId)
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse();
        warehouse.FulfilmentProviderConfigurationId = globalId;
        var invoice = builder.CreateInvoice();
        invoice.StoreId = storeId;
        var order = builder.CreateOrder(invoice, warehouse, status: OrderStatus.ReadyToFulfill);
        order.StoreId = storeId;
        await builder.SaveChangesAsync();
        return order.Id;
    }

    private static Task<string?> DeleteAsync(StoreProviderHarness harness, Guid rowId) => harness.UseFulfilmentManagerAsync(async m =>
    {
        try
        {
            (await m.DeleteConfigurationAsync(rowId)).ShouldBeTrue();
            return null;
        }
        catch (FulfilmentAccountInUseException ex)
        {
            return ex.Message;
        }
    });

    private static Task<string?> HandOffAsync(StoreProviderHarness harness) => harness.UseServicesAsync(async services =>
    {
        var handler = new ProviderHandoffProposalHandler(new McpProviderInspectorService(services), services);
        var result = await handler.CompleteHandoffAsync(
            new McpActionProposal
            {
                PayloadJson = JsonSerializer.Serialize(new { category = StoreProviderHarness.Fulfilment, alias = harness.Alias, configuration = new { } })
            },
            await harness.CreateValuesAsync("UK"),
            enableAfterSave: true,
            isTestModeOverride: null,
            new McpProposalExecuteContext
            {
                UserKey = Guid.NewGuid(),
                UserName = "editor",
                CurrentUser = Mock.Of<IUser>(),
                BaseUrl = "https://shop.example"
            });
        return result.Success ? null : string.Join(" ", result.Messages.Select(m => m.Message));
    });

    private Task<T> UseFulfilmentServiceAsync<T>(StoreProviderHarness harness, Func<FulfilmentService, Task<T>> action) =>
        harness.UseFulfilmentManagerAsync(m => action(new FulfilmentService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            m,
            _fixture.GetService<ShipmentFactory>(),
            Options.Create(new FulfilmentSettings()),
            NullLogger<FulfilmentService>.Instance,
            storeContext: _fixture.GetService<IStoreContext>())));

    private async Task<Guid> CreateOrderAsync(
        Guid storeId,
        Guid providerRowId,
        OrderStatus status,
        string? reference = "3PL-1",
        string? error = null,
        ShipmentStatus? parcel = null)
    {
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice();
        invoice.StoreId = storeId;
        var order = builder.CreateOrder(invoice, status: status);
        order.StoreId = storeId;
        order.FulfilmentProviderConfigurationId = providerRowId;
        order.FulfilmentProviderReference = reference;
        order.FulfilmentErrorMessage = error;
        if (parcel.HasValue)
        {
            var shipment = builder.CreateShipment(order);
            shipment.ProviderShipmentId = "parcel-1";
            shipment.Status = parcel.Value;
        }

        await builder.SaveChangesAsync();
        return order.Id;
    }
}
