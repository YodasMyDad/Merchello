---
title: Recipes, Extending & Loop Prevention
description: Production workflow recipes, dual-layer loop prevention, invoking IMerchelloAction plugins, authoring custom Automate actions with singleton DI safety, ActionTestHarness testing, and Deploy-portable Backoffice pickers.
---

# Recipes, Extending & Loop Prevention

Combine Merchello's [45 triggers](triggers.md) and [32 actions](actions.md) with Umbraco Automate approvals, branching, delays, schedules, and custom C# actions—while preventing infinite automation loops and keeping workflows portable with Umbraco Deploy.

---

## Workflow Recipes

### 1. High-Value Order Fraud Review & Human Approval

Hold orders above a store-currency threshold, add an audit note, wait for manager approval in **Automation → Approvals**, then release to fulfilment or cancel and flag the customer:

```mermaid
flowchart LR
    T["Trigger: Order Created\n(MinTotalInStoreCurrency = 500)"] --> S1["Add Invoice Note\n'Held for high-value review'"]
    S1 --> S2["Update Order Status\n→ OnHold"]
    S2 --> S3["Request Approval\n'Approve order ${trigger.invoiceNumber}'"]
    S3 -->|Approved| A1["Update Order Status\n→ ReadyToFulfill"]
    A1 --> A2["Submit / Retry Fulfilment\n(Mode = Submit)"]
    S3 -->|Rejected| R1["Cancel Invoice\n'Rejected during fraud review'"]
    R1 --> R2["Update Customer Flags\n(IsFlagged = true)"]
```

- **Add Invoice Note:** `InvoiceId = ${trigger.invoiceId}`, `Text = Held for manual high-value review (${trigger.totalInStoreCurrency} ${trigger.storeCurrencyCode}).`
- **Update Order Status:** `OrderId = ${trigger.orderId}`, `NewStatus = OnHold` (`SuppressReTrigger = true`).
- **Approved:** `Update Order Status` → `ReadyToFulfill` (for pay-later orders, tick **Release Holds Despite Warnings**: an order that is not paid otherwise stays on hold), then `Submit / Retry Fulfilment` (`OrderId = ${trigger.orderId}`).
- **Rejected:** `Cancel Invoice` (`InvoiceId = ${trigger.invoiceId}`), then `Update Customer Flags` (`CustomerId = ${trigger.customerId}`, `IsFlagged = true`).

### 2. VIP Abandoned Checkout Win-Back with Single-Use Coupon

1. **Trigger:** `Checkout Abandoned` (`Stage = Reminder`, `MinBasketTotalInStoreCurrency = 100`).
2. **Get Customer** (`Email = ${trigger.customerEmail}`) → on `Found`, **Check Customer Segment** (`CustomerId = ${steps.getCustomer.customerId}`, pick **VIP** segment).
3. On `In Segment`: **Generate Single-Use Discount Code** (`Name = VIP Recovery ${trigger.abandonedCheckoutId}`, `CodePrefix = VIP-`, `ValueType = Percentage`, `Value = 15`, `ExpiresInHours = 48`, `CustomerId = ${steps.getCustomer.customerId}`, `TotalUsageLimit = 1`), then send email/CRM message with `${steps.generateCode.code}` and `${trigger.recoveryLink}`.

### 3. Overdue B2B Invoice Payment Link Follow-Up

1. **Trigger:** `Invoice Overdue` (`MinDaysOverdue = 7`, `ReminderNumber = 1`).
2. **Create Payment Link** (`InvoiceId = ${trigger.invoiceId}`; blank `ProviderAlias` auto-selects enabled provider).
3. **Add Invoice Note** (`Text = Automated 7-day overdue payment link generated: ${steps.createLink.paymentUrl}`), then notify customer/AR with `${trigger.invoiceNumber}`, `${trigger.balanceDue} ${trigger.currencyCode}`, and `${steps.createLink.paymentUrl}`.

### 4. Daily Executive Sales Digest + Low-Stock Reorder Alert

1. **Trigger:** `Schedule` (`0 8 * * *` — daily 08:00 UTC).
2. **Get Sales Summary** (`Period = Yesterday`) → **Get Low Stock Products** (optional Warehouse Picker) → **Rebuild Product Feed** (Product Feed Picker).
3. Post Slack/Teams/Email summary with `${steps.sales.grossSales} ${steps.sales.storeCurrencyCode}`, `${steps.sales.totalOrders}`, `${steps.sales.overdueInvoiceCount}`, and `${steps.lowStock.totalCount} low-stock SKU(s)`.

