---
description: Track domain-wide commerce mutations across orders, payments, catalog, customers, webhooks, settings, and M2M API keys with Merchello's immutable multi-store Compliance Audit Trail and CSV/JSON/PDF exports.
---

# Compliance Audit Trail

Merchello includes an append-only, multi-store **Compliance Audit Trail** (`merchelloAuditTrailEntries`) that records commerce operations automatically across Backoffice staff sessions, **Scoped M2M Admin API Keys**, webhooks, storefront events, and scheduled jobs.

Open **Merchello → Configuration → Developer → Audit Trail** (requires `Merchello.Settings.Read`; exports additionally require `Merchello.Customers.Export`) to filter events by entity type, action, source, UTC date range, search query, or correlation ID, inspect field-level diffs and related entity history, and export audit reports as **CSV**, **JSON**, or **PDF**.

<figure class="merch-shot" markdown>
  <div class="merch-shot__chrome"><span class="merch-shot__dots"><span></span><span></span><span></span></span><span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-audit-trail</span><span class="merch-shot__zoom-hint">Click to zoom</span></div>

  ![Backoffice Compliance Audit Trail Workspace](../assets/screenshots/backoffice-audit-trail.png)

  <figcaption><strong>Compliance Audit Trail</strong> — Immutable multi-store activity log with entity/action/source filters, diff inspection, and one-click CSV, JSON, and PDF exports.</figcaption>
</figure>

---

## What Is Logged

`AuditTrailHandler` (`[NotificationHandlerPriority(2000)]`) listens to **51** domain notifications and runs alongside timeline handlers (before email `2100` and webhooks `2200`). It is strictly fault-isolated so an audit failure never disrupts a live checkout, refund, or save operation.

| Domain | Recorded Events |
| --- | --- |
| **Orders & Invoices** | Order created, status changed, custom status changed; invoice saved, cancelled, deleted |
| **Payments & Disputes** | Payment recorded/authorized, captured, voided, refunded, failed, dispute opened, dispute resolved |
| **Returns (RMA)** | Return requested, approved, rejected, received, refunded/settled, status changed |
| **Shipments & Inventory** | Shipment created, updated, status changed (`Shipped`, `Delivered`, `PickedUp`, `Cancelled`); stock adjusted, reserved, allocated, released |
| **Catalog & Pricing** | Product created, saved, deleted |
| **Customers & Privacy** | Customer created, saved, deleted, marketing consent lifecycle, migrated account activation, customer merge, GDPR DSAR export & Right-to-Erasure anonymization |
| **Discounts & Gift Cards** | Discount created, saved, deleted, code applied/removed; gift card created, activated, redeemed, reloaded, balance adjusted, suspended, cancelled, full code revealed |
| **Draft Orders & Subscriptions** | Draft order created, converted, expired; subscription created, paused, resumed, cancelled, ended |
| **Reviews** | Review approved, status changed, deleted *(GDPR erasure scrubs customer-linked review audit rows)* |
| **Settings, Webhooks, API Keys & MCP** | Store mode & configuration updates, configuration imports (Config Sync, uSync and Umbraco Deploy, also failed ones), webhook circuit-breaker auto-disables, M2M Admin API key create/update/rotate/revoke/delete, and MCP OAuth/API key/proposal executions |

!!! note "Automatic Seed-Data & Loop Suppression"
    `AuditTrailHandler` automatically skips while `ISeedDataInstallationState.IsInstalling` is `true` or when `notification.State["MerchelloAuditSuppressed"] == true`. MCP, GDPR, Customer Merge, Marketing Consent, and Account Activation write dedicated compliance rows directly without duplication.

---

## Actor Attribution & Sensitive Data Redaction

- **Actor & Source Attribution (`IAuditUserContext`):**
  - **Umbraco Backoffice users:** `Source = "Backoffice"` (for `/umbraco/backoffice` and `/umbraco/api/` routes), recording user key, username, email, IP address, user agent, and request correlation ID.
  - **Scoped M2M Admin API Keys & `/api/` requests:** `Source = "API"`, `UserName = "API Key: <Name> (<Prefix>)"`, `UserId = null`.
  - **Webhooks, MCP & Storefront requests:** Automatically classified by request path as `Source = "Webhook"` (`/umbraco/merchello/webhooks/*`, `/webhooks/*`), `Source = "mcp"` (`/merchello/mcp`, `/merchello/oauth`), or `Source = "Storefront"` (standard storefront HTTP requests).
  - **Background jobs / non-HTTP system operations:** `Source = "System"` (or explicit domain sources such as `"MarketingConsent"` or `"AccountActivation"`).
