using System.Text.Json;
using Merchello.AI.Tools;
using Microsoft.Extensions.AI;
using Shouldly;
using Xunit;

namespace Merchello.Tests.AI;

/// <summary>
/// The argument records are public, so code compiled against 2.14.2 must keep working. A value that the assistant left out
/// must still not reach the proposal as a change.
/// </summary>
public class StagingToolArgumentsTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Theory]
    [InlineData(
        typeof(StageStoreSetupArgs),
        "String StoreName, String StoreCurrencyCode, String DefaultShippingCountry, String StoreMode = simple, String StoreEmail = , " +
        "Boolean DisplayPricesIncTax = False, Boolean ConfigureTax = True, String TaxGroupName = Standard Tax, Decimal TaxRate = 0, " +
        "Boolean IsShippingTaxable = False, String WarehouseName = , String ShippingRegionMode = domestic, Boolean InstallSampleData = False, String StoreKey = ")]
    [InlineData(
        typeof(StageProviderHandoffArgs),
        "String Category, String Alias, String DisplayName = , Nullable`1 IsTestMode = True, Boolean EnableAfterSave = True, Dictionary`2 Configuration = , String StoreKey = ")]
    public void TheMembersOfTheReleasedVersion_AreStillThere(Type type, string released)
    {
        var constructor = type.GetConstructors().ShouldHaveSingleItem();
        var parameters = constructor.GetParameters();

        string.Join(", ", parameters.Select(p => $"{p.ParameterType.Name} {p.Name}{(p.HasDefaultValue ? $" = {p.DefaultValue}" : "")}")).ShouldBe(released);
        type.GetMethod("Deconstruct")!.GetParameters().Select(p => p.ParameterType.GetElementType()).ShouldBe(parameters.Select(p => p.ParameterType));
        foreach (var parameter in parameters)
        {
            var property = type.GetProperty(parameter.Name!).ShouldNotBeNull();
            property.PropertyType.ShouldBe(parameter.ParameterType);
            property.SetMethod.ShouldNotBeNull();
        }
    }

    [Fact]
    public void ReleasedDefaults_CanStillBeRead()
    {
        var setup = new StageStoreSetupArgs("Shop", "GBP", "GB");
        (setup.StoreMode, setup.DisplayPricesIncTax, setup.ConfigureTax, setup.TaxGroupName, setup.TaxRate, setup.ShippingRegionMode)
            .ShouldBe(("simple", false, true, "Standard Tax", 0m, "domestic"));

        var handoff = new StageProviderHandoffArgs("payment", "stripe");
        (handoff.IsTestMode, handoff.EnableAfterSave).ShouldBe((true, true));
    }

    [Theory]
    [InlineData("""{"storeName":"Shop","storeCurrencyCode":"GBP","defaultShippingCountry":"GB"}""")]
    [InlineData("""{"storeName":"Shop","storeCurrencyCode":"GBP","defaultShippingCountry":"GB","storeMode":"simple","displayPricesIncTax":false,"configureTax":true,"taxGroupName":"Standard Tax","taxRate":0,"isShippingTaxable":false,"shippingRegionMode":"domestic","installSampleData":false}""")]
    [InlineData("""{"storeName":"Shop","storeCurrencyCode":"GBP","defaultShippingCountry":"GB","storeMode":"advanced","displayPricesIncTax":true,"configureTax":false,"taxGroupName":"VAT","taxRate":20,"isShippingTaxable":true,"shippingRegionMode":"worldwide","installSampleData":true,"storeEmail":"a@example.test","warehouseName":"Main"}""")]
    public void StoreSetup_PassesOnExactlyWhatTheAssistantSent(string sent) =>
        ShouldBeSame(MerchelloAIStagingHelper.ToArguments(JsonSerializer.Deserialize<StageStoreSetupArgs>(sent, Web)!.GetGivenValues()), sent);

    [Theory]
    [InlineData("""{"category":"payment","alias":"stripe"}""")]
    [InlineData("""{"category":"payment","alias":"stripe","isTestMode":true,"enableAfterSave":true}""")]
    [InlineData("""{"category":"payment","alias":"stripe","displayName":"Cards","isTestMode":false,"enableAfterSave":false,"configuration":{"region":"eu"}}""")]
    public void ProviderHandoff_PassesOnExactlyWhatTheAssistantSent(string sent) =>
        ShouldBeSame(MerchelloAIStagingHelper.ToArguments(JsonSerializer.Deserialize<StageProviderHandoffArgs>(sent, Web)!.GetGivenValues()), sent);

    [Fact]
    public void CodeThatUsesTheConstructor_PassesOnValuesThatAreNotTheDefault_AndInitializersAlways()
    {
        ShouldBeSame(
            MerchelloAIStagingHelper.ToArguments(new StageStoreSetupArgs("Shop", "GBP", "GB", "advanced", TaxRate: 20m) { DisplayPricesIncTax = false }.GetGivenValues()),
            """{"storeName":"Shop","storeCurrencyCode":"GBP","defaultShippingCountry":"GB","storeMode":"advanced","displayPricesIncTax":false,"taxRate":20}""");
        ShouldBeSame(
            MerchelloAIStagingHelper.ToArguments(new StageProviderHandoffArgs("payment", "stripe", IsTestMode: false) { EnableAfterSave = true }.GetGivenValues()),
            """{"category":"payment","alias":"stripe","isTestMode":false,"enableAfterSave":true}""");
    }

    [Theory]
    [InlineData(typeof(StageStoreSetupArgs), "storeName,storeCurrencyCode,defaultShippingCountry", "storeMode")]
    [InlineData(typeof(StageProviderHandoffArgs), "category,alias", "isTestMode")]
    public void TheAssistantIsTold_WhatIsRequired_AndToLeaveOutTheRest(Type type, string required, string optional)
    {
        var schema = AIJsonUtilities.CreateJsonSchema(type, serializerOptions: Web);

        schema.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ShouldBe(required.Split(','), ignoreOrder: true);
        var property = schema.GetProperty("properties").GetProperty(optional);
        property.GetProperty("description").GetString()!.ShouldContain("Leave out to keep");
        property.TryGetProperty("default", out _).ShouldBeFalse("a default would invite the assistant to send it");
    }

    private static void ShouldBeSame(JsonElement actual, string expected) =>
        JsonElement.DeepEquals(actual, JsonDocument.Parse(expected).RootElement).ShouldBeTrue($"{actual.GetRawText()} instead of {expected}");
}