### 5. Automated Low-Value Courtesy Refund (Within Refund Cap)

Requires `Merchello:Automate:AllowFinancialMutations = true` and a Support workspace Service Account holding `Orders.Read`, `Payments.Refund`, and a **$25 cumulative per-invoice refund cap**. Trigger via `Manual` (`paymentId`, `amount`, `reason`) or `Shipment Status Changed` → **Process Refund** (`PaymentId = ${trigger.paymentId}`, `Amount = ${trigger.amount}`). Any single or split request exceeding `$25` on the same invoice is blocked automatically by `IRefundAuthorizationService`.

### 6. Zero-PII GDPR Erasure Propagation to External CRM / ESP

Trigger on `Customer Erased (GDPR)` → HTTP Request (`DELETE https://crm.example.com/api/contacts/by-external-id/${trigger.customerId}`) with `anonymizedAtUtc = ${trigger.anonymizedAtUtc}`. Run History stores only the anonymized GUID and counts—never email, name, or phone.

---

## Loop Prevention Architecture

When workflows both listen to and mutate the same entity (e.g., `Order Status Changed → Update Order Status` or `Stock Adjusted → Adjust Stock`), two complementary layers prevent infinite loops:

### Layer 1: Native Automate Origin Cycle Detection (`OnAutomationOriginated`)

Every Merchello trigger inherits `MerchelloTriggerSettingsBase` (**Advanced → When triggered by another automation**):

| Mode | Behavior |
| --- | --- |
| **`SkipOnCycle`** *(Default — "Skip if this would loop")* | Allows A → B chains while blocking any event whose `OriginAutomationChain` already contains the current automation (stops A → A and A → B → A). |
| **`SkipAlways`** | Never triggers when the mutation originated from *any* Automate run. |
| **`Run`** | Fires unconditionally (use explicit status/filter guards). |

`MerchelloAutomateNotificationBridgeHandler` stamps `IAutomationOriginAccessor.Current` (`RunId` + `AutomationChain`) onto every bridge notification automatically.

### Layer 2: Action-Level `SuppressReTrigger` & `MerchelloAutomateRecursionContext`

Mutating actions (`Update Order Status`, `Set Order Custom Status`, `Cancel Invoice`, `Update Shipment Status`, `Add / Remove Customer Tag`, `Update Customer Flags`, `Adjust / Set Warehouse Stock`, `Issue Gift Card`, `Pause Subscription`, `Resume Subscription`, `Update Subscription Quantity`, and `Cancel Subscription`) expose **Advanced → Suppress Re-Triggering** (default `true`), wrapping the domain call in `using (MerchelloAutomateRecursionContext.Suppress())` (`AsyncLocal<int>`). This skips Automate bridge re-publishing while Merchello's own timeline, email, and webhook handlers still execute normally. Uncheck `SuppressReTrigger` only when intentionally chaining downstream Automate workflows (relying on `SkipOnCycle`).

---

## Payments Inside a Loop

`Process Refund` and `Capture Payment` send an idempotency key, so that a retry never moves the money twice. If you leave `IdempotencyKey` blank, Merchello builds the key from the automation run, the step, and the round of the loop:

- Every round of a `For Each` or `While` loop, also a nested one, makes its own refund.
- Two loops that share one `Process Refund` step each make their own refunds.
- A `Process Refund` step inside a container that you also connect to its **Done** handle refunds inside and once more after it.
- Branches that meet at one `Process Refund` step make one refund, not one per branch. In a loop that is one per round. A connection from **Done** to the step where all branches meet adds nothing, because Umbraco Automate already continues there.
- A loop over an empty list whose branches meet at `Process Refund` still refunds once, because the step also follows the loop. Put a condition before the loop if you do not want that.
- A connection back to an earlier step refunds again each time the run comes to `Process Refund`. Laps that only wait for something do not count.
- A retry of the same round uses the same key and does not refund again. It finds the refund that was made, also when nothing is left to refund or the refund cap has no room for more.
- When the payment provider gives no clear answer, the step fails and is not retried, because a second request could move the money twice. Check the provider. For a refund, record the answer in the **Refund** window of the order.

