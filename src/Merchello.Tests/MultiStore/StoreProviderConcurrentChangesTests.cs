using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.Json;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Shouldly;
using Xunit;

namespace Merchello.Tests.MultiStore;

/// <summary>
/// Two people change the same store provider at the same moment: one enters the store's own credentials, the other uses
/// the switch, the order or a payment method. The credentials that were just entered must stay in use.
/// </summary>
[Collection("Integration Tests")]
public class StoreProviderConcurrentChangesTests : IClassFixture<ServiceTestFixture>
{
    private const string UsesGlobal = """{"$use":"global"}""";
    private const string OwnSettings = """{"entered":"UK"}""";

    private readonly ServiceTestFixture _fixture;

    public StoreProviderConcurrentChangesTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Theory]
    [InlineData(StoreProviderHarness.Payment, "switch", null, true)]
    [InlineData(StoreProviderHarness.Payment, "switch", UsesGlobal, false)]
    [InlineData(StoreProviderHarness.Payment, "method", null, true)]
    [InlineData(StoreProviderHarness.Payment, "method order", null, true)]
    [InlineData(StoreProviderHarness.Payment, "name", null, true)]
    [InlineData(StoreProviderHarness.Shipping, "name", null, true)]
    [InlineData(StoreProviderHarness.Fulfilment, "name", null, true)]
    [InlineData(StoreProviderHarness.Payment, "name, as the page sends it", null, true)]
    [InlineData(StoreProviderHarness.Shipping, "switch", null, true)]
    [InlineData(StoreProviderHarness.Shipping, "switch", UsesGlobal, false)]
    [InlineData(StoreProviderHarness.Fulfilment, "switch", null, true)]
    [InlineData(StoreProviderHarness.Fulfilment, "switch", UsesGlobal, false)]
    [InlineData(StoreProviderHarness.Tax, "switch", null, true)]
    [InlineData(StoreProviderHarness.ExchangeRate, "switch", null, true)]
    [InlineData(StoreProviderHarness.AddressLookup, "switch", null, true)]
    [InlineData(StoreProviderHarness.AddressLookup, "switch off", null, true)]
    [InlineData(StoreProviderHarness.Review, "switch", null, true)]
    public async Task OwnCredentialsSavedDuringAnotherChange_StayInUse(string kind, string change, string? stored, bool isGlobalOn)
    {
        var harness = new StoreProviderHarness(_fixture, kind);
        var store = await harness.CreateStoreAsync("uk");
        var values = await harness.CreateValuesAsync("UK");
        var own = values.Count == 0 ? OwnSettings : JsonSerializer.Serialize(values);
        await harness.SeedRowAsync(null, values.Count == 0 ? null : await harness.CreateValuesAsync("GLOBAL"), isEnabled: isGlobalOn);
        // A kind with one active provider only changes the row that becomes active or inactive.
        var rowId = await harness.SeedRowAsync(store.Id, values: null, isEnabled: harness.HasSwitchPerProvider || change == "switch off");
        await harness.ChangeRowAsync(rowId, r => r.SettingsJson = stored);
        var otherSave = new SaveBeforeUpdate(command => SaveSettingsAsync(command, harness, rowId, own));

        using var scope = harness.Enter(store);
        using (harness.Intercept(otherSave))
        {
            switch (change)
            {
                case "switch" or "switch off":
                    await harness.SwitchAsync(change == "switch");
                    break;
                case "name" or "name, as the page sends it":
                    (await harness.PutAsync(displayName: "Renamed", useGlobal: change == "name" ? null : true)).ShouldBeOfType<OkObjectResult>();
                    break;
                default:
                    (await harness.UsePaymentManagerAsync(async m =>
                    {
                        var method = (await m.GetProviderAsync(harness.Alias, false))!.Provider.GetAvailablePaymentMethods().First().Alias;
                        return change == "method"
                            ? (await m.SetMethodEnabledAsync(rowId, method, false)).Success
                            : (await m.UpdateMethodSortOrderAsync(rowId, [method])).Success;
                    })).ShouldBeTrue();
                    break;
            }
        }

        otherSave.Runs.ShouldBe(1);
        (await harness.ReadStoredTextAsync(store.Id)).ShouldBe(own, "the account that was just entered must stay in use");
        (await harness.GetRowAsync())!.UsesGlobalConfiguration.ShouldBeFalse();
        (await harness.IsOnAsync()).ShouldBe(change != "switch off", "and the other change counts too");
        if (values.Count > 0)
        {
            var secretKey = await harness.GetSecretKeyAsync();
            (await harness.GetInstanceValueAsync(secretKey)).ShouldBe($"UK-{secretKey}");
        }
    }

    [Fact]
    public async Task SettingsThatChangeAgainAndAgain_AreNeverOverwritten()
    {
        var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Payment);
        var store = await harness.CreateStoreAsync("uk");
        await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"), isEnabled: false);
        var rowId = await harness.SeedRowAsync(store.Id, values: null);
        var run = 0;
        var otherSave = new SaveBeforeUpdate(
            command => SaveSettingsAsync(command, harness, rowId, run++ % 2 == 0 ? UsesGlobal : null),
            maxRuns: int.MaxValue);

        using var scope = harness.Enter(store);
        using (harness.Intercept(otherSave))
        {
            await Should.ThrowAsync<DbUpdateException>(() => harness.SwitchAsync(true));
        }

        otherSave.Runs.ShouldBeInRange(2, 10);
    }

    [Fact]
    public async Task ManyChangesAtOnce_LeaveOneConsistentRow()
    {
        var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Payment);
        var store = await harness.CreateStoreAsync("uk");
        var secretKey = await harness.GetSecretKeyAsync();
        var values = await harness.CreateValuesAsync("UK");
        var globalId = await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"));

        using var scope = harness.Enter(store);
        ConcurrentBag<string> errors = [];
        await Task.WhenAll(Enumerable.Range(0, 9).Select(i => Task.Run(async () =>
        {
            try
            {
                switch (i % 3)
                {
                    case 0: await harness.ReorderAsync(globalId); break;
                    case 1: await harness.PutAsync(displayName: "Renamed " + i); break;
                    default: await harness.PutAsync(values, useGlobal: false); break;
                }
            }
            catch (ShouldAssertException) when (i % 3 == 0)
            {
                // A new order that arrives together with another new row is refused with a message.
            }
            catch (Exception ex)
            {
                errors.Add($"{i % 3}: {ex.GetType().Name} {ex.InnerException?.Message ?? ex.Message}");
            }
        })));

        errors.ShouldBeEmpty();
        var value = await harness.GetInstanceValueAsync(secretKey);
        value.ShouldBeOneOf($"UK-{secretKey}", $"GLOBAL-{secretKey}");
        (await harness.GetRowAsync())!.UsesGlobalConfiguration.ShouldBe(value!.StartsWith("GLOBAL", StringComparison.Ordinal));
    }

    /// <summary>
    /// Another request saves at the exact point between reading the row and writing it. SQLite allows one writer at a
    /// time, so there the value changes inside the same transaction.
    /// </summary>
    private static async Task SaveSettingsAsync(DbCommand running, StoreProviderHarness harness, Guid rowId, string? settingsJson)
    {
        var text = settingsJson == null ? null : harness.Protector.Protect(settingsJson);
        if (running.Connection is not Microsoft.Data.Sqlite.SqliteConnection connection)
        {
            await harness.ChangeRowAsync(rowId, r => r.SettingsJson = text);
            return;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = (Microsoft.Data.Sqlite.SqliteTransaction?)running.Transaction;
        command.CommandText = "UPDATE merchelloProviderConfigurations SET SettingsJson = $text WHERE lower(Id) = $id";
        command.Parameters.AddWithValue("$text", (object?)text ?? DBNull.Value);
        command.Parameters.AddWithValue("$id", rowId.ToString("D").ToLowerInvariant());
        (await command.ExecuteNonQueryAsync()).ShouldBe(1);
    }

    private sealed class SaveBeforeUpdate(Func<DbCommand, Task> save, int maxRuns = 1) : DbCommandInterceptor
    {
        public int Runs { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            await RunAsync(command);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await RunAsync(command);
            return result;
        }

        private async Task RunAsync(DbCommand command)
        {
            if (Runs < maxRuns &&
                command.CommandText.Contains("UPDATE ", StringComparison.Ordinal) &&
                command.CommandText.Contains("merchelloProviderConfigurations", StringComparison.Ordinal))
            {
                Runs++;
                await save(command);
            }
        }
    }
}
