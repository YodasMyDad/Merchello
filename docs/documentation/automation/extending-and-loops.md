---
title: Loop Prevention & Custom Extensions
description: How Merchello prevents infinite automation loops, bridges custom IMerchelloAction plugins, supports custom Automate triggers/actions, and maintains Umbraco Deploy portability.
---

# Loop Prevention & Custom Extensions

## Loop Prevention Architecture

When workflows both **listen to** and **mutate** the same domain entity (for example, `Order Status Changed → Update Order Status`, or `Stock Adjusted → Adjust Stock`), Merchello provides **two complementary layers** of loop protection:

### Layer 1: Native Automate Origin Cycle Detection (`OnAutomationOriginated`)

Every Merchello trigger inherits `MerchelloTriggerSettingsBase`, which exposes **Advanced → When triggered by another automation**:

| Mode | Behavior |
| --- | --- |
| **`Skip if this would loop` (`SkipOnCycle`)** *(Default)* | Allows automation A to trigger automation B, while blocking any event whose `OriginAutomationChain` already contains the current automation (preventing A → A and A → B → A cycles). |
| **`Skip entirely` (`SkipAlways`)** | Never triggers when the originating mutation came from *any* Automate run. |
| **`Always run` (`Run`)** | Fires unconditionally (use with explicit status/filter guards). |

`MerchelloAutomateNotificationBridgeHandler` stamps `IAutomationOriginAccessor.Current` (`RunId` and `AutomationChain`) onto every bridge notification automatically so Automate's cycle detector works transparently across Merchello's domain notification bus.

### Layer 2: Action-Level `SuppressReTrigger` & `MerchelloAutomateRecursionContext`

All mutating Merchello actions that commonly pair with same-entity triggers (`Update Order Status`, `Cancel Invoice`, `Update Shipment Status`, `Add / Remove Customer Tag`, `Update Customer Flags`, `Adjust / Set Warehouse Stock`) also include an **Advanced → Suppress Re-Triggering** toggle (default `true`).

When enabled, the action wraps its Merchello service call in `using (MerchelloAutomateRecursionContext.Suppress())` (an `AsyncLocal<int>` scope), silently suppressing Automate bridge publishing for that mutation while still allowing Merchello's own timeline, email, and webhook handlers to run normally.

- Keep `SuppressReTrigger = true` to avoid noisy self-triggering.
- Uncheck `SuppressReTrigger` when you intentionally want downstream Automate workflows to react (relying on `SkipOnCycle` to prevent infinite loops).

## Calling Existing `IMerchelloAction` Plugins from Automate

If you already built server-side commerce extensions using Merchello's [Actions System](../advanced/actions-system.md) (such as `SendToErpAction` in `Merchello.ActionExamples`), you do not need to rewrite them as Umbraco Automate actions:

1. Add the **`Merchello → Invoke Merchello Action`** step to your workflow.
2. Pick any discovered `ActionBehavior.ServerSide` action using the built-in **Server-Side Action Picker** (`Merchello.PropertyEditorUi.ServerSideActionPicker`), or bind `${...}` to `ActionKey`.
3. Pass the relevant entity ID(s) (`InvoiceId`, `OrderId`, `ProductRootId`, `ProductId`, `CustomerId`, `WarehouseId`, `SupplierId`).
4. Merchello verifies the Workspace Service Account holds the target action's `ActionMetadata.RequiredPermission` before calling `action.ExecuteAsync(context, ct)`.

## Writing Custom Umbraco Automate Actions Against Merchello

To author your own Umbraco Automate action inside your host site or plugin package:

1. Inherit from `MerchelloActionBase<TSettings, TOutput>` (or `ActionBase<TSettings, TOutput>`).
2. Decorate your action with `[Action("myStore.myAction", ...)]` (`RequiredSections = [Merchello.Core.Constants.Sections.Merchello]`) and **`[MerchelloRequiredPermission(MerchelloPermissions.Orders.Write)]`** so `MerchelloAutomateAuthorizationMiddleware` enforces RBAC automatically.
3. **CRITICAL — Singleton DI Rule:** Umbraco Automate registers triggers and actions as **singletons**. Never inject scoped Merchello services (`IInvoiceService`, `IProductService`, `ICustomerService`, `MerchelloDbContext`) directly in the constructor—inject `IServiceScopeFactory` and resolve scoped services inside `using var scope = ServiceScopeFactory.CreateScope();` per call.

