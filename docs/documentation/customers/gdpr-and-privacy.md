---
description: Manage customer lifecycle operations in Merchello including manual customer creation, hardened deletion, atomic customer merging, GDPR Art. 15/20 DSAR data exports, and GDPR Art. 17 Right-to-Erasure PII anonymization.
---

# GDPR, Privacy & Customer Merging

Merchello provides built-in tooling for the complete customer privacy and account lifecycle—covering **manual customer creation**, **zero-history hard deletion**, **atomic customer merging**, **GDPR Data Subject Access Request (DSAR) exports**, and **GDPR Right-to-Erasure PII anonymization** that scrubs personal data while preserving immutable financial and tax ledger records.

## Lifecycle Overview: Hard Delete vs GDPR Erasure

Merchello enforces a strict legal boundary between deleting a customer record and anonymizing a customer who has financial history:

| Operation | Endpoint | Required Permission | When to Use |
| --- | --- | --- | --- |
| **Hard Delete** | `DELETE /umbraco/api/v1/customers/{id}` | `Merchello.Customers.Erase` | Test, duplicate, or zero-history customers with **no** invoices, subscriptions, returns, active-balance gift cards, or open draft orders (`Open` / `LinkSent`). Permanently removes the customer row, revokes vaulted payment methods at the provider, and cleans up orphaned addresses/segments/baskets/rules. Returns **`204 No Content`**, or **`200 OK`** with a `warnings` list when staff still have to do something. The backoffice shows that list. Returns **`409 Conflict`** if any financial, legal, or open draft order history exists. |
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
- **What is left out:** `omittedData` lists every kind of record that can hold the customer's data and is not in the export, with the reason and where to look, such as uploaded files, email text, and imports and exports. A part that failed is listed there too. Read this list before you answer the request.
- **An address of somebody else on an order:** the export does not search with it, see [below](#an-order-with-the-address-of-another-customer). `omittedData` names the order.
- **Coupon codes and offers:** `couponCodes` holds the one-time codes the customer redeemed. `upsellEvents` holds the offers they saw or clicked, and is only filled with `includeOperationalLogs=true`.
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

`customerEmail` can also be on records that belong to another customer. Match by `customerId` where your record has one, and by the address only where it has none.

### Data Merchello Cannot Reach (`IExternalCustomerDataStore`)

Some packages keep copies of customer data that Merchello can neither export nor erase. Register an [`IExternalCustomerDataStore`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Customers/Services/Interfaces/IExternalCustomerDataStore.cs) for each of them. Staff then see it in `omittedData` of every export, and in the `externalProcessorChecklist` after every erasure. `Umbraco.Community.Merchello.Automate` does this for its [run history](../automation/index.md#4-personal-data-in-run-history).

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
  - **Unanswered payment guard (fail closed):** If the payment provider has not said what became of a payment, capture or refund of the customer, erasure returns **`409 Conflict`** too. The privacy summary lists these invoices in `unansweredPaymentInvoiceNumbers`. Settle them first, because you may need the customer's details for that. `allowEraseWithOpenOrders: true` overrides this as well. The payments then stay on hold until you settle them.
  - **Linked Umbraco Member:** `deleteLinkedMember` defaults to **`false`** (opt-in) so erasing commerce data does not unexpectedly delete a shared CMS/community login unless requested.

### What Gets Scrubbed vs Preserved

| Scope | Action Taken During Erasure |
| --- | --- |
| **Customer record** | `IsAnonymized = true`, `DateAnonymizedUtc`, `AnonymizedBy`; `Email` replaced with `anonymized-{id:N}@deleted.invalid`; `FirstName`, `LastName`, `Phone`, `Notes`, `MemberKey`, `TagsJson`, `TaxExemptionNumber`, `ExtendedData` cleared; `AcceptsMarketing = false`, `AcceptsMarketingUpdatedAtUtc` stamped, `MarketingConsentSource = "gdpr_erasure"`, `MarketingOptInLevel = Unknown`. |
| **Invoices, Orders & Shipments** | Street addresses, recipient names, phone, email, company, and (by default) non-system staff/internal notes scrubbed. **Preserved:** invoice numbers, dates, line items, financial totals, locked `PricingExchangeRate` / `*InStoreCurrency` amounts, and tax jurisdiction codes (`CountryCode`, `RegionCode`). |
| **Payments & Saved Methods** | Vaulted payment methods revoked at external providers (e.g., Stripe, Braintree, PayPal) and deleted locally; payment PII metadata scrubbed while preserving accounting amounts, currencies, and transaction references. |
| **Addresses, Baskets, Segments, Downloads & Waitlists** | Saved `CustomerAddress` rows, active `Basket` rows, `CustomerSegmentMember` memberships, `DownloadLink` rows, `BackInStockSubscriptions`, and customer references in discount/upsell eligibility JSON rules deleted/cleaned. |
| **Reviews & Invitations** | `ProductReviews` anonymized (author name/email/location scrubbed, uploaded review photos deleted via `IReviewPhotoService`, and photos of imported reviews deleted from the media library via `IImportedReviewPhotoService`, unless another review shows the same photo) and `ReviewInvitations` scrubbed/cleaned. An imported photo that cannot be deleted is on the checklist of the erasure result. |
| **Abandoned Checkouts & Outbound Deliveries** | Recovery tokens, emails, names, and serialized address snapshots scrubbed; `OutboundDelivery` email recipients/bodies/headers and webhook payloads (including `"Return"` webhooks & merchant notification emails) scrubbed, and queued email attachment folders deleted from disk. Also applies to a record that is only kept because the customer [unsubscribed from cart emails](../checkout/abandoned-cart.md#background-job-and-clean-up). |
| **Returns, Subscriptions, Gift Cards, Draft Orders & Audit** | Customer-linked PII scrubbed across `Return`, `Subscription`, `GiftCard`, `DraftOrder`, and `AuditTrailEntries` while maintaining referential integrity. |
| **MCP, DataSync, Protocols & Fulfilment Logs** | Customer-linked PII scrubbed or removed across `McpActionProposals`, `DataSyncSessions` / `DataSyncRuns` / `DataSyncRunRecords` / `DataSyncIssues` / `DataSyncMappingPresets` (including files on disk, see below), `ProtocolSessions` / `ProtocolIdempotencyRecords`, and `FulfilmentWebhookLogs`. |
| **Segments, Discounts & Offers** | The customer's email address is removed from segment rules, and from the names and descriptions of segments, discounts and offers. See below. |

### An Order With the Address of Another Customer

An order can carry an email address that is not the customer's own, for example when somebody pays with a wallet that belongs to their partner. When that address is the account address of another customer, exports, erasures and hard deletes leave the other customer's records alone:

- Baskets, abandoned checkouts, gift cards, drafts, reviews, waitlist entries and emails that belong to the other customer are not exported and not changed.
- The address and the other details **on the order itself** are removed, because the order belongs to the customer you erase.
- The result has a warning with the order number.

It also works the other way round. When a record of somebody else carries the address of the customer you erase, such as a gift card they received, only their address and the name next to it go. The rest of the record stays. An abandoned checkout of somebody else loses only the address, because its name is the one of the shopper.

Up to 2.16.0, 3.16.0 and 4.16.0, such an address was treated as the customer's own. See [how to check earlier exports and erasures](../getting-started/upgrading.md#check-customer-data).

### Import and Export Files

Both erasure and hard delete remove the customer from DataSync files on disk:

- **A file that holds the customer is deleted as a whole, also when it holds other customers.** It is a working copy: you have the original of an import, and you can export again. The run stays in **Run History** without its files.
- **Whole addresses only.** Removing `jo@example.com` leaves files with `maryjo@example.com` alone. An address is also found when it is quoted or encoded.
- **An address that can be read in two ways is kept.** For example, `_jo@example.com_` can be `jo@example.com` in italics, or an address that starts with `_`. Merchello never changes what may be someone else's data. The result, or the run in **Run History**, says where to look. Check it yourself.
- **An upload that waits for confirmation, or an import that waits in the queue, is deleted only when it does hold the customer.** The result then has a warning. Upload the file again without that customer.
- **A file that cannot be read** is deleted, with a warning, because nobody can check it. If an import still needs it, it is kept, and checked before the import starts.
- **A file on another server** is not deleted on a guess. The run or upload gets a mark, and the server that has the file checks it before anyone downloads or imports it, within 6 hours at the latest. It deletes the file if it holds the customer. The result has a warning with the number of these files. The mark is an encrypted hash and does not contain the address. All servers must [share their data protection keys](https://learn.microsoft.com/aspnet/core/security/data-protection/configuration/overview). Without that, the other server cannot check the file. It keeps the file, but nobody can download it. The reason is shown on the run in **Run History** and in the log.
- **A file that is open** can no longer be downloaded, and is deleted later, within about 8 hours. If a file is still there after an erasure, the result has a warning and an entry in the checklist. They name the run or a short file reference, not the file name, because a file name can hold an address too.
- **If the server stops during a removal,** the customer is gone, and the clean-up job removes the rest from imports and exports within about 6 hours. It does the same when the database was too busy. The result then has a warning.
- A customer, order or review export that is running stops without a file. Start it again.
- **An import that is running, or starts during the removal, goes on when its file cannot be stopped in time, and may create the customer again.** The run has a warning, and so has the result when the import was already running. Search for the customer when the run has finished, and remove them again if they are there. The report of that run keeps its counts and row numbers, but no values from the file.
- **Reverting an import is not a privacy request.** It deletes the customers that the import created, but keeps other uploads and exports, such as a corrected file that waits for confirmation.

### Email Addresses in Segments

A segment rule that names the customer, such as *Email equals `jane.doe@example.com`*, is not deleted, because a segment without rules can mean everyone. The address is replaced with one that nobody has, so the same other customers stay in the segment. If a *contains* rule also found several other customers, it cannot be replaced exactly, and the result has a warning with the name of the segment to check. A rule on another field, such as a *Tag* that contains the address, may stop finding other customers, so it also gets a warning. An address that another customer still uses is not changed.

### What You Have to Do Yourself

- **Payment gateway:** a card saved for a payment that is still on hold is listed in the `externalProcessorChecklist`. Delete it in the gateway's dashboard.
- **Your own data:** Merchello removes the `ExtendedData` values that it stored about the customer, and the email addresses, names, phone numbers and street addresses it knows. If your code stores other personal data there or in its own tables, remove it in a `CustomerErasedNotification` handler.
- **Automation run history:** with `Umbraco.Community.Merchello.Automate`, runs keep copies of order and customer data until their retention time is over. Merchello cannot delete them. The checklist after an erasure reminds you. A hard delete has no checklist, so keep the [retention time](../automation/index.md#4-personal-data-in-run-history) short.
- **Email pickup folder:** if Umbraco writes emails to a folder on disk (`Umbraco:CMS:Global:Smtp:PickupDirectoryLocation`), clean that folder yourself.
- **Short names in free text:** Merchello removes a name where it is a word of its own, so erasing "Ali" does not change "Alipay". A nickname or another spelling in a note stays. IDs, references, statuses and dates are not changed, unless they hold the email address, the full name or the phone number.
- **Tracking numbers** stay on shipments.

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
- **Optional double opt-in (off by default):** Stores that do not need double opt-in keep standard single opt-in with zero extra friction (`Checkout.RequireMarketingDoubleOptIn = false`). Merchants operating in stricter jurisdictions (e.g., DACH / GDPR double-opt-in markets) can enable **Require Marketing Double Opt-In** under **Merchello → Configuration → Store Settings → Checkout**:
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

A customer keeps one cart per store: when both customers have a cart in the same store, the cart of the merged customer is removed, and the preview says so. Quotes (baskets behind the payment link of a draft order) are always kept, so their payment links keep working.

The kept customer also takes over the account of the merged customer when it has none itself. The orders of both customers then appear in that account, even when the account holder has not [confirmed the email address](../storefront/drop-in-widgets.md#orders-placed-without-signing-in). Merge only when you know that both are the same person. The preview warns about this.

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
  - `memberKeyStrategy`: `KeepTarget`, `TakeSource`, or `Clear` (unlinks both member accounts). Required when both source and target have distinct `MemberKey`s; otherwise returns `409 Conflict`.
  - `marketingStrategy`: `OptInIfEither` (default), `KeepTarget`, or `TakeSource`. With `OptInIfEither` an opt-out still counts when it is newer than the opt-in on the other record. A merge that changes the preference is written to the audit trail.
  - `accountTermsStrategy`: `KeepTarget` (default) or `TakeSource`.
  - `notesStrategy`: `AppendSource` (default), `KeepTarget`, or `TakeSource`.
  - `reSignDownloadLinks`: when `true` (default), re-signs transferred digital `DownloadLink` HMAC tokens via `DownloadLinkFactory.ReSignToken()` so the target customer can continue downloading previously purchased digital files seamlessly.
- **Unique-index deduplication:** Deduplicates overlapping `SavedPaymentMethod` rows and `CustomerSegmentMember` memberships before reassigning rows and deleting the source customer inside a single transaction.
- **Notifications & Webhooks:** Publishes cancelable `CustomersMergingNotification` and `CustomersMergedNotification`, which triggers the **`customer.merged`** outbound webhook topic.

## Related Topics

- [Customers & Segments](./customer-management.md)
- [Permissions & Roles (RBAC)](../store-configuration/permissions-and-rbac.md)
- [Outbound Webhooks](../webhooks/webhooks-overview.md)
- [Notification System](../notifications/notification-system.md)
- [Admin API Overview](../api/admin-api.md)
