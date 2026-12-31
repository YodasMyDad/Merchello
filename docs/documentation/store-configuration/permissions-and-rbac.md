---
description: Configure granular role-based access control (RBAC) for Merchello in Umbraco User Groups, including 22 capability permissions, store-currency refund caps, global resource authorization, M2M Admin API keys, rollout modes, and zero-breaking-change upgrades.
---

# Permissions & Roles (RBAC)

Merchello integrates directly with **Umbraco User Groups** (`Users → User Groups`) to provide native, granular role-based access control (RBAC) alongside Umbraco's standard `Merchello.Section` section access. Instead of granting all-or-nothing access to every user who opens the Merchello section, enterprise teams can separate catalog editors, order/fulfilment operators, refund-capped support agents, customer/GDPR officers, review moderators, analysts, and provider administrators.

## How It Works

Every Merchello backoffice endpoint and SignalR hub requires:

1. **Section access (`Merchello.Section`):** The caller must authenticate via either an Umbraco Backoffice session (with **Merchello** enabled under **Allowed Sections**) or a scoped **M2M Admin API Key** (`CommerceApiKeyAuthenticationDefaults.AuthenticationScheme`), which is registered alongside Umbraco Backoffice authentication across `MerchelloAuthorizationPolicies.SectionAccessMerchello` and every granular/composite Merchello policy.
2. **Granular capability permission (`Merchello.*`):** Each API action, backoffice tree node, workspace action, and Umbraco.AI tool verifies one or more native Umbraco User Group permission verbs stored in `umbracoUserGroup2Permission` (or the equivalent scopes granted to an M2M Admin API key).
3. **Optional refund cap (`MerchelloRefundCap`):** Refund endpoints (`POST /payments/{id}/refund` and `POST /payments/{id}/preview-refund`) additionally evaluate any per-group store-currency refund limit configured under Umbraco's native granular permissions UI.

Permissions are **additive (union)** across all Umbraco User Groups a user belongs to. If a user belongs to multiple groups, they receive the union of all granted `Merchello.*` verbs and the most permissive refund cap (any group with `Merchello.Payments.Refund` and **no cap** grants unlimited refunds; otherwise the highest numeric cap wins).

## Built-in Permission Verbs (20)

Configure permissions under **Users → User Groups → [Group] → Merchello permissions** (alongside the native **Refund Cap** granular permission right below it). All verbs follow Umbraco's `{Product}.{Domain}.{Action}` naming convention and are defined in [`MerchelloPermissions.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Authorization/MerchelloPermissions.cs):

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/users/workspace/user-group/edit/admin</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Umbraco User Group Granular Merchello Permissions and Refund Cap](../assets/screenshots/backoffice-rbac-permissions.png){ loading=lazy }

<figcaption><strong>Native Umbraco User Group Integration:</strong> Toggle any of the 22 granular <code>Merchello.*</code> capability verbs and configure a store-currency <strong>Refund Cap</strong> directly inside Umbraco's User Group editor.</figcaption>
</figure>

