using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Settings.Models;
using Merchello.Core.Tax.Models;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Tax.Services;

/// <summary>
/// Delivery and payment fees can have a tax group that no product has. Without the group they have no tax at all, and
/// nobody notices, so it cannot be deleted while it is used.
/// </summary>
[Collection("Integration Tests")]
public class TaxGroupInUseTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly StoreProviderHarness _harness;
    private readonly ITaxService _taxes;

    public TaxGroupInUseTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Tax, "manual", new ReversingProtector());
        _taxes = ActivatorUtilities.CreateInstance<TaxService>(_fixture.ServiceProvider, _harness.Protector);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GroupOfADeliveryOverride_StaysInEveryStore(bool isOfAnotherStore)
    {
        var groupId = await CreateGroupAsync();
        var store = await _harness.CreateStoreAsync("uk");
        using (isOfAnotherStore ? _harness.Enter(store) : null)
        {
            (await _taxes.CreateShippingTaxOverrideAsync(
                new CreateShippingTaxOverrideDto { CountryCode = "FR", ShippingTaxGroupId = groupId })).Success.ShouldBeTrue();
        }

        var message = await ShouldStayAsync(groupId);

        message.ShouldContain("delivery to FR");
        message.Contains(store.DisplayName).ShouldBe(isOfAnotherStore);
        await using var db = _fixture.CreateDbContext();
        (await db.ShippingTaxOverrides.AsNoTracking().SingleAsync()).ShippingTaxGroupId.ShouldBe(groupId);
    }

    /// <summary>The settings of a provider are encrypted text.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GroupOfDeliveryInTheManualProvider_Stays(bool isOfAnotherStore)
    {
        var groupId = await CreateGroupAsync();
        var store = await _harness.CreateStoreAsync("uk");
        await _harness.SeedRowAsync(
            isOfAnotherStore ? store.Id : null,
            new() { ["isShippingTaxable"] = "true", ["shippingTaxGroupId"] = groupId.ToString().ToUpperInvariant() });

        var message = await ShouldStayAsync(groupId);

        message.ShouldContain("manual tax provider");
        message.Contains(store.DisplayName).ShouldBe(isOfAnotherStore);
    }

    [Fact]
    public async Task ManualProviderWithUnreadableSettings_NothingIsDeleted()
    {
        var groupId = await CreateGroupAsync();
        var rowId = await _harness.SeedRowAsync(null, new() { ["isShippingTaxable"] = "true" });
        await _harness.ChangeRowAsync(rowId, row => row.SettingsJson = ReversingProtector.Unreadable);

        (await ShouldStayAsync(groupId)).ShouldContain("cannot be read");
    }

    [Fact]
    public async Task GroupOfAPaymentFee_Stays()
    {
        var groupId = await CreateGroupAsync();
        await using (var db = _fixture.CreateDbContext())
        {
            var provider = new PaymentProviderSetting { ProviderKey = "manual", DisplayName = "On account", IsEnabled = true };
            provider.SetMethodSettings(
            [
                new PaymentMethodSetting
                {
                    MethodAlias = "invoice",
                    DisplayNameOverride = "Pay by invoice",
                    FeeType = PaymentFeeType.FixedAmount,
                    FeeAmount = 2m,
                    FeeTaxGroupId = groupId
                }
            ]);
            db.ProviderConfigurations.Add(provider);
            await db.SaveChangesAsync();
        }

        (await ShouldStayAsync(groupId)).ShouldContain("payment fee of Pay by invoice");
    }

    /// <summary>A setting that names another group, or none, is no reason to keep this one.</summary>
    [Fact]
    public async Task GroupThatNothingUses_IsDeleted()
    {
        var groupId = await CreateGroupAsync();
        var other = await CreateGroupAsync("Reduced");
        await _harness.SeedRowAsync(null, new() { ["isShippingTaxable"] = "true", ["shippingTaxGroupId"] = other.ToString() });
        (await _taxes.CreateShippingTaxOverrideAsync(new CreateShippingTaxOverrideDto { CountryCode = "FR", ShippingTaxGroupId = other }))
            .Success.ShouldBeTrue();
        (await _taxes.CreateShippingTaxOverrideAsync(new CreateShippingTaxOverrideDto { CountryCode = "DE" })).Success.ShouldBeTrue();

        (await _taxes.DeleteTaxGroup(groupId)).Success.ShouldBeTrue();

        (await _taxes.GetTaxGroup(groupId)).ShouldBeNull();
    }

    private async Task<Guid> CreateGroupAsync(string name = "Delivery VAT") =>
        (await _taxes.CreateTaxGroup(name, 20m)).ResultObject.ShouldNotBeNull().Id;

    private async Task<string> ShouldStayAsync(Guid groupId)
    {
        var result = await _taxes.DeleteTaxGroup(groupId);

        result.Success.ShouldBeFalse();
        (await _taxes.GetTaxGroup(groupId)).ShouldNotBeNull();
        return result.Messages.ShouldHaveSingleItem().Message.ShouldNotBeNull();
    }

    private sealed class ReversingProtector : IProviderSettingsProtector
    {
        public const string Unreadable = "protected:?";

        public string Protect(string plaintext) => "protected:" + new string([.. plaintext.Reverse()]);

        public string Unprotect(string protectedPayload) => protectedPayload == Unreadable
            ? throw new System.Security.Cryptography.CryptographicException("The key is gone.")
            : new string([.. protectedPayload["protected:".Length..].Reverse()]);

        public bool IsProtected(string payload) => payload.StartsWith("protected:", StringComparison.Ordinal);
    }
}
