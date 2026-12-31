using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shipping.Factories;
using Merchello.Core.Shipping.Models;
using Merchello.Tax.Services;
using Merchello.Tests.Fulfilment.Providers;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.MultiStore;

/// <summary>
/// A store changes its 3PL account or its own credentials the way staff do it, with the real services from start to end.
/// </summary>
[Collection("Integration Tests")]
public class StoreAccountChangeTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public StoreAccountChangeTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    // The advice of the refusal, step by step, with the real payment, hold, release and submission services.
    [Fact]
    public async Task BusyStore_FollowsTheMessage_AndEachPaidOrderReachesTheNewAccountOnce()
    {
        using var package = new OtherPackage(typeof(OtherPackageFulfilmentProvider));
        ConcurrentQueue<string> sent = [];
        OtherPackageFulfilmentProvider.Answer = account =>
        {
            sent.Enqueue(account);
            return FulfilmentOrderResult.Succeeded($"{account}-{sent.Count}");
        };
        var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Fulfilment, OtherPackageFulfilmentProvider.Alias);
        UseRealProviders(harness);
        var store = await harness.CreateStoreAsync("uk");
        var globalId = await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"));
        var first = await CreateOrderAsync(store.Id, globalId);
        var second = await CreateOrderAsync(store.Id, globalId);

        using var scope = harness.Enter(store);
        await PayAsync(first.InvoiceId);
        sent.ShouldBe(["GLOBAL-apiKey"]);
        (await EnterOwnAsync(harness)).ShouldNotBeNull().ShouldContain("switch the provider off");

        await harness.SwitchAsync(false);
        await PayAsync(second.InvoiceId);
        sent.Count.ShouldBe(1, "while it is off, new orders are not sent");
        (await EnterOwnAsync(harness)).ShouldNotBeNull("the first order is still open");
        (await _fixture.GetService<IInvoiceService>().UpdateOrderStatusAsync(new UpdateOrderStatusParameters
            { OrderId = first.Id, NewStatus = OrderStatus.Shipped })).Success.ShouldBeTrue();
        (await EnterOwnAsync(harness)).ShouldBeNull();
        await harness.SwitchAsync(true);
        sent.Count.ShouldBe(1);

        var holds = _fixture.GetService<IOrderHoldService>();
        var placed = await holds.PlaceAsync(new PlaceOrderHoldParameters { OrderId = second.Id, Reason = "New 3PL account" });
        placed.ResultObject.ShouldBe(OrderStatus.OnHold, string.Join(" ", placed.Messages.Select(m => m.Message)));
        var hold = (await holds.GetHoldsAsync(second.InvoiceId)).ShouldHaveSingleItem();
        var release = new ReleaseOrderHoldParameters
            { OrderId = second.Id, HoldVersion = hold.Version, AcknowledgedWarnings = hold.Warnings, Reason = "Send it" };
        (await holds.ReleaseAsync(release)).Success.ShouldBeTrue();
        await holds.ReleaseAsync(release);

        sent.ShouldBe(["GLOBAL-apiKey", "UK-apiKey"]);
        await using var db = _fixture.CreateDbContext();
        var order = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == second.Id);
        order.FulfilmentProviderReference.ShouldBe("UK-apiKey-2");
        order.FulfilmentProviderConfigurationId.ShouldBe((await harness.GetRowAsync())!.Id);
    }

    // A refused order also follows the store back to the global account.
    [Fact]
    public async Task OwnAccountRemoved_RefusedOrderGoesToTheGlobalAccount_AndAnAcceptedOneStillBlocks()
    {
        using var package = new OtherPackage(typeof(OtherPackageFulfilmentProvider));
        OtherPackageFulfilmentProvider.Answer = a => a.StartsWith("UK") ? FulfilmentOrderResult.Refused("Closed") : FulfilmentOrderResult.Succeeded(a);
        var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Fulfilment, OtherPackageFulfilmentProvider.Alias);
        var store = await harness.CreateStoreAsync("uk");
        var globalId = await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"));
        var rowId = await harness.SeedRowAsync(store.Id, await harness.CreateValuesAsync("UK"));
        var order = await CreateOrderAsync(store.Id, globalId);
        var accepted = await CreateOrderAsync(store.Id, globalId);
        await ChangeAsync(accepted.Id, o =>
        {
            o.Status = OrderStatus.Processing;
            o.FulfilmentProviderConfigurationId = rowId;
            o.FulfilmentProviderReference = "UK-9";
            o.FulfilmentErrorMessage = "401 Unauthorized";
        });

        using var scope = harness.Enter(store);
        (await SubmitAsync(harness, s => s.SubmitOrderAsync(order.Id))).Success.ShouldBeFalse();
        await Should.ThrowAsync<FulfilmentAccountInUseException>(() => harness.UseFulfilmentManagerAsync(m => m.DeleteConfigurationAsync(rowId)));
        await ChangeAsync(accepted.Id, o => o.Status = OrderStatus.Completed);
        (await harness.UseFulfilmentManagerAsync(m => m.DeleteConfigurationAsync(rowId))).ShouldBeTrue();

        (await SubmitAsync(harness, s => s.RetrySubmissionAsync(order.Id))).Success.ShouldBeTrue();
        await using var db = _fixture.CreateDbContext();
        var sent = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == order.Id);
        sent.FulfilmentProviderReference.ShouldBe("GLOBAL-apiKey");
        sent.FulfilmentProviderConfigurationId.ShouldBe(globalId);
    }

    // Encrypted text differs at every write, and can be long.
    [Theory]
    [InlineData(StoreProviderHarness.Payment, false)]
    [InlineData(StoreProviderHarness.Payment, true)]
    [InlineData(StoreProviderHarness.Shipping, false)]
    [InlineData(StoreProviderHarness.Shipping, true)]
    [InlineData(StoreProviderHarness.Fulfilment, false)]
    [InlineData(StoreProviderHarness.Fulfilment, true)]
    [InlineData(StoreProviderHarness.Tax, false)]
    [InlineData(StoreProviderHarness.Tax, true)]
    [InlineData(StoreProviderHarness.AddressLookup, false)]
    [InlineData(StoreProviderHarness.AddressLookup, true)]
    [InlineData(StoreProviderHarness.Review, false)]
    [InlineData(StoreProviderHarness.Review, true)]
    [InlineData(StoreProviderHarness.ExchangeRate, true)]
    public async Task EncryptedSettings_AreSavedOnce_AndSurviveAnOverlap(string kind, bool overlaps)
    {
        var harness = new StoreProviderHarness(_fixture, kind, protector: new DataProtectionProviderSettingsProtector(new EphemeralDataProtectionProvider()));
        var store = await harness.CreateStoreAsync("uk");
        var values = kind == StoreProviderHarness.ExchangeRate ? new Dictionary<string, string> { ["entered"] = "UK" } : await harness.CreateValuesAsync("UK");
        values[values.Keys.First()] += new string('x', 6000);
        await harness.SeedRowAsync(null, kind == StoreProviderHarness.ExchangeRate ? null : await harness.CreateValuesAsync("GLOBAL"));
        var rowId = await harness.SeedRowAsync(store.Id, values: null, isEnabled: harness.HasSwitchPerProvider);
        var own = harness.Protect(values);
        var updates = new Watch(overlaps ? c => SaveAsync(c, harness, rowId, own) : _ => Task.CompletedTask);

        using var scope = harness.Enter(store);
        using (harness.Intercept(updates))
        {
            if (overlaps)
            {
                await harness.SwitchAsync(true);
            }
            else
            {
                (await harness.PutAsync(values, useGlobal: false)).ShouldBeOfType<OkObjectResult>();
                var saved = updates.Count;
                (await harness.PutAsync(values, useGlobal: false)).ShouldBeOfType<OkObjectResult>();
                (updates.Count - saved).ShouldBeLessThanOrEqualTo(2, "an encrypted value that was not changed by others needs no second attempt");
            }
        }

        JsonSerializer.Deserialize<Dictionary<string, string>>((await harness.ReadStoredTextAsync(store.Id))!)![values.Keys.First()].ShouldBe(values[values.Keys.First()]);
        (await harness.GetRowAsync())!.UsesGlobalConfiguration.ShouldBeFalse();
    }

    private void UseRealProviders(StoreProviderHarness harness)
    {
        var mock = _fixture.FulfilmentProviderManagerMock;
        mock.Setup(m => m.GetConfiguredProviderAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns((Guid id, CancellationToken ct) => harness.UseFulfilmentManagerAsync(m => m.GetConfiguredProviderAsync(id, ct)));
        mock.Setup(m => m.GetProviderAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns((string key, bool on, CancellationToken ct) => harness.UseFulfilmentManagerAsync(m => m.GetProviderAsync(key, on, ct)));
    }

    private async Task PayAsync(Guid invoiceId)
    {
        await using var db = _fixture.CreateDbContext();
        var total = (await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoiceId)).Total;
        (await _fixture.GetService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
            { InvoiceId = invoiceId, ProviderAlias = "stripe", TransactionId = $"pi_{invoiceId:N}", Amount = total })).Success.ShouldBeTrue();
    }

    private async Task<Order> CreateOrderAsync(Guid storeId, Guid providerRowId)
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse();
        warehouse.FulfilmentProviderConfigurationId = providerRowId;
        var invoice = builder.CreateInvoice(total: 20m);
        invoice.StoreId = storeId;
        var order = builder.CreateOrder(invoice, warehouse, status: OrderStatus.ReadyToFulfill);
        order.StoreId = storeId;
        builder.CreateLineItem(order, amount: 20m, taxRate: 0m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return order;
    }

    private async Task ChangeAsync(Guid id, Action<Order> change)
    {
        await using var db = _fixture.CreateDbContext();
        change(await db.Orders.SingleAsync(o => o.Id == id));
        await db.SaveChangesAsync();
    }

    private static async Task<string?> EnterOwnAsync(StoreProviderHarness harness) =>
        await harness.PutAsync(await harness.CreateValuesAsync("UK"), useGlobal: false) is BadRequestObjectResult refused ? (string)refused.Value! : null;

    private Task<T> SubmitAsync<T>(StoreProviderHarness harness, Func<FulfilmentService, Task<T>> action) =>
        harness.UseFulfilmentManagerAsync(m => action(new FulfilmentService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(), m, _fixture.GetService<ShipmentFactory>(),
            Options.Create(new FulfilmentSettings()), NullLogger<FulfilmentService>.Instance, storeContext: _fixture.GetService<IStoreContext>())));

    private static async Task SaveAsync(DbCommand running, StoreProviderHarness harness, Guid rowId, string text)
    {
        if (running.Connection is not Microsoft.Data.Sqlite.SqliteConnection connection)
        {
            await harness.ChangeRowAsync(rowId, r => r.SettingsJson = text);
            return;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = (Microsoft.Data.Sqlite.SqliteTransaction?)running.Transaction;
        command.CommandText = "UPDATE merchelloProviderConfigurations SET SettingsJson = $text WHERE lower(Id) = $id";
        command.Parameters.AddWithValue("$text", text);
        command.Parameters.AddWithValue("$id", rowId.ToString("D").ToLowerInvariant());
        (await command.ExecuteNonQueryAsync()).ShouldBe(1);
    }

    private sealed class Watch(Func<DbCommand, Task> first) : DbCommandInterceptor
    {
        public int Count { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            await SeeAsync(command);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            await SeeAsync(command);
            return result;
        }

        private async Task SeeAsync(DbCommand command)
        {
            if (command.CommandText.Contains("UPDATE ") && command.CommandText.Contains("merchelloProviderConfigurations") && ++Count == 1)
            {
                await first(command);
            }
        }
    }
}