| Category | Permission Verb | Label | Capabilities |
| --- | --- | --- | --- |
| **Catalog** | `Merchello.Catalog.Read` | View Catalog | View products, variants, collections, product types, filters, and product feeds |
| **Catalog** | `Merchello.Catalog.Write` | Edit Catalog | Create and edit products, variants, collections, types, filters, feeds, and product CSV imports |
| **Catalog** | `Merchello.Catalog.Delete` | Delete Catalog Items | Permanently delete products, collections, types, filters, and feeds |
| **Orders & Fulfilment** | `Merchello.Orders.Read` | View Orders | View orders, invoices, payments, shipments, outstanding balances, and abandoned checkouts |
| **Orders & Fulfilment** | `Merchello.Orders.Write` | Edit Orders & Payments | Create manual orders, edit invoices, record/capture/void payments, manage payment links, resend recovery emails. Choosing products also needs `Merchello.Catalog.Read` |
| **Orders & Fulfilment** | `Merchello.Orders.Fulfil` | Fulfil Orders & Shipments | Create, update, release (`ExplicitRelease`), and delete shipments and 3PL fulfilment submissions |
| **Orders & Fulfilment** | `Merchello.Orders.Delete` | Cancel & Delete Orders | Cancel invoices and delete draft or test orders |
| **Refunds** | `Merchello.Payments.Refund` | Process Refunds | Preview and issue provider or manual refunds (subject to any configured `MerchelloRefundCap`) |
| **Discounts & Merchandising** | `Merchello.Discounts.Read` | View Discounts & Upsells | View promotional discounts, voucher codes, upsell rules, and gift cards with masked codes |
| **Discounts & Merchandising** | `Merchello.Discounts.Write` | Manage Discounts & Upsells | Create, edit, activate, and delete discounts and upsell rules |
| **Discounts & Merchandising** | `Merchello.GiftCards.Manage` | Manage Gift Cards | Issue, bulk generate, activate, suspend, cancel, reload, and adjust gift cards. Needs `Merchello.Discounts.Read` to open the page |
| **Discounts & Merchandising** | `Merchello.GiftCards.ViewCodes` | Reveal Gift Card Codes | Show the full code of a gift card. Each time is recorded in the [audit trail](audit-trail.md) |
| **Customers & Privacy** | `Merchello.Customers.Read` | View Customers | View customer profiles, saved addresses, segments, and GDPR privacy summaries, and [customer data on other pages](#customer-data-on-other-pages) |
| **Customers & Privacy** | `Merchello.Customers.Write` | Manage Customers & Merge | Create, edit, segment, merge customers, and send account activation invites |
| **Customers & Privacy** | `Merchello.Customers.Export` | Export Customer PII & DSAR | Download GDPR DSAR packages, customer PDF statements, customer CSV exports, order CSV exports (`OrdersExport`), and audit trail exports (`AuditExport`) |
| **Customers & Privacy** | `Merchello.Customers.Erase` | Delete & Anonymize Customers | Permanently delete zero-history customers, execute GDPR Right-to-Erasure PII anonymization, and revoke/delete vaulted saved payment methods (`DELETE /customers/{id}/payment-methods/{paymentMethodId}`) |
| **Reports & Analytics** | `Merchello.Reports.Read` | View Analytics & Reports | View sales analytics, revenue dashboards, and reporting breakdowns |
| **Settings & Providers** | `Merchello.Settings.Read` | View Store & Provider Settings | View store configuration, warehouses, shipping, tax, providers, emails, webhooks, audit trail, notifications, and health checks. [Customer data](#customer-data-on-other-pages) in the logs also needs `Merchello.Customers.Read` |
| **Settings & Providers** | `Merchello.Settings.Write` | Edit Store Settings | Edit store settings, warehouses, suppliers, shipping options, tax groups, emails, webhooks, and seed data |
| **Settings & Providers** | `Merchello.Providers.Manage` | Manage Providers & Credentials | Configure payment, shipping, tax, fulfilment, exchange rate, address lookup, and search providers, manage credentials, and invoke all provider `*/test/*` endpoints, webhook simulation, and `ucp-test/*` flow-tester routes |
| **Reviews** | `Merchello.Reviews.Read` | View Reviews | View customer product reviews, ratings, and review moderation queues |
| **Reviews** | `Merchello.Reviews.Write` | Moderate & Manage Reviews | Approve, reject, reply to, import, and delete product reviews |

!!! info "Composite cross-domain export policies (`OrdersExport` & `AuditExport`)"
    - **`OrdersExport` (`POST /umbraco/api/v1/orders/export`):** Requires **both** `Merchello.Orders.Read` **AND** `Merchello.Customers.Export` because order exports include customer billing names and addresses.
    - **`AuditExport` (`POST /umbraco/api/v1/audit/export`):** Requires **both** `Merchello.Settings.Read` **AND** `Merchello.Customers.Export` because compliance audit trail exports can contain customer emails and actor IP addresses.

### Customer data on other pages

Some pages open with another permission but hold customer data. Without `Merchello.Customers.Read` that part is hidden, for staff and for API keys, and a search does not look at it:

| Page | Permission to open it | Hidden without `Merchello.Customers.Read` |
| --- | --- | --- |
| E-mail deliveries | `Merchello.Settings.Read` | Recipients, reply address, subject and body |
| Webhook deliveries | `Merchello.Settings.Read` | The request and response bodies |
| Audit trail | `Merchello.Settings.Read` | E-mail addresses |
| Back-in-stock waiting list | `Merchello.Catalog.Read` | E-mail addresses |
| Gift cards | `Merchello.Discounts.Read` | Name, e-mail address and message of the recipient |
| Reviews | `Merchello.Reviews.Read` | E-mail address of the author |

Hidden values show as `[redacted]` or `[redacted-email]`. Pages about orders show their customer with `Merchello.Orders.Read`.

!!! info "Config Sync imports"
    A Config Sync import needs `Merchello.Settings.Write`. When it changes markets, it needs `Merchello.Catalog.Write` as well. See [Config Sync permissions](../extending/config-sync-and-devops.md#permissions), also for uSync and Umbraco Deploy.

## Global Resource & PCI Authorization (`GlobalResourceAuthorizationHelper`)

In multi-store installations, [`GlobalResourceAuthorizationHelper`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Authorization/GlobalResourceAuthorizationHelper.cs) enforces fail-closed authorization boundaries beyond single-verb policies:

- **Global cross-store mutations (`CanMutateGlobalResourceAsync`):** Modifying system-wide resources—including global provider settings/credentials (or crossing between global defaults and store overrides), global tax groups, system-wide search providers, and cross-store catalog/upgrade configuration—requires either an Umbraco **Administrator**, a single-store installation, a Backoffice user with access to **all active stores**, or an unrestricted **All-Stores** M2M Admin API key (`StoreId == null`). Store-pinned staff or store-pinned API keys are rejected with `403 Forbidden`.
- **Administrator-only PCI & platform operations (`IsAdministrator`):** Modifying **`Checkout.CustomScriptUrl`** (via Store Settings or Config Sync, because it injects executable JavaScript onto PCI checkout pages), running Upgrade Assistant actions, and unrestricted catalog bypasses strictly require an authenticated **human Umbraco Administrator** session and **reject all M2M Admin API keys** (even unrestricted keys).

## Store-Currency Refund Caps

Merchello registers a native Umbraco granular permission (`MerchelloRefundCap`, mapped via `MerchelloRefundCapPermissionMapper`) that lets administrators cap the maximum refund amount members of a User Group can issue:

- **Store-currency evaluation:** All refund caps are configured and enforced in your **store base currency**. For multi-currency invoices, Merchello converts the requested presentment-currency refund into store currency using the invoice's locked `PricingExchangeRate` before comparing against the cap.
- **Per-refund vs cumulative per-invoice:** Toggle **Enforce cumulatively per invoice** (`EnforcePerInvoiceCumulative`) to prevent splitting a large refund into multiple smaller refunds beneath the cap. When enabled, Merchello sums prior successful and pending non-voided refunds on the invoice (in store currency) plus the requested refund amount inside a per-invoice critical section so concurrent refund requests cannot bypass the limit. A refund that got no clear answer from the gateway, and that staff then marked as not made, keeps counting for the user who started it.
- **Refunds without a clear answer:** a user with a cap cannot mark a refund that they started themselves as not made. Another user with `Merchello.Payments.Refund` has to do that. See [Refunds without a clear answer](../payments/refunds.md#provider-refund-support-all-18-providers).
- **Multi-group precedence:** When a user belongs to multiple groups with `Merchello.Payments.Refund`, any group without a refund cap grants unlimited refunds; if all refund-granting groups define caps, the highest `MaxRefundAmount` applies (and cumulative enforcement applies only if every highest-cap group requires it).
- **UI & API enforcement:** `POST /umbraco/api/v1/payments/{id}/preview-refund` returns `userMaxRefundAmount`, `enforceRefundCapPerInvoice`, `requestedAmountInStoreCurrency`, `existingRefundedInStoreCurrency`, `isRefundLimitExceeded`, and `refundLimitExceededReason` so the refund modal warns operators immediately. `POST /umbraco/api/v1/payments/{id}/refund` re-evaluates the cap server-side via `IRefundAuthorizationService` before contacting any payment provider and returns `403 Forbidden` (`ProblemDetails`) if exceeded.

See [Refunds](../payments/refunds.md#backoffice-api-rbac-refund-caps) for API response fields and examples.

## Configuration & Rollout Modes (`Merchello:Authorization`)

Bound from `Merchello:Authorization` in `appsettings.json` to [`MerchelloAuthorizationOptions`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Authorization/Models/MerchelloAuthorizationOptions.cs):

```json
{
  "Merchello": {
    "Authorization": {
      "EnforcementMode": "Enforce",
      "AdministratorsBypassGranularPermissions": true
    }
  }
}
```

| Setting | Default | Description |
| --- | --- | --- |
| `EnforcementMode` | `"Enforce"` | Controls how granular capability policies and refund caps behave: **`Enforce`** denies unauthorized requests with `403 Forbidden`; **`AuditOnly`** logs warnings for missing permissions/caps while allowing requests (ideal for staged rollouts); **`LegacySectionOnly`** reverts to checking `Merchello.Section` only. |
| `AdministratorsBypassGranularPermissions` | `true` | When `true`, members of Umbraco's built-in **Administrators** (`admin`) group who have access to `Merchello.Section` implicitly receive all 22 Merchello permissions and an unlimited refund cap. Set to `false` if you want even Administrators explicitly governed by assigned verbs and caps. |

## Zero-Breaking-Change Upgrades & Privilege Guard

- **Automatic versioned one-time backfills (`EnsureMerchelloPermissionsHandler`):**
  - **`Merchello.GranularPermissionsSeeded.v1`:** On first startup after upgrading to granular RBAC, every existing User Group that already has `Merchello.Section` access and zero `Merchello.*` permissions receives all 22 `Merchello.*` verbs automatically so no existing editor, store manager, or API user loses access on upgrade. Subsequent manual revocations are permanently respected.
  - **`Merchello.GranularPermissionsSeeded.v2`:** For installations previously seeded under `v1`, runs a targeted one-time backfill granting `Merchello.Reviews.Read` and `Merchello.Reviews.Write` to existing `Merchello.Section` groups holding `Merchello.Catalog.Write` or `Merchello.Settings.Write`, without re-granting any verbs an administrator intentionally removed.
  - **`Merchello.GranularPermissionsSeeded.v3`:** Runs once and grants `Merchello.GiftCards.Manage` and `Merchello.GiftCards.ViewCodes` to every group that holds `Merchello.Discounts.Write`, because that permission included gift cards before. If saving a group fails, only that group is tried again at the next startup.
  - **`Merchello.ApiKeyGiftCardPermissionsSeeded.v1`:** Does the same, once, for [Admin API keys](../api/admin-api.md) that hold `Merchello.Discounts.Write`.
  - **`Merchello.McpGiftCardPermissionsSeeded.v1`:** Runs once and grants `Merchello.GiftCards.Manage` to every group that holds `Merchello.Orders.Write`, because that was enough to issue a gift card with an [AI assistant](../ai/mcp-server.md). It does this only when an active store has MCP and AI write proposals switched on at that moment. If you switch them on later, grant the permission yourself.
- **Privilege escalation guard (`MerchelloUserGroupPrivilegeGuardHandler`):** Subscribes to Umbraco's `UserGroupSavingNotification`, blocks non-Administrator users from granting any `Merchello.*` permission verb, raising/removing a `MerchelloRefundCap`, or disabling `EnforcePerInvoiceCumulative` (even at a lower per-refund amount) beyond what they themselves hold, and fails closed by cancelling the save if validation encounters an unexpected error.

## Extending with Custom Permissions

### Current User Permissions Endpoint

Fetch the authenticated backoffice user's effective permissions and refund cap:

```http
GET /umbraco/api/v1/permissions/current
```

Returns `CurrentUserPermissionsDto` (`isAdministrator`, `enforcementMode`, `permissions[]`, `hasUnlimitedRefundCap`, `maxRefundAmount`, `enforceRefundCapPerInvoice`, `storeCurrencyCode`, `storeCurrencySymbol`).

### Custom Merchello Actions & Backoffice UI Conditions

- **Server-side actions (`IMerchelloAction`):** Set `RequiredPermission` on [`ActionMetadata`](../advanced/actions-system.md) (for example, `MerchelloPermissions.Orders.Write`). `ActionsApiController` automatically filters `GET /umbraco/api/v1/actions` and blocks `POST /umbraco/api/v1/actions/execute` when the caller lacks the required verb.
- **Custom Umbraco manifests:** Gate backoffice workspace views, actions, or dashboards using the built-in `Merchello.Condition.Permission` Umbraco extension condition (`MerchelloPermissionConditionConfig` supports `match?: string`, `matchAny?: string[]`, or `matchAll?: string[]`):

```ts
conditions: [
  { alias: "Merchello.Condition.Permission", matchAny: ["Merchello.Orders.Write", "Merchello.Orders.Fulfil"] }
]
```
- **Umbraco.AI Copilot tools:** `Umbraco.Community.Merchello.AI` enforces granular read and guarded staging verbs per tool via `IMerchelloAIToolAuthorizer` (see [Umbraco.AI Integration](../ai/umbraco-ai.md)).
- **Umbraco Automate workflows:** `Umbraco.Community.Merchello.Automate` enforces `Merchello.Section`, granular `Merchello.*` verbs, `AllowFinancialMutations`, and native store-currency `MerchelloRefundCap` limits against every Workspace Service Account (see [Umbraco Automate Overview](../automation/index.md)).

## Related Guides

- [Admin API Overview](../api/admin-api.md)
- [Refunds](../payments/refunds.md)
- [GDPR, Privacy & Merging](../customers/gdpr-and-privacy.md)
- [Umbraco Automate Overview](../automation/index.md)
- [Umbraco.AI Integration](../ai/umbraco-ai.md)
- [Configuration Reference](../getting-started/configuration-reference.md)
- [Upgrading Guide](../getting-started/upgrading.md)
