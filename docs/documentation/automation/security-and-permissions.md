---
title: Workspaces, Security & Permissions
description: How Umbraco.Community.Merchello.Automate enforces Umbraco Workspace Service Accounts, Merchello granular RBAC verbs, AllowFinancialMutations opt-in, store-currency refund caps, and GDPR zero-PII guarantees.
---

# Workspaces, Security & Permissions

Workflows in Umbraco Automate run in the background without an interactive human login. `Umbraco.Community.Merchello.Automate` enforces defense-in-depth at every step so automated runs can never escalate privileges, move money unintentionally, or leak sensitive data into run history.

## 1. Workspace Service Accounts & Least-Privilege Groups

Every Umbraco Automate **Workspace** is bound to an Umbraco **API User (Service Account)**. Merchello evaluates that Service Account's live Umbraco User Group memberships on **every** trigger dispatch and action execution:

1. **Trigger Dispatch (`MerchelloTriggerDispatchAuthorizer`):** Implements `ITriggerDispatchAuthorizer`. Before a Merchello event dispatches a run in a workspace, verifies the Workspace Service Account has access to `Merchello.Section` and the trigger's required read permission (for example, `Merchello.Orders.Read`, `Merchello.Catalog.Read`, or `Merchello.Customers.Read`).
2. **Action Execution (`MerchelloAutomateAuthorizationMiddleware`):** Implements `IActionMiddleware`. Before any `merchello.*` action runs, inspects its `[MerchelloRequiredPermission]` attribute and verifies:
   - `Merchello.Section` access via `IMerchelloPermissionEvaluator.HasSectionAccess(serviceAccount)`.
   - Every required granular `Merchello.*` capability verb via `IMerchelloPermissionEvaluator.HasPermission(serviceAccount, verb)`.
   - When missing, the step fails immediately with `StepRunErrorCategory.Authentication` and logs the exact missing permission verb(s)—for example:
     `Workspace Service Account 'automate-readonly-bot@example.com' lacks required Merchello permission(s): Merchello.Discounts.Write.`

### Recommended Workspace Isolation Pattern

Create separate Workspaces with dedicated least-privilege API Users for different operational domains:

| Workspace | Service Account Group Permissions | Example Workflows |
| --- | --- | --- |
| **Store Operations** | `Orders.Read`, `Orders.Write`, `Orders.Fulfil`, `Customers.Read`, `Customers.Write` | Order review holds, VIP tagging, fulfilment retries, shipment alerts |
| **Marketing & Growth** | `Orders.Read`, `Customers.Read`, `Customers.Write`, `Discounts.Read`, `Discounts.Write` | Abandoned checkout win-back coupons, segment promotion |
| **Inventory & Catalog** | `Catalog.Read`, `Catalog.Write`, `Reports.Read` | Low-stock reorder alerts, stock sync adjustments, product feed rebuilds |
| **Finance & Refunds** | `Orders.Read`, `Payments.Refund` + **Refund Cap** (e.g., `$50` cumulative per invoice) | Automated courtesy refunds up to cap *(requires `AllowFinancialMutations = true`)* |

## 2. Opt-In Financial Mutation Safety Switch

Three actions move money through payment gateways or record financial ledger adjustments:

- **`merchello.capturePayment`** (`Merchello.Orders.Write`)
- **`merchello.voidAuthorization`** (`Merchello.Orders.Write`)
- **`merchello.processRefund`** (`Merchello.Payments.Refund`)

All three declare `RequiresFinancialMutation = true` and are **blocked by default** until a host administrator explicitly enables them in `appsettings.json`:

```json
{
  "Merchello": {
    "Automate": {
      "AllowFinancialMutations": true
    }
  }
}
```

When `AllowFinancialMutations` is `false`, any attempt to run one of these actions fails before touching `IPaymentService` with `StepRunErrorCategory.Authentication` and clear guidance pointing to `Merchello:Automate:AllowFinancialMutations`.

## 3. Store-Currency Refund Caps & Anti-Split Enforcement

Even when `AllowFinancialMutations = true` and the Workspace Service Account holds `Merchello.Payments.Refund`, **`Process Refund`** additionally calls `IMerchelloAutomateAuthorizer.AuthorizeRefundAsync(...)` which delegates to Merchello's single-source-of-truth **`IRefundAuthorizationService`**:

- Evaluates the Service Account's native Umbraco **`MerchelloRefundCap`** granular permission in **canonical store currency** (using the invoice's locked `PricingExchangeRate` for multi-currency orders).
- Supports **per-invoice cumulative anti-split enforcement** (`Enforce limit cumulatively per invoice`), blocking workflows that attempt to split a large refund into multiple smaller steps.
- If the requested amount exceeds the cap, the step fails cleanly with `StepRunErrorCategory.Authentication` (for example: `Requested refund of $40.00 (USD) exceeds your refund limit of $25.00 (USD).`) and writes nothing to the database.
- Every refund/capture action also attaches a deterministic default idempotency key (`automate-refund-{runId}-{stepId}` / `automate-capture-{runId}-{stepId}`) unless overridden, preventing duplicate charges on step retries.

## 4. Dynamic `IMerchelloAction` Authorization

The **`Invoke Merchello Action`** step (`merchello.invokeMerchelloAction`):

- Only permits `ActionBehavior.ServerSide` actions (Sidebar UI and Download actions are rejected with a validation error).
- Enforces the target action's own `ActionMetadata.RequiredPermission` (or category default fallback) against the Workspace Service Account before calling `action.ExecuteAsync(...)`.

## 5. GDPR Zero-PII & Zero-Secret Run History Guarantees

Because Umbraco Automate persists trigger outputs and action outputs in Run History logs, Merchello enforces strict privacy and secret hygiene at the bridge boundary:

- **`Customer Erased (GDPR)` (`merchello.customerErased`):** Emits **strictly zero PII**—only `customerId`, `anonymizedAtUtc`, `anonymizedBy`, `linkedMemberDeleted`, and `invoicesPreservedAndScrubbed`. Original email, name, phone, address, and tags are never attached.
- **Anonymized Customer Suppression:** `MerchelloAutomateNotificationBridgeHandler` silently skips `CustomerSavedNotification` whenever `customer.IsAnonymized == true`, so GDPR erasure's internal anonymization save never fires `Customer Updated`.
- **No Password Reset Triggers:** `CustomerPasswordResetRequestedNotification` is intentionally excluded from Automate triggers so password reset tokens can never enter run logs.
- **No Signed Digital Download Tokens:** `Digital Product Delivered` and `Regenerate Download Links` emit safe file metadata (`linkCount`, `fileNames`, `earliestExpiryUtc`) and intentionally exclude raw HMAC-signed `DownloadLink.Token` / `DownloadUrl` strings.
- **No Payment Gateway Secrets:** Provider API keys and webhook secrets are never included in any trigger or action payload.

## Related Guides

- [Permissions & Roles (RBAC)](../store-configuration/permissions-and-rbac.md)
- [Refunds & Refund Caps](../payments/refunds.md)
- [GDPR, Privacy & Merging](../customers/gdpr-and-privacy.md)
