using System.Text.Json;
using Merchello.Automate.Actions.Catalog;
using Merchello.Automate.Actions.Customers;
using Merchello.Automate.Actions.Discounts;
using Merchello.Automate.Actions.Fulfilment;
using Merchello.Automate.Actions.Inventory;
using Merchello.Automate.Actions.Orders;
using Merchello.Automate.Actions.Payments;
using Merchello.Automate.Actions.Subscriptions;
using Merchello.Automate.Security;
using Merchello.Tests.Automate.Engine;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Execution;
using Xunit;

namespace Merchello.Tests.Automate;

/// <summary>
/// Six settings that hold a number became text after version 2.14.2, so that they accept a binding. Automations that
/// were saved earlier hold JSON numbers for them and must still load with the same values.
/// </summary>
public class StoredActionSettingsTests
{
    private const string Id = "6f1c2d0e-1f0a-4d53-9a43-1d1f7f0b8a11";

    public static TheoryData<string, string, string, string?> StoredSettings => new()
    {
        { nameof(ProcessRefundAction), "Amount", $$"""{ "paymentId": "{{Id}}", "amount": 12.50, "reason": "Damaged", "isManualRefund": true, "idempotencyKey": null }""", "12.50" },
        { nameof(ProcessRefundAction), "Amount", $$"""{ "paymentId": "{{Id}}", "amount": 25, "reason": "Damaged" }""", "25" },
        { nameof(ProcessRefundAction), "Amount", $$"""{ "paymentId": "{{Id}}", "amount": "25", "reason": "Damaged" }""", "25" },
        { nameof(ProcessRefundAction), "Amount", $$"""{ "paymentId": "{{Id}}", "amount": null, "reason": "Damaged" }""", null },
        { nameof(ProcessRefundAction), "Amount", $$"""{ "paymentId": "{{Id}}", "reason": "Damaged" }""", null },
        { nameof(CapturePaymentAction), "Amount", $$"""{ "paymentId": "{{Id}}", "amount": 99.95, "isManualCapture": false }""", "99.95" },
        { nameof(CapturePaymentAction), "Amount", $$"""{ "paymentId": "{{Id}}" }""", null },
        { nameof(CreateUniqueDiscountCodeAction), "Value", """{ "name": "Win back", "valueType": "Percentage", "value": 15, "expiresInHours": 48, "totalUsageLimit": 1 }""", "15" },
        { nameof(CreateUniqueDiscountCodeAction), "Value", """{ "name": "Win back" }""", "10" },
        { nameof(AdjustStockAction), "Quantity", $$"""{ "productId": "{{Id}}", "warehouseId": "{{Id}}", "mode": "AdjustDelta", "quantity": -5 }""", "-5" },
        { nameof(AdjustStockAction), "Quantity", $$"""{ "productId": "{{Id}}", "warehouseId": "{{Id}}", "mode": "SetAbsolute" }""", "0" },
        { nameof(UpdateSubscriptionQuantityAction), "Quantity", $$"""{ "subscriptionId": "{{Id}}", "quantity": 3, "suppressReTrigger": true }""", "3" },
        { nameof(UpdateSubscriptionQuantityAction), "Quantity", $$"""{ "subscriptionId": "{{Id}}" }""", "1" },
        { nameof(RegenerateDownloadLinksAction), "NewExpiryDays", $$"""{ "invoiceId": "{{Id}}", "newExpiryDays": 30 }""", "30" },
        { nameof(RegenerateDownloadLinksAction), "NewExpiryDays", $$"""{ "invoiceId": "{{Id}}" }""", null },
        { nameof(UpdateSubscriptionQuantityAction), "Quantity", $$"""{ "subscriptionId": "{{Id}}", "quantity": "${trigger.quantity}" }""", "${trigger.quantity}" },
    };