```csharp
using Merchello.Automate.Actions.Base;
using Merchello.Automate.Security;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Actions;

[Action(
    "myStore.tagPriorityOrder",
    "Tag Priority Order",
    Group = "My Store",
    Icon = "icon-flag",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Write)]
public sealed class TagPriorityOrderAction(
    ActionInfrastructure infrastructure,
    IServiceScopeFactory serviceScopeFactory)
    : MerchelloActionBase<TagPriorityOrderSettings, TagPriorityOrderOutput>(infrastructure, serviceScopeFactory)
{
    public override async Task<ActionResult> ExecuteAsync(
        ActionContext context,
        CancellationToken cancellationToken)
    {
        var settings = context.GetSettings<TagPriorityOrderSettings>();
        if (!TryParseRequiredGuid(settings.OrderId, nameof(settings.OrderId), out var orderId, out var err))
        {
            return err!;
        }

        using var scope = ServiceScopeFactory.CreateScope();
        var invoiceService = scope.ServiceProvider.GetRequiredService<IInvoiceService>();
        var order = await invoiceService.GetOrderWithDetailsAsync(orderId, cancellationToken);
        if (order is null)
        {
            return FailValidation($"Order {orderId} was not found.");
        }

        context.LogInfo($"Processed priority order {order.Id}.");
        return Success(new TagPriorityOrderOutput { OrderId = order.Id });
    }
}
```

## Unit Testing Custom Actions with `ActionTestHarness`

Use `Umbraco.Automate.Testing`'s `ActionTestHarness` (passing mocked services directly via `.WithService(...)`—`ActionTestHarness` supplies its own `IServiceScopeFactory`):

```csharp
var routed = await ActionTestHarness.For<GetOrderAction>()
    .WithService(invoiceServiceMock.Object)
    .WithService(warehouseServiceMock.Object)
    .WithSettings(new GetOrderActionSettings { OrderId = orderId.ToString() })
    .ExecuteWithOutcomeAsync();

routed.BranchOutcome.ShouldBe(MerchelloAutomateConstants.Outcomes.Found);
routed.Result.Status.ShouldBe(ActionResultStatus.Success);
```

## Custom Backoffice Pickers & Umbraco Deploy Portability

All four Backoffice pickers shipped in `Umbraco.Community.Merchello` (`src/Merchello/Client/src/automate/`) store **portable GUIDs or action keys**—never environment-specific integer IDs:

| Property Editor UI Alias | Stores | Used On |
| --- | --- | --- |
| `Merchello.PropertyEditorUi.WarehousePicker` | Warehouse GUID | `OrderCreated`, `OrderStatusChanged`, `LowStock`, `StockAdjusted`, `FulfilmentSubmitted`, `GetProductStock`, `GetLowStockProducts`, `AdjustStock` |
| `Merchello.PropertyEditorUi.CustomerSegmentPicker` | Segment GUID | `CheckCustomerSegment` (all segments), `ManageCustomerSegment` (`manualOnly: true`) |
| `Merchello.PropertyEditorUi.ProductFeedPicker` | Product Feed GUID | `RebuildProductFeed` |
| `Merchello.PropertyEditorUi.ServerSideActionPicker` | `IMerchelloAction` Key | `InvokeMerchelloAction` |

Every picker also preserves `${...}` dynamic binding expressions and unknown/cross-environment GUIDs without silently clearing saved values, making automations cleanly portable via **`Umbraco.Deploy.Automate`**.

## Related Guides

- [Notification System](../notifications/notification-system.md)
- [Actions System](../advanced/actions-system.md)
- [Workspaces, Security & Permissions](security-and-permissions.md)
