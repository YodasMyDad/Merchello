using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Settings.Models;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.MultiStore;

/// <summary>
/// Kustom once had a "pay now", "pay later" and "slice it" option beside its checkout. All opened the same page, so they
/// are gone. A store that offered only one of those must still offer Kustom, on the terms it had set there.
/// </summary>
[Collection("Integration Tests")]
public class RemovedPaymentMethodTests : IClassFixture<ServiceTestFixture>, IAsyncLifetime
{
    private const string Checkout = "kustom-checkout";

    private readonly StoreProviderHarness _harness;
    private Guid _globalId;

    public RemovedPaymentMethodTests(ServiceTestFixture fixture)
    {
        fixture.ResetDatabase();
        _harness = new StoreProviderHarness(fixture, StoreProviderHarness.Payment, "kustom");
    }

    public async Task InitializeAsync() => _globalId = await _harness.SeedRowAsync(null, await _harness.CreateValuesAsync("GLOBAL"));

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, false)]
    public async Task StoreThatOnlyShowedAnOldOption_StillOffersKustomOnItsTerms(bool isCheckoutOn, bool? isCheckoutShown)
    {
        await SaveAsync(
            Method(Checkout, isCheckoutOn, isCheckoutShown, name: "Not offered", fee: 9m),
            Method("slice-it", true, true, order: 7, name: "Later choice", fee: 3m),
            Method("pay-later", true, true, order: 4, name: "Pay in 30 days", fee: 2m),
            Method("pay-now", true, false, order: 1, name: "Hidden", fee: 1m));

        var offered = (await OfferedAsync()).ShouldNotBeNull();

        offered.DisplayName.ShouldBe("Pay in 30 days", "of the options that were shown, the first in the shop's own order counts");
        offered.FeeAmount.ShouldBe(2m);
        offered.SortOrder.ShouldBe(4);
        var shown = (await _harness.UsePaymentManagerAsync(m => m.GetMethodSettingsAsync(_globalId))).ShouldHaveSingleItem();
        shown.MethodAlias.ShouldBe(Checkout);
        shown.IsEnabled.ShouldBeTrue();
        shown.DisplayNameOverride.ShouldBe("Pay in 30 days");
        var registered = await _harness.UsePaymentManagerAsync(m => m.GetProviderAsync("kustom"));
        registered!.Setting!.MethodSettings.ShouldHaveSingleItem().FeeAmount.ShouldBe(2m, "the fee on the order comes from here");
    }

    [Fact]
    public async Task StoreThatOfferedKustomCheckout_KeepsOnlyThoseSettings()
    {
        await SaveAsync(
            Method(Checkout, true, null, order: 3, name: "Kustom", fee: null),
            Method("pay-later", true, true, order: 1, name: "Pay in 30 days", fee: 2m));

        var offered = (await OfferedAsync()).ShouldNotBeNull();

        offered.DisplayName.ShouldBe("Kustom");
        offered.FeeAmount.ShouldBeNull();
        offered.SortOrder.ShouldBe(3);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, null)] // The old options were hidden until a merchant showed them
    public async Task StoreThatOfferedNoKustomAtAll_StillOffersNone(bool isOldOn, bool? isOldShown)
    {
        await SaveAsync(Method(Checkout, false, null), Method("pay-later", isOldOn, isOldShown));

        (await OfferedAsync()).ShouldBeNull();
    }

    [Theory]
    [InlineData("switch")]
    [InlineData("form")]
    public async Task SwitchingKustomOffAfterTheUpgrade_IsForGood(string way)
    {
        await SaveAsync(Method(Checkout, false, null), Method("pay-later", true, true, fee: 2m));
        (await OfferedAsync()).ShouldNotBeNull();

        var isSaved = await _harness.UsePaymentManagerAsync(async m => way == "switch"
            ? (await m.SetMethodEnabledAsync(_globalId, Checkout, false)).Success
            : (await m.UpdateMethodSettingAsync(_globalId, Checkout, new UpdatePaymentMethodSettingDto { IsEnabled = false })).Success);

        isSaved.ShouldBeTrue();
        (await OfferedAsync()).ShouldBeNull("every call starts a new manager, as after a restart");

        // Saving the provider itself, which an import does too, brings nothing back
        await _harness.PutAsync(displayName: "Kustom again");
        await _harness.SwitchAsync(false);
        await _harness.SwitchAsync(true);
        (await OfferedAsync()).ShouldBeNull();
        (await _harness.GetRowAsync()).ShouldBeOfType<PaymentProviderSetting>().MethodSettingsJson!.ShouldNotContain("pay-later");
    }

    [Fact]
    public async Task ChangingOneSettingAfterTheUpgrade_KeepsTheOthersOfTheOldOption()
    {
        await SaveAsync(Method(Checkout, false, null), Method("pay-later", true, true, order: 4, fee: 2m));

        await _harness.UsePaymentManagerAsync(m => m.UpdateMethodSettingAsync(
            _globalId, Checkout, new UpdatePaymentMethodSettingDto { DisplayNameOverride = "Kustom" }));

        var offered = (await OfferedAsync()).ShouldNotBeNull();
        offered.DisplayName.ShouldBe("Kustom");
        offered.FeeAmount.ShouldBe(2m);
    }

    [Fact]
    public async Task SortingTheMethods_KeepsKustomOnOffer()
    {
        await SaveAsync(Method(Checkout, false, null), Method("pay-later", true, true, fee: 2m));

        await _harness.UsePaymentManagerAsync(m => m.UpdateMethodSortOrderAsync(_globalId, [Checkout]));

        (await OfferedAsync()).ShouldNotBeNull().FeeAmount.ShouldBe(2m);
    }

    [Fact]
    public async Task StoreWithItsOwnSettings_IsJudgedByThose()
    {
        MerchelloStore store = await _harness.CreateStoreAsync("uk");
        await SaveAsync(Method(Checkout, false, null), Method("pay-later", true, true, fee: 2m));
        var storeRowId = await _harness.SeedRowAsync(store.Id, await _harness.CreateValuesAsync("UK"));
        await SaveAsync(storeRowId, Method(Checkout, false, null), Method("pay-later", false, true, fee: 5m));

        using (_harness.Enter(store))
        {
            (await OfferedAsync()).ShouldBeNull();
        }

        (await OfferedAsync()).ShouldNotBeNull().FeeAmount.ShouldBe(2m);

        await SaveAsync(storeRowId, Method(Checkout, false, null), Method("slice-it", true, true, fee: 5m));
        using (_harness.Enter(store))
        {
            (await OfferedAsync()).ShouldNotBeNull().FeeAmount.ShouldBe(5m);
        }
    }

    private Task<PaymentMethodDto?> OfferedAsync() => _harness.UsePaymentManagerAsync(async m =>
        (await m.GetCheckoutPaymentMethodsAsync()).SingleOrDefault(o => o.ProviderAlias == "kustom" && o.MethodAlias == Checkout));

    private Task SaveAsync(params PaymentMethodSetting[] methods) => SaveAsync(_globalId, methods);

    private Task SaveAsync(Guid rowId, params PaymentMethodSetting[] methods) =>
        _harness.ChangeRowAsync(rowId, row => ((PaymentProviderSetting)row).SetMethodSettings([.. methods]));

    private static PaymentMethodSetting Method(string alias, bool isOn, bool? isShown, int order = 0, string? name = null, decimal? fee = null) => new()
    {
        Id = Guid.NewGuid(),
        MethodAlias = alias,
        IsEnabled = isOn,
        ShowInCheckout = isShown,
        SortOrder = order,
        DisplayNameOverride = name,
        FeeType = fee.HasValue ? PaymentFeeType.FixedAmount : PaymentFeeType.None,
        FeeAmount = fee
    };
}