    [Theory]
    [MemberData(nameof(StoredSettings))]
    public async Task SettingsSavedByAnEarlierVersion_LoadWithTheSameValue(
        string actionName,
        string propertyName,
        string storedJson,
        string? expected)
    {
        await using var harness = CreateHarness();
        var action = harness.Actions.Single(a => a.GetType().Name == actionName);
        var stored = JsonSerializer.Deserialize<Dictionary<string, object?>>(storedJson)!;

        var settings = action.ResolveSettings(stored).ShouldNotBeNull();

        settings.GetType().GetProperty(propertyName)!.GetValue(settings).ShouldBe(expected);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData(""", "acceptHoldWarnings": true""", true)]
    public async Task OrderStatusSettings_AcceptWarningsOnlyWhenTheMerchantSaidSo(string storedSetting, bool expected)
    {
        await using var harness = CreateHarness();
        var stored = JsonSerializer.Deserialize<Dictionary<string, object?>>(
            $$"""{ "orderId": "{{Id}}", "newStatus": "Processing", "reason": null, "suppressReTrigger": true{{storedSetting}} }""")!;

        var settings = harness.Actions.OfType<UpdateOrderStatusAction>().Single().ResolveSettings(stored)
            .ShouldBeOfType<UpdateOrderStatusActionSettings>();

        settings.NewStatus.ShouldBe("Processing");
        settings.AcceptHoldWarnings.ShouldBe(expected);
    }

    [Theory]
    [InlineData("1,50")]
    [InlineData("1.234,50")]
    [InlineData("ten")]
    [InlineData("0")]
    [InlineData("-5")]
    public async Task RefundAmountThatIsNotAPositiveNumber_FailsTheStep(string amount)
    {
        var settings = new ProcessRefundActionSettings { PaymentId = Id, Amount = amount, Reason = "Damaged" };

        await ShouldFailValidationAsync(nameof(ProcessRefundAction), settings);
    }

    /// <summary>
    /// Version 2.14.2 could not read an empty text as a number, so such a step never moved money. It must not start to
    /// refund or capture everything after the upgrade.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task AmountStoredAsAnEmptyText_StillFailsTheStep(string stored)
    {
        await using var harness = CreateHarness();
        var settings = JsonSerializer.Deserialize<Dictionary<string, object?>>(
            $$"""{ "paymentId": "{{Id}}", "amount": "{{stored}}", "reason": "Damaged" }""")!;
        Should.Throw<Exception>(() => harness.SettingsResolver.ResolveModel<SettingsOfAnEarlierVersion>("refund", settings));

        foreach (var name in new[] { nameof(ProcessRefundAction), nameof(CapturePaymentAction) })
        {
            var action = harness.Actions.Single(a => a.GetType().Name == name);
            await ShouldFailValidationAsync(name, action.ResolveSettings(settings)!);
        }
    }

