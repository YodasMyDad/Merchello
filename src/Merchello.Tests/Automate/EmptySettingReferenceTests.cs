using System.Reflection;
using System.Text.Json;
using Merchello.Automate.Actions.Base;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Tests.Automate.Engine;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Settings;
using Umbraco.Automate.Core.StepTypes;
using Umbraco.Automate.Core.Triggers;
using Xunit;

namespace Merchello.Tests.Automate;

/// <summary>
/// A setting can refer to a configuration value. When that value is empty, Umbraco Automate hands over an empty
/// setting, which must not be taken for "the merchant left this blank": blank can mean the whole amount or every store.
/// </summary>
public class EmptySettingReferenceTests
{
    private const string Key = "Umbraco:Automate:Variables:Empty";

    /// <summary>
    /// Text that may be empty: it leaves something out of a note, a label or an email, or the action refuses to go on
    /// without it. Add a setting here only when an empty value cannot reach more records or more money.
    /// </summary>
    private static readonly string[] SettingsThatMayBeEmpty =
    [
        "AdjustStockAction.Reason",
        "CancelSubscriptionAction.Reason",
        "CreateDraftOrderPaymentLinkAction.BaseUrl",
        "CreateDraftOrderPaymentLinkAction.LandingUrl",
        "CreateUniqueDiscountCodeAction.CodePrefix",
        "GetCustomerAction.CustomerId",
        "GetCustomerAction.Email",
        "GetCustomerAction.MemberKey",
        "GetSalesSummaryAction.EndDateUtc",
        "GetSalesSummaryAction.StartDateUtc",
        "IssueGiftCardAction.PersonalMessage",
        "IssueGiftCardAction.RecipientEmail",
        "IssueGiftCardAction.RecipientName",
        "ManageCustomerSegmentAction.Notes",
        "SetOrderCustomStatusAction.Reason",
        "UpdateCustomerFlagsAction.AppendNote",
        "UpdateOrderStatusAction.Reason",
        "UpdateShipmentStatusAction.Carrier",
        "UpdateShipmentStatusAction.TrackingNumber",
        "UpdateShipmentStatusAction.TrackingUrl",
        "VoidAuthorizationAction.Reason"
    ];

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task ReferenceToAnEmptyValue_StopsEveryActionWhereBlankHasAMeaning(string value)
    {
        await using var harness = CreateHarness();
        harness.Configuration[Key] = value;
        var accepted = new List<string>();

        foreach (var action in harness.Actions)
        {
            foreach (var setting in GetTextSettings(action.SettingsType!))
            {
                var stored = StoreSettings(action.SettingsType!, setting.Name, $"${Key}");
                try
                {
                    ((IStepType)action).ResolveSettings(stored);
                    accepted.Add($"{action.GetType().Name}.{setting.Name}");
                }
                catch (SettingsResolutionException ex)
                {
                    // Umbraco Automate itself stops at an empty setting that is required.
                    (ex.Message.Contains(Key) || ex.Message.Contains("is required")).ShouldBeTrue(ex.Message);
                }
            }
        }

        accepted.Order(StringComparer.Ordinal).ShouldBe(SettingsThatMayBeEmpty.Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// The same for a limit that holds a number, where blank means "no limit".
    /// </summary>
    [Fact]
    public async Task ReferenceToAnEmptyValue_IsRefusedForANumber()
    {
        await using var harness = CreateHarness();
        harness.Configuration[Key] = "";
        var infrastructure = new TriggerInfrastructure(harness.SettingsResolver);
        var triggers = ConcreteTypes(typeof(MerchelloNotificationTriggerBase<,,>)).Select(type => (IStepType)Activator.CreateInstance(type, infrastructure)!);
        var checkedSettings = 0;

        foreach (var step in harness.Actions.Cast<IStepType>().Concat(triggers))
        {
            foreach (var setting in step.SettingsType!.GetProperties().Where(p => Nullable.GetUnderlyingType(p.PropertyType) is not null))
            {
                var stored = StoreSettings(step.SettingsType, string.Empty, null);
                stored[JsonNamingPolicy.CamelCase.ConvertName(setting.Name)] = JsonSerializer.SerializeToElement($"${Key}");

                Should.Throw<SettingsResolutionException>(() => step.ResolveSettings(stored), $"{step.GetType().Name}.{setting.Name}");
                checkedSettings++;
            }
        }

        checkedSettings.ShouldBeGreaterThan(20);
    }

    [Fact]
    public async Task ReferenceToAValue_IsUsed_AndABlankSettingStaysBlank()
    {
        await using var harness = CreateHarness();
        harness.Configuration[Key] = "12.50";
        var action = harness.Actions.Single(a => a.GetType().Name == "ProcessRefundAction");

        ReadAmount($"${Key}").ShouldBe("12.50");
        ReadAmount(" ").ShouldBe(" ");
        ReadAmount(null).ShouldBeNull();

        string? ReadAmount(string? stored)
        {
            var settings = ((IStepType)action).ResolveSettings(StoreSettings(action.SettingsType!, "Amount", stored))!;
            return (string?)settings.GetType().GetProperty("Amount")!.GetValue(settings);
        }
    }

    /// <summary>
    /// A blank filter of a trigger means "every store". A filter that refers to an empty value matches no store.
    /// </summary>
    [Fact]
    public async Task ReferenceToAnEmptyValue_DoesNotOpenTheFilterOfATrigger()
    {
        await using var harness = CreateHarness();
        harness.Configuration[Key] = "";
        var infrastructure = new TriggerInfrastructure(harness.SettingsResolver);
        var checkedFilters = 0;

        foreach (var type in ConcreteTypes(typeof(MerchelloNotificationTriggerBase<,,>)))
        {
            var trigger = (ITrigger)Activator.CreateInstance(type, infrastructure)!;
            foreach (var setting in GetTextSettings(trigger.SettingsType!))
            {
                checkedFilters++;
                object? settings;
                try
                {
                    settings = ((IStepType)trigger).ResolveSettings(StoreSettings(trigger.SettingsType!, setting.Name, $"${Key}"));
                }
                catch (SettingsResolutionException)
                {
                    // A required setting: the trigger does not start.
                    continue;
                }

                setting.GetValue(settings).ShouldBe($"${Key}", $"{type.Name}.{setting.Name}");
            }
        }

        checkedFilters.ShouldBeGreaterThan(20);
    }

    private static AutomationEngineHarness CreateHarness()
    {
        var services = new ServiceCollection()
            .AddOptions<MerchelloAutomateOptions>().Services
            .AddSingleton(Mock.Of<IMerchelloAutomateAuthorizer>())
            .BuildServiceProvider();
        return new AutomationEngineHarness(infrastructure => ConcreteTypes(typeof(MerchelloActionBase<,>))
            .Select(type => (IAction)ActivatorUtilities.CreateInstance(services, type, infrastructure))
            .ToArray());
    }

    private static IEnumerable<Type> ConcreteTypes(Type genericBase) =>
        genericBase.Assembly.GetTypes().Where(type => !type.IsAbstract && HasBase(type, genericBase));

    private static bool HasBase(Type? type, Type genericBase) =>
        type is not null && ((type.IsGenericType && type.GetGenericTypeDefinition() == genericBase) || HasBase(type.BaseType, genericBase));

    /// <summary>
    /// The settings as the database holds them: every text setting is filled in, and one has the given value.
    /// </summary>
    private static Dictionary<string, object?> StoreSettings(Type settingsType, string name, string? value) =>
        GetTextSettings(settingsType).ToDictionary(
            setting => JsonNamingPolicy.CamelCase.ConvertName(setting.Name),
            object? (setting) => JsonSerializer.SerializeToElement(setting.Name == name ? value : "1"));

    private static IEnumerable<PropertyInfo> GetTextSettings(Type settingsType) =>
        settingsType.GetProperties().Where(p => p.PropertyType == typeof(string) && p.CanWrite);
}
