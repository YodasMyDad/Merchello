---
description: Manage customer lifecycle operations in Merchello including manual customer creation, hardened deletion, atomic customer merging, GDPR Art. 15/20 DSAR data exports, and GDPR Art. 17 Right-to-Erasure PII anonymization.
---

# GDPR, Privacy & Customer Merging

Merchello provides built-in tooling for the complete customer privacy and account lifecycle—covering **manual customer creation**, **zero-history hard deletion**, **atomic customer merging**, **GDPR Data Subject Access Request (DSAR) exports**, and **GDPR Right-to-Erasure PII anonymization** that scrubs personal data while preserving immutable financial and tax ledger records.

## Lifecycle Overview: Hard Delete vs GDPR Erasure

Merchello enforces a strict legal boundary between deleting a customer record and anonymizing a customer who has financial history:

| Operation | Endpoint | Required Permission | When to Use |
| --- | --- | --- | --- |
| **Hard Delete** | `DELETE /umbraco/api/v1/customers/{id}` | `Merchello.Customers.Erase` | Test, duplicate, or zero-history customers with **no** invoices, subscriptions, returns, active-balance gift cards, or open draft orders (`Open` / `LinkSent`). Permanently removes the customer row, revokes vaulted payment methods at the provider, and cleans up orphaned addresses/segments/baskets/rules. Returns **`409 Conflict`** if any financial, legal, or open draft order history exists. |
| **GDPR Erasure (Anonymization)** | `POST /umbraco/api/v1/customers/{id}/erase` | `Merchello.Customers.Erase` | Any customer with invoices, orders, payments, cancelled/ended subscriptions, returns, or gift cards. Scrubs PII across all customer-touching tables (including reviews/photos, waitlist subscriptions, MCP proposals, DataSync, protocol sessions, and fulfilment webhook logs), deletes disk email attachments, revokes vaulted payment methods, optionally deletes the linked Umbraco Member, and replaces the customer record with an anonymized stub (`anonymized-{id:N}@deleted.invalid`) while keeping financial totals, locked FX rates, and tax jurisdiction codes intact for statutory tax retention. |

Check a customer's privacy footprint and eligibility before taking action via `GET /umbraco/api/v1/customers/{id}/privacy-summary` (requires `Merchello.Customers.Read`), or open any customer in **Merchello → Sales → Customers** and use the **`Profile & orders`** tab → **`Privacy & lifecycle`** sidebar card (which launches the **DSAR Export**, **Anonymise / Erase**, and **Merge** modals).

---

## DSAR Export (GDPR Art. 15 Right of Access & Art. 20 Portability)

Generate a structured, portable JSON package containing a customer's personal data held in Merchello:

```http
GET /umbraco/api/v1/customers/{id}/dsar-export?includeOperationalLogs=true&includeInternalNotes=false
```

- **Required permission:** `Merchello.Customers.Export`
- **Privacy-by-default redaction:**
  - `includeInternalNotes` defaults to **`false`** (GDPR Art. 15(4)), excluding merchant-internal `Customer.Notes`, non-system invoice staff notes, and internal order notes unless explicitly opted in.
  - Sensitive tokens and secrets (`DownloadLink.Token`, `PaymentLink.AccessToken`, `AbandonedCheckout.RecoveryToken`, raw payment provider tokens/IDs, and webhook signing headers) are never exported.
  - Third-party recipient PII on gift cards purchased for someone else is redacted so exporting one customer's data never exposes another person's personal data.
  - Includes an `externalSystemsNotice` listing payment/fulfilment providers that hold external records for the customer without exposing internal provider tokens.
- **Notifications:** Publishes cancelable `CustomerDataExportingNotification` before building the package and `CustomerDataExportedNotification` afterward for audit logging.

### Extending DSAR Exports (`IDsarExportContributor`)

Merchello ships **4 built-in `IDsarExportContributor` implementations** automatically populated under `contributedData`:

| `SectionKey` | Contributor | Data Exported |
| --- | --- | --- |
| `giftCardTransactions` | `GiftCardDsarExportContributor` | Cross-store gift card transaction ledgers (masked codes only; third-party recipient PII redacted) |
| `draftOrders` | `DraftOrderDsarExportContributor` | Customer draft orders and quotes (scoping fields to the requesting data subject when referenced on another customer's draft) |
| `reviews` | `ReviewsDsarExportContributor` | Customer-submitted product reviews, merchant replies, and post-purchase review invitations |
| `subscriptionInvoices` | `SubscriptionInvoiceDsarExportContributor` | Linked subscription renewal invoice history and billing periods |

If your site or a third-party package stores additional customer PII in custom tables, implement [`IDsarExportContributor`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Customers/Services/Interfaces/IDsarExportContributor.cs) and register it in DI. Merchello automatically invokes every registered contributor and places non-null results under `contributedData[SectionKey]`:

```csharp
using Merchello.Core.Customers.Services.Interfaces;

public class LoyaltyPointsDsarContributor(ILoyaltyService loyaltyService) : IDsarExportContributor
{
    public string SectionKey => "loyaltyProgram";

    public async Task<object?> CollectAsync(Guid customerId, string customerEmail, CancellationToken ct = default)
    {
        var account = await loyaltyService.GetAccountAsync(customerId, ct);
        return account is null ? null : new { account.PointsBalance, account.Tier, account.History };
    }
}

// In Program.cs / Composer:
builder.Services.AddScoped<IDsarExportContributor, LoyaltyPointsDsarContributor>();
```

---

## GDPR Right-to-Erasure (PII Anonymization)

Execute PII anonymization from the backoffice **`Profile & orders` tab → `Privacy & lifecycle` sidebar card** (Anonymise / Erase modal) or via the Admin API:

```http
POST /umbraco/api/v1/customers/{id}/erase
Content-Type: application/json

{
  "reason": "Customer erasure request #DSR-2026-0412",
  "confirmationEmail": "jane.doe@example.com",
  "deleteLinkedMember": false,
  "allowEraseWithOpenOrders": false,
  "scrubInvoiceStaffNotes": true
}
```

- **Required permission:** `Merchello.Customers.Erase`
- **Safety guards:**
  - `reason` is required (max 500 characters) and recorded in the erasure audit summary.
  - When `confirmationEmail` is supplied, it must match the customer's email case-insensitively before erasure proceeds.
  - **Active subscription blocker (fail closed):** If the customer has any active subscription (`ActiveSubscriptionCount > 0`), erasure returns **`409 Conflict`** — all active subscriptions must be cancelled or ended before anonymization can proceed.
  - **Open-order guard (fail closed):** If the customer has in-flight orders (`Pending`, `ReadyToFulfill`, `Processing`, `PartiallyShipped`, `OnHold`), erasure returns **`409 Conflict`** unless `allowEraseWithOpenOrders: true` is explicitly passed.
  - **Linked Umbraco Member:** `deleteLinkedMember` defaults to **`false`** (opt-in) so erasing commerce data does not unexpectedly delete a shared CMS/community login unless requested.

### What Gets Scrubbed vs Preserved

| Scope | Action Taken During Erasure |
| --- | --- |
| **Customer record** | `IsAnonymized = true`, `DateAnonymizedUtc`, `AnonymizedBy`; `Email` replaced with `anonymized-{id:N}@deleted.invalid`; `FirstName`, `LastName`, `Phone`, `Notes`, `MemberKey`, `TagsJson`, `TaxExemptionNumber`, `ExtendedData` cleared; `AcceptsMarketing = false`, `AcceptsMarketingUpdatedAtUtc` stamped, `MarketingConsentSource = "gdpr_erasure"`, `MarketingOptInLevel = Unknown`. |
| **Invoices, Orders & Shipments** | Street addresses, recipient names, phone, email, company, and (by default) non-system staff/internal notes scrubbed. **Preserved:** invoice numbers, dates, line items, financial totals, locked `PricingExchangeRate` / `*InStoreCurrency` amounts, and tax jurisdiction codes (`CountryCode`, `RegionCode`). |
| **Payments & Saved Methods** | Vaulted payment methods revoked at external providers (e.g., Stripe, Braintree, PayPal) and deleted locally; payment PII metadata scrubbed while preserving accounting amounts, currencies, and transaction references. |
| **Addresses, Baskets, Segments, Downloads & Waitlists** | Saved `CustomerAddress` rows, active `Basket` rows, `CustomerSegmentMember` memberships, `DownloadLink` rows, `BackInStockSubscriptions`, and customer references in discount/upsell eligibility JSON rules deleted/cleaned. |
| **Reviews & Invitations** | `ProductReviews` anonymized (author name/email/location scrubbed and uploaded customer review photos deleted via `IReviewPhotoService`) and `ReviewInvitations` scrubbed/cleaned. |
| **Abandoned Checkouts & Outbound Deliveries** | Recovery tokens, emails, names, and serialized address snapshots scrubbed; `OutboundDelivery` email recipients/bodies/headers and webhook payloads (including `"Return"` webhooks & merchant notification emails) scrubbed, and queued email attachment folders deleted from disk. |
| **Returns, Subscriptions, Gift Cards, Draft Orders & Audit** | Customer-linked PII scrubbed across `Return`, `Subscription`, `GiftCard`, `DraftOrder`, and `AuditTrailEntries` while maintaining referential integrity. |
| **MCP, DataSync, Protocols & Fulfilment Logs** | Customer-linked PII scrubbed or removed across `McpActionProposals`, `DataSyncSessions` / `DataSyncRuns` / `DataSyncRunRecords` / `DataSyncIssues` (including sync artifacts), `ProtocolSessions` / `ProtocolIdempotencyRecords`, and `FulfilmentWebhookLogs`. |

### Zero-PII Compliance Response & Sub-Processor Checklist

`POST /customers/{id}/erase` returns [`CustomerErasureResultDto`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Customers/Dtos/CustomerErasureResultDto.cs) with **zero original customer PII**, per-table scrub counts, and an `externalProcessorChecklist` (GDPR Art. 19) listing external payment, 3PL fulfilment, and tax provider transaction IDs (`TaxProviderRecordedTransactionId`) that your team should purge in external systems if not already revoked automatically.

- **Notifications & Webhooks:** Publishes cancelable `CustomerErasingNotification` and post-erasure `CustomerErasedNotification`, which dispatches the zero-PII **`customer.erased`** outbound webhook topic (intentionally skipping `CustomerSavedNotification` and `CustomerDeletedNotification` so downstream CRM/email subscribers never receive or re-store erased PII).
- **Default exclusion everywhere:** Anonymized customers (`IsAnonymized == true`) are excluded by default from customer listings (`GET /customers`, opt-in via `?includeAnonymized=true`), customer search, customer counts, automated `SegmentCriteriaEvaluator` membership, and `CustomerDataSyncProcessor` CSV exports.

---

## Marketing Consent Audit & Optional Double Opt-In

Every `Customer` stores passive consent-audit metadata (also included in DSAR exports and displayed read-only in **Merchello → Sales → Customers**):

| Field | Values / Purpose |
| --- | --- |
| `AcceptsMarketingUpdatedAtUtc` | UTC timestamp of the last explicit consent change (`null` on legacy rows before consent auditing). |
| `MarketingConsentSource` | Origin of the change (e.g., `checkout`, `express_checkout`, `account_portal`, `backoffice`, `abandoned_checkout_unsubscribe`, `double_opt_in_confirmation`, `gdpr_erasure`, `import`, `ucp`). |
| `MarketingOptInLevel` | `Unknown` (`0`), `SingleOptIn` (`10`), `ConfirmedOptIn` (`20`), or `PendingConfirmation` (`30`). |

- **Immediate single-step opt-out & audit log:** Opting out at checkout, in the Account Portal, via UCP, or by clicking unsubscribe in an abandoned-cart recovery email (`AbandonedCheckoutService.UnsubscribeAsync`) immediately sets `AcceptsMarketing = false`, suppresses scheduled recovery emails, logs the transition to `AuditTrailEntries`, and publishes `CustomerSavedNotification`. Unrelated profile or backoffice edits never wipe `PendingConfirmation` or downgrade existing `SingleOptIn` consent.
- **Optional double opt-in (off by default):** Stores that do not need double opt-in keep standard single opt-in with zero extra friction (`Checkout.RequireMarketingDoubleOptIn = false`). Merchants operating in stricter jurisdictions (e.g., DACH / GDPR double-opt-in markets) can enable **Require Marketing Double Opt-In** under **Merchello → Configuration & Developer → Store Settings → Checkout & Appearance**:
  1. Opting in at checkout or in the Account Portal sets `MarketingOptInLevel = PendingConfirmation` (keeping `AcceptsMarketing = false`) and publishes `CustomerMarketingConfirmationRequestedNotification` (email topic `customer.marketing_confirmation`, starter template `CustomerMarketingConfirmation.cshtml`).
  2. The email contains a 7-day ASP.NET Data Protection-signed link to `/marketing/confirm?token=...` bound to the request timestamp (`CustomerMarketingConsentController`, rate-limited 20/min/IP, `Cache-Control: no-store`, `Referrer-Policy: no-referrer`).
  3. `GET /marketing/confirm` renders a confirmation form with an antiforgery token (preventing email link-scanners from auto-confirming); `POST /marketing/confirm` verifies `[ValidateAntiForgeryToken]` and requires `PendingConfirmation` + matching request timestamp (blocking post-opt-out replay) before upgrading the customer to `AcceptsMarketing = true` and `MarketingOptInLevel = ConfirmedOptIn`.

---

## Customer Merging

Deduplicate guest checkouts and registered member profiles into a single surviving target customer atomically via `ICustomerMergeService`.

### 1. Preview Merge

```http
POST /umbraco/api/v1/customers/merge/preview
Content-Type: application/json

{
  "sourceCustomerId": "00000000-0000-0000-0000-000000000001",
  "targetCustomerId": "00000000-0000-0000-0000-000000000002"
}
```

Returns `CustomerMergePreviewDto` showing record counts to be reassigned (invoices, addresses, saved payment methods, segment memberships, baskets, download links, abandoned checkouts, returns, subscriptions, gift cards) and any detected conflicts (for example, both accounts linked to different Umbraco `MemberKey`s or conflicting B2B account terms).

### 2. Execute Merge

```http
POST /umbraco/api/v1/customers/merge
Content-Type: application/json

{
  "sourceCustomerId": "00000000-0000-0000-0000-000000000001",
  "targetCustomerId": "00000000-0000-0000-0000-000000000002",
  "resolution": {
    "memberKeyStrategy": "KeepTarget",
    "marketingStrategy": "OptInIfEither",
    "accountTermsStrategy": "KeepTarget",
    "notesStrategy": "AppendSource",
    "reSignDownloadLinks": true
  }
}
```

- **Required permission:** `Merchello.Customers.Write`
- **Conflict resolution strategies:**
  - `memberKeyStrategy`: `KeepTarget` or `KeepSource` (required when both source and target have distinct `MemberKey`s; otherwise returns `409 Conflict`).
  - `marketingStrategy`: `OptInIfEither` (default), `KeepTarget`, or `KeepSource`.
  - `accountTermsStrategy`: `KeepTarget` (default), `KeepSource`, or `MostPermissive`.
  - `notesStrategy`: `AppendSource` (default), `KeepTarget`, or `KeepSource`.
  - `reSignDownloadLinks`: when `true` (default), re-signs transferred digital `DownloadLink` HMAC tokens via `DownloadLinkFactory.ReSignToken()` so the target customer can continue downloading previously purchased digital files seamlessly.
- **Unique-index deduplication:** Deduplicates overlapping `SavedPaymentMethod` rows and `CustomerSegmentMember` memberships before reassigning rows and deleting the source customer inside a single transaction.
- **Notifications & Webhooks:** Publishes cancelable `CustomersMergingNotification` and `CustomersMergedNotification`, which triggers the **`customer.merged`** outbound webhook topic.

## Related Topics

- [Customers & Segments](./customer-management.md)
- [Permissions & Roles (RBAC)](../store-configuration/permissions-and-rbac.md)
- [Outbound Webhooks](../webhooks/webhooks-overview.md)
- [Notification System](../notifications/notification-system.md)
- [Admin API Overview](../api/admin-api.md)