- **Sensitive Field Protection (`[NotAudited]` + Redaction):**
  - Properties decorated with `[NotAudited]` are excluded from `IAuditChangeDetector` diffs.
  - Field names matching `AuditTrailOptions.SensitiveFields` (case-insensitive substring match against 17 defaults: `Password`, `CardNumber`, `CVV`, `SecurityCode`, `Secret`, `ApiKey`, `KeyHash`, `KeySalt`, `PinHash`, `PrivateKey`, `AccessToken`, `RefreshToken`, `Token`, `Nonce`, `AuthHeader`, `ConnectionString`, `Credential`) are replaced with **`[REDACTED]`** before persistence.
  - Oversized field values use hardcoded truncation limits: `1000` characters in `AuditChangeDetector` (`MaxFormattedLength`) and `4000` characters for `OldValue`/`NewValue` in `AuditTrailEntryFactory` (`ExtendedData` string values truncate at `2000`).

---

## Configuration & Retention (`Merchello:AuditTrail`)

Configure retention, redaction, and capture behavior in `appsettings.json` (`AuditTrailOptions`):

```json
{
  "Merchello": {
    "AuditTrail": {
      "Enabled": true,
      "RetentionDays": 2555,
      "IncludeIpAddress": true,
      "IncludeUserAgent": true,
      "SensitiveFields": [
        "Password",
        "CardNumber",
        "CVV",
        "SecurityCode",
        "Secret",
        "ApiKey",
        "KeyHash",
        "KeySalt",
        "PinHash",
        "PrivateKey",
        "AccessToken",
        "RefreshToken",
        "Token",
        "Nonce",
        "AuthHeader",
        "ConnectionString",
        "Credential"
      ],
      "ExcludedActions": [],
      "ExcludedEntityTypes": []
    }
  }
}
```

- **Automated Retention Cleanup (`AuditTrailCleanupJob`):** Runs daily on scheduling nodes (`Single` / `SchedulingPublisher`), batch-deleting rows older than `RetentionDays` (`2555` default, ~7 years for SOX/tax retention). Set `RetentionDays` to `0` (or negative) to retain audit logs indefinitely.
- **Multi-Store Scoping:** Every entry carries `StoreId` (nullable for legacy/global entries, which remain visible in default and All-Stores scopes). Queries and exports automatically respect the active Backoffice store scope.

---

## Programmatic Usage (`IAuditTrailService`)

Custom services or notification handlers can record entries directly via `IAuditTrailService` (append-only; no update or delete methods exist on the service):

```csharp
await auditTrailService.LogAsync(new LogAuditEntryParameters
{
    EntityType = "Order",
    EntityId = order.Id,
    EntityReference = invoice.InvoiceNumber,
    Action = AuditAction.Custom,
    ActionDescription = "Exported order to external ERP.",
    Changes = changeDetector.DetectChanges(beforeSnapshot, afterSnapshot)
}, ct);
```

---

## Admin API (`/umbraco/api/v1/audit`)

All audit endpoints are **read-only** and respect store scoping (`X-Merchello-Store` or store-pinned M2M API keys). Read `GET` endpoints enforce `MerchelloAuthorizationPolicies.SettingsRead` (`Merchello.Settings.Read`, automatically redacting emails, IP addresses, and User-Agents unless the caller also holds `Merchello.Customers.Read`), while **`POST /umbraco/api/v1/audit/export`** enforces the composite **`MerchelloAuthorizationPolicies.AuditExport`** policy requiring **both** `Merchello.Settings.Read` **AND** `Merchello.Customers.Export`. Source: [AuditTrailApiController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/AuditTrailApiController.cs).

| Method | Endpoint | Policy | Description |
| --- | --- | --- | --- |
| `GET` | `/umbraco/api/v1/audit` | `SettingsRead` | Paginated query (`entityType`, `entityId`, `action`, `userId`, `source`, `correlationId`, `searchTerm`, `fromDate`, `toDate`, `page`, `pageSize`) |
| `GET` | `/umbraco/api/v1/audit/{id:guid}` | `SettingsRead` | Full entry detail including parsed field-level `changes[]` and `extendedData` |
| `GET` | `/umbraco/api/v1/audit/filter-options` | `SettingsRead` | Distinct entity types and sources available in the active store scope |
| `GET` | `/umbraco/api/v1/audit/entity/{entityType}/{entityId:guid}` | `SettingsRead` | Chronological history for an entity and its child records (up to 500 rows) |
| `GET` | `/umbraco/api/v1/audit/user/{userId:guid}` | `SettingsRead` | Activity for a specific Backoffice user (`?from=&to=`) |
| `GET` | `/umbraco/api/v1/audit/correlation/{correlationId:guid}` | `SettingsRead` | All entries sharing a single request correlation ID (`Guid`) |
| `POST` | `/umbraco/api/v1/audit/export` | `AuditExport` (`Settings.Read` **AND** `Customers.Export`) | Export up to 10,000 filtered rows as `Csv` (UTF-8 BOM, formula-safe), `Json` envelope, or multi-page `Pdf` |

---

## Related Guides

- [Admin API Overview & M2M API Keys](../api/admin-api.md)
- [Permissions & Roles (RBAC)](permissions-and-rbac.md)
- [GDPR, Privacy & Merging](../customers/gdpr-and-privacy.md)
- [Outbound Webhooks](../webhooks/webhooks-overview.md)
- [Configuration Reference](../getting-started/configuration-reference.md)