A key that you enter is used as it is. A fixed text means *once in total*, also inside a loop. For one refund per item, put something in it that differs per item, for example `refund-${loop.item.invoiceId}`.

`Issue Gift Card`, `Adjust / Set Warehouse Stock`, and `Generate Single-Use Discount Code` also work once per run, step, and round. This includes setting the stock to the number it already has. If the site stops just after one of them has done its work, the retry finds that gift card, stock change, or code and uses it. The step log then says that an earlier attempt did the work. Emails and webhooks are not sent by the retry, so check that the recipient of a gift card got the email.

## Calling Existing `IMerchelloAction` Plugins

Reuse existing server-side [Merchello Actions](../advanced/actions-system.md) (e.g., `OrderServerSideAuditAction` in `Merchello.ActionExamples`) without rewriting them:

1. Add **`Merchello → Invoke Merchello Action`** (`merchello.invokeMerchelloAction`).
2. Select any discovered `ActionBehavior.ServerSide` action via the **Server-Side Action Picker** (`Merchello.PropertyEditorUi.ServerSideActionPicker`) or bind `${...}` to `ActionKey`.
3. Pass relevant entity GUIDs (`InvoiceId`, `OrderId`, `ProductRootId`, `ProductId`, `CustomerId`, `WarehouseId`, `SupplierId`). Merchello checks the action's `ActionMetadata.RequiredPermission` against the Service Account before calling `action.ExecuteAsync(context, ct)`.

## Writing & Testing Custom Automate Actions

1. Inherit `MerchelloActionBase<TSettings, TOutput>` (or `ActionBase<TSettings, TOutput>`).
2. Add `[Action("myStore.myAction", ..., RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]` and **`[MerchelloRequiredPermission(...)]`** so `MerchelloAutomateAuthorizationMiddleware` enforces RBAC automatically.
3. **CRITICAL — Singleton DI Rule:** Automate registers triggers and actions as **singletons**. Never inject scoped services (`IInvoiceService`, `IProductService`, `ICustomerService`, `MerchelloDbContext`) in the constructor — inject `IServiceScopeFactory` and resolve scoped services inside `using var scope = ServiceScopeFactory.CreateScope();` per call.

```csharp
[Action("myStore.tagPriorityOrder", "Tag Priority Order", Group = "My Store", Icon = "icon-flag",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Write)]
public sealed class TagPriorityOrderAction(ActionInfrastructure infrastructure, IServiceScopeFactory scopeFactory)
    : MerchelloActionBase<TagPriorityOrderSettings, TagPriorityOrderOutput>(infrastructure, scopeFactory)
{
    public override async Task<ActionResult> ExecuteAsync(ActionContext context, CancellationToken ct)
    {
        var settings = context.GetSettings<TagPriorityOrderSettings>();
        if (!TryParseRequiredGuid(settings.OrderId, nameof(settings.OrderId), out var orderId, out var err))
            return err!;

        using var scope = ServiceScopeFactory.CreateScope();
        var invoiceService = scope.ServiceProvider.GetRequiredService<IInvoiceService>();
        var order = await invoiceService.GetOrderWithDetailsAsync(orderId, ct);
        if (order is null) return FailValidation($"Order {orderId} was not found.");

        context.LogInfo($"Processed priority order {order.Id}.");
        return Success(new TagPriorityOrderOutput { OrderId = order.Id });
    }
}
```

**Unit testing with `ActionTestHarness` (`Umbraco.Automate.Testing`):**

```csharp
var routed = await ActionTestHarness.For<GetOrderAction>()
    .WithService(invoiceServiceMock.Object)
    .WithService(warehouseServiceMock.Object)
    .WithSettings(new GetOrderActionSettings { OrderId = orderId.ToString() })
    .ExecuteWithOutcomeAsync();

routed.BranchOutcome.ShouldBe(MerchelloAutomateConstants.Outcomes.Found);
routed.Result.Status.ShouldBe(ActionResultStatus.Success);
```

## Backoffice Pickers & Umbraco Deploy Portability

