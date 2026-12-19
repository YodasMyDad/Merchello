---
description: Track domain-wide commerce mutations across orders, payments, catalog, customers, webhooks, settings, and M2M API keys with Merchello's immutable multi-store Compliance Audit Trail and CSV/JSON/PDF exports.
---

# Compliance Audit Trail

Merchello includes an append-only, multi-store **Compliance Audit Trail** (`merchelloAuditTrailEntries`) that records commerce operations automatically across Backoffice staff sessions, **Scoped M2M Admin API Keys**, webhooks, storefront events, and scheduled jobs.

Open **Merchello > Audit Trail** (requires `Merchello.Settings.Read`) to filter events by entity type, action, source, UTC date range, search query, or correlation ID, inspect field-level diffs and related entity history, and export audit reports as **CSV**, **JSON**, or **PDF**.

---

## What Is Logged

`AuditTrailHandler` (`[NotificationHandlerPriority(2000)]`) listens to **55** domain notifications and runs alongside timeline handlers (before email `2100` and webhooks `2200`). It is strictly fault-isolated so an audit failure never disrupts a live checkout, refund, or save operation.

| Domain | Recorded Events |
| --- | --- |
| **Orders & Invoices** | Order created, status changed, custom status changed; invoice saved, cancelled, deleted |
| **Payments & Disputes** | Payment recorded/authorized, captured, voided, refunded, failed, dispute opened, dispute resolved |
| **Returns (RMA)** | Return requested, approved, rejected, received, refunded/settled, status changed |
| **Shipments & Inventory** | Shipment created, updated, status changed (`Shipped`, `Delivered`, `PickedUp`, `Cancelled`); stock adjusted, reserved, allocated, released |
| **Catalog & Pricing** | Product created, saved, deleted |
| **Customers & Privacy** | Customer created, saved, deleted, marketing consent lifecycle, migrated account activation, customer merge, GDPR DSAR export & Right-to-Erasure anonymization |
| **Discounts & Gift Cards** | Discount created, saved, deleted, code applied/removed; gift card created, activated, redeemed, reloaded, balance adjusted, suspended, cancelled |
| **Draft Orders & Subscriptions** | Draft order created, converted, expired; subscription created, paused, resumed, cancelled, ended |
| **Reviews** | Review approved, status changed, deleted *(GDPR erasure scrubs customer-linked review audit rows)* |
| **Settings, Webhooks, API Keys & MCP** | Store mode & configuration updates, webhook circuit-breaker auto-disables, M2M Admin API key create/update/rotate/revoke/delete, and MCP OAuth/API key/proposal executions |

!!! note "Automatic Seed-Data & Loop Suppression"
    `AuditTrailHandler` automatically skips while `ISeedDataInstallationState.IsInstalling` is `true` or when `notification.State["MerchelloAuditSuppressed"] == true`. MCP, GDPR, Customer Merge, Marketing Consent, and Account Activation write dedicated compliance rows directly without duplication.

---

## Actor Attribution & Sensitive Data Redaction

- **Actor & Source Attribution (`IAuditUserContext`):**
  - **Umbraco Backoffice users:** `Source = "Backoffice"`, recording user key, username, email, IP address, user agent, and request correlation ID.
  - **Scoped M2M Admin API Keys:** `Source = "API"`, `UserName = "API Key: <Name> (<Prefix>)"`, `UserId = null`.
  - **Background jobs / webhooks / system operations:** `Source = "System"` (or explicit domain source).
- **Sensitive Field Protection (`[NotAudited]` + Redaction):**
  - Properties decorated with `[NotAudited]` are excluded from `IAuditChangeDetector` diffs.
  - Field names matching `AuditTrailOptions.RedactedFieldNames` (case-insensitive substring match against `Password`, `Secret`, `Token`, `ApiKey`, `Pin`, `CardNumber`, `Cvv`, `Ssn`, `TaxId`, etc.) are replaced with **`[REDACTED]`** before persistence.
  - Oversized field values are truncated to `MaxFieldValueLength` (`2000` characters by default).

---

## Configuration & Retention (`Merchello:AuditTrail`)

Configure retention, redaction, and capture behavior in `appsettings.json` (`AuditTrailOptions`):

```json
{
  "Merchello": {
    "AuditTrail": {
      "Enabled": true,
      "RetentionDays": 365,
      "CaptureIpAddress": true,
      "CaptureUserAgent": true,
      "MaxFieldValueLength": 2000,
      "RedactedFieldNames": [
        "Password",
        "PasswordHash",
        "Secret",
        "Token",
        "ApiKey",
        "Pin",
        "CardNumber",
        "Cvv"
      ],
      "ExcludedEntityTypes": [],
      "ExcludedActions": []
    }
  }
}
```

- **Automated Retention Cleanup (`AuditTrailCleanupJob`):** Runs daily on scheduling nodes (`Single` / `SchedulingPublisher`), batch-deleting rows older than `RetentionDays` (`365` default). Set `RetentionDays` to `0` (or negative) to retain audit logs indefinitely.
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

All audit endpoints are **read-only**, enforce `MerchelloAuthorizationPolicies.SettingsRead` (`Merchello.Settings.Read`), and respect store scoping (`X-Merchello-Store` or store-pinned M2M API keys). Source: [AuditTrailApiController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/AuditTrailApiController.cs).

| Method | Endpoint | Description |
| --- | --- | --- |
| `GET` | `/umbraco/api/v1/audit` | Paginated query (`entityType`, `entityId`, `action`, `userId`, `source`, `correlationId`, `searchTerm`, `fromDate`, `toDate`, `page`, `pageSize`) |
| `GET` | `/umbraco/api/v1/audit/{id}` | Full entry detail including parsed field-level `changes[]` and `extendedData` |
| `GET` | `/umbraco/api/v1/audit/filter-options` | Distinct entity types and sources available in the active store scope |
| `GET` | `/umbraco/api/v1/audit/entity/{entityType}/{entityId}` | Chronological history for an entity and its child records (up to 500 rows) |
| `GET` | `/umbraco/api/v1/audit/user/{userId}` | Activity for a specific Backoffice user (`?from=&to=`) |
| `GET` | `/umbraco/api/v1/audit/correlation/{correlationId}` | All entries sharing a single request correlation ID |
| `POST` | `/umbraco/api/v1/audit/export` | Export up to 10,000 filtered rows as `Csv` (UTF-8 BOM, formula-safe), `Json` envelope, or multi-page `Pdf` |

---

## Related Guides

- [Admin API Overview & M2M API Keys](../api/admin-api.md)
- [Permissions & Roles (RBAC)](permissions-and-rbac.md)
- [GDPR, Privacy & Merging](../customers/gdpr-and-privacy.md)
- [Outbound Webhooks](../webhooks/webhooks-overview.md)
- [Configuration Reference](../getting-started/configuration-reference.md)