    [Theory]
    [InlineData("1,50")]
    [InlineData("0")]
    public async Task CaptureAmountThatIsNotAPositiveNumber_FailsTheStep(string amount) =>
        await ShouldFailValidationAsync(
            nameof(CapturePaymentAction),
            new CapturePaymentActionSettings { PaymentId = Id, Amount = amount });

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("101")]
    [InlineData("10%")]
    public async Task DiscountValueOutOfRange_FailsTheStep(string value) =>
        await ShouldFailValidationAsync(
            nameof(CreateUniqueDiscountCodeAction),
            new CreateUniqueDiscountCodeActionSettings { Name = "Win back", Value = value });

    [Theory]
    [InlineData("AdjustDelta", "")]
    [InlineData("AdjustDelta", "0")]
    [InlineData("AdjustDelta", "2.5")]
    [InlineData("AdjustDelta", "99999999999")]
    [InlineData("SetAbsolute", "-1")]
    public async Task StockQuantityThatCannotBeUsed_FailsTheStep(string mode, string quantity) =>
        await ShouldFailValidationAsync(
            nameof(AdjustStockAction),
            new AdjustStockActionSettings { ProductId = Id, WarehouseId = Id, Mode = mode, Quantity = quantity });

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("1.5")]
    [InlineData("10001")]
    public async Task SubscriptionQuantityOutOfRange_FailsTheStep(string quantity) =>
        await ShouldFailValidationAsync(
            nameof(UpdateSubscriptionQuantityAction),
            new UpdateSubscriptionQuantityActionSettings { SubscriptionId = Id, Quantity = quantity });

    [Theory]
    [InlineData("0")]
    [InlineData("1.5")]
    [InlineData("soon")]
    public async Task DownloadExpiryThatIsNotAWholeNumberOfDays_FailsTheStep(string days) =>
        await ShouldFailValidationAsync(
            nameof(RegenerateDownloadLinksAction),
            new RegenerateDownloadLinksActionSettings { InvoiceId = Id, NewExpiryDays = days });

    /// <summary>
    /// Each of these fields is a list with two entries, one of which is the default. Another value, for example from
    /// configuration, must not do what the default does.
    /// </summary>
    [Fact]
    public async Task ChoiceThatIsNotInTheList_FailsTheStep()
    {
        await ShouldFailValidationAsync(
            nameof(AdjustStockAction),
            new AdjustStockActionSettings { ProductId = Id, WarehouseId = Id, Mode = "Absolute", Quantity = "5" });
        await ShouldFailValidationAsync(
            nameof(CreateUniqueDiscountCodeAction),
            new CreateUniqueDiscountCodeActionSettings { Name = "Win back", ValueType = "Fixed", Value = "10" });
        await ShouldFailValidationAsync(
            nameof(SubmitOrderToFulfilmentAction),
            new SubmitOrderToFulfilmentActionSettings { OrderId = Id, Mode = "Again" });
        await ShouldFailValidationAsync(
            nameof(AddCustomerTagAction),
            new AddCustomerTagActionSettings { CustomerId = Id, Tag = "VIP", Mode = "Delete" });
        await ShouldFailValidationAsync(
            nameof(ManageCustomerSegmentAction),
            new ManageCustomerSegmentActionSettings { CustomerId = Id, SegmentId = Id, Mode = "Delete" });
    }

    private static async Task ShouldFailValidationAsync(string actionName, object settings)
    {
        await using var harness = CreateHarness();
        var action = harness.Actions.Single(a => a.GetType().Name == actionName);

        var result = await action.ExecuteAsync(
            new ActionContext
            {
                AutomationId = Guid.NewGuid(),
                RunId = Guid.NewGuid(),
                StepId = Guid.NewGuid(),
                ActionAlias = action.Alias,
                Settings = settings
            },
            CancellationToken.None);

        result.Status.ShouldBe(ActionResultStatus.Failed);
        result.ErrorCategory.ShouldBe(StepRunErrorCategory.Validation);
    }

    /// <summary>
    /// The type that the amount had in version 2.14.2.
    /// </summary>
    private sealed class SettingsOfAnEarlierVersion
    {
        public decimal? Amount { get; set; }
    }

    /// <summary>
    /// The scope factory is strict: a refused value must stop the step before any service is used.
    /// </summary>
    private static AutomationEngineHarness CreateHarness()
    {
        var scopeFactory = new Mock<IServiceScopeFactory>(MockBehavior.Strict).Object;
        var authorizer = Mock.Of<IMerchelloAutomateAuthorizer>();
        return new AutomationEngineHarness(infrastructure =>
        [
            new ProcessRefundAction(infrastructure, scopeFactory, authorizer),
            new CapturePaymentAction(infrastructure, scopeFactory, authorizer),
            new CreateUniqueDiscountCodeAction(infrastructure, scopeFactory),
            new AdjustStockAction(infrastructure, scopeFactory),
            new UpdateOrderStatusAction(infrastructure, scopeFactory),
            new SubmitOrderToFulfilmentAction(infrastructure, scopeFactory),
            new AddCustomerTagAction(infrastructure, scopeFactory),
            new ManageCustomerSegmentAction(infrastructure, scopeFactory),
            new UpdateSubscriptionQuantityAction(infrastructure, scopeFactory),
            new RegenerateDownloadLinksAction(infrastructure, scopeFactory)
        ]);
    }
}