Merchello ships **21** passive `propertyEditorUi` pickers and **7** searchable sidebar modals in `src/Merchello/Client/src/automate/` (alongside core `Merchello.PropertyEditorUi.ProductPicker` and Umbraco CMS's `Umb.PropertyEditorUi.MemberPicker` / `Umb.PropertyEditorUi.DatePicker`). Every picker stores portable GUIDs, aliases, or ISO codes (never integer IDs), integrates with Automate's `${...}` dynamic binding toggle (`ua-bindable-editor`) with `BindingMustResolve = true` on optional fields, preserves unknown cross-environment values cleanly, and serializes via **`Umbraco.Deploy.Automate`**:

### Live Lookup Pickers (11)

| Property Editor UI Alias | Stores | Highlights |
| --- | --- | --- |
| `Merchello.PropertyEditorUi.StorePicker` | Store GUID | Optional multi-store filter/scope across all triggers & actions |
| `Merchello.PropertyEditorUi.WarehousePicker` | Warehouse GUID | Warehouses with code labels (`Name (CODE)`) |
| `Merchello.PropertyEditorUi.CustomerSegmentPicker` | Segment GUID | Supports `manualOnly: true` for membership mutation actions |
| `Merchello.PropertyEditorUi.ProductFeedPicker` | Product Feed GUID | Configured shopping/product feeds |
| `Merchello.PropertyEditorUi.ServerSideActionPicker` | `IMerchelloAction` Key | Discovered `ActionBehavior.ServerSide` actions |
| `Merchello.PropertyEditorUi.OrderCustomStatusPicker` | Custom Status Alias | Live custom order sub-statuses (maps legacy GUIDs cleanly) |
| `Merchello.PropertyEditorUi.PaymentProviderPicker` | Provider Alias | Configured payment providers (`paymentLinksOnly: true` supported) |
| `Merchello.PropertyEditorUi.FulfilmentProviderPicker` | Provider Key | Configured 3PL / fulfilment providers |
| `Merchello.PropertyEditorUi.ExchangeRateProviderPicker` | Provider Alias | Configured exchange rate providers |
| `Merchello.PropertyEditorUi.CurrencyPicker` | ISO 4217 Code | Store & market currencies (e.g. `USD`, `GBP`, `EUR`) |
| `Merchello.PropertyEditorUi.CustomerTagPicker` | Tag string | Select an existing customer tag or toggle to enter a new custom tag |

### Searchable Entity Picker Modals (11)

| Property Editor UI Alias | Modal / UX | Stores |
| --- | --- | --- |
| `Merchello.PropertyEditorUi.ProductPicker` | Existing Merchello Product Picker *(single-select variant)* | Product Variant GUID |
| `Merchello.PropertyEditorUi.ProductRootPicker` | Existing Merchello Product Picker *(`selectRoots: true`)* | Product Root GUID |
| `Merchello.PropertyEditorUi.CustomerPicker` | Existing Merchello Customer Picker *(auto-loads recent + search)* | Customer GUID |
| `Merchello.PropertyEditorUi.SupplierPicker` | Existing Merchello Supplier Picker *(single-select)* | Supplier GUID |
| `Merchello.PropertyEditorUi.DiscountPicker` | `Merchello.DiscountPicker.Modal` *(searchable table)* | Discount GUID |
| `Merchello.PropertyEditorUi.InvoicePicker` | `Merchello.InvoicePicker.Modal` *(searchable table)* | Invoice GUID |
| `Merchello.PropertyEditorUi.DraftOrderPicker` | `Merchello.DraftOrderPicker.Modal` *(searchable table)* | Draft Order GUID |
| `Merchello.PropertyEditorUi.SubscriptionPicker` | `Merchello.SubscriptionPicker.Modal` *(searchable table)* | Subscription GUID |
| `Merchello.PropertyEditorUi.OrderPicker` | `Merchello.OrderPicker.Modal` *(2-step Invoice → Fulfillment Orders drill-down)* | Fulfillment Order GUID |
| `Merchello.PropertyEditorUi.PaymentPicker` | `Merchello.PaymentPicker.Modal` *(2-step Invoice → Payments drill-down)* | Payment GUID |
| `Merchello.PropertyEditorUi.ShipmentPicker` | `Merchello.ShipmentPicker.Modal` *(2-step Invoice → Shipments drill-down)* | Shipment GUID |

## Related Guides

- [Automation Overview, Setup & Security](index.md) · [Triggers Reference](triggers.md) · [Actions Reference](actions.md)
- [Notification System & Handlers](../notifications/notification-system.md) · [Actions System](../advanced/actions-system.md)
