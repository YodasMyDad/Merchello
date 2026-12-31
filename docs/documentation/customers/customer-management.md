---
description: How Merchello creates and matches customers at checkout, links Umbraco members, manages B2B account terms and tags, and groups buyers into manual or automated segments.
---

# Customers & Segments

Merchello creates and matches customers automatically at checkout (no storefront registration code required) and groups buyers into manual or criteria-driven segments for targeted promotions.

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/customers</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello Customers Directory](../assets/screenshots/backoffice-customers.png){ loading=lazy }

<figcaption><strong>Customer Directory:</strong> Search customers by name or email, inspect order counts, open customer statements, and manage B2B account terms.</figcaption>
</figure>

## Checkout Auto-Creation and Member Linking

During checkout, [`ICustomerService.GetOrCreateByEmailAsync()`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Customers/Services/Interfaces/ICustomerService.cs) looks up the normalized lowercase billing email:

- **Existing customer:** links the new invoice, backfills `FirstName`/`LastName` from `BillingAddress.Name` if empty, and updates `AcceptsMarketing` only when an explicit marketing preference is submitted (respecting both opt-in and explicit opt-out, while preserving existing consent when omitted on non-consent flows such as sign-in, manual/draft orders, or express checkout without a checkbox). Also stamps `AcceptsMarketingUpdatedAtUtc`, `MarketingConsentSource`, and `MarketingOptInLevel`.
- **Signed-in member:** the order goes to the customer linked to that login, even when the member types a different email at checkout. Their tax exemption still applies.
- **New customer:** creates a record from the billing email and address so guest checkout works out of the box. When **Require Marketing Double Opt-In** (`Checkout.RequireMarketingDoubleOptIn`, default `false`) is enabled in **Merchello → Configuration → Store Settings → Checkout**, storefront opt-ins stay in `PendingConfirmation` (`AcceptsMarketing = false`) until confirmed via the signed email link (`/marketing/confirm`).

Merchello `Customer` (buyer record: invoices, tags, segments, saved payment methods, B2B terms) and Umbraco `Member` (site login) are separate entities. Link them optionally via `Customer.MemberKey` to power logged-in order history and saved payment methods.

!!! warning "Guest-to-Member auto-linking security invariant"
    Unverified checkout account creation or sign-in **never** auto-links an unlinked guest `Customer` that already has prior history or privileged attributes (non-deleted invoices, saved addresses, saved payment methods, subscriptions, or `TaxExempt` status), enforced fail-closed via `ICustomerService.HasCustomerHistoryAsync(customerId, ct)`. Inside checkout member creation, Merchello uses `ICustomerService.HasCustomerHistoryOutsideCheckoutAsync(customerId, checkoutBasketId, ct)`, which ignores only the current basket's own unpaid, payment-free invoice (created when an embedded payment form loads) while still blocking auto-linking if any other invoice or any payment record exists. To let migrated or historical guest shoppers claim an existing record safely, send a signed single-use **Account Activation Invite** below. A returning guest who asks for an account at checkout gets that invite by email automatically.

## Storefront Lookup

Inject [`ICustomerService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Customers/Services/Interfaces/ICustomerService.cs) in storefront controllers or view components:

```csharp
public class AccountController(ICustomerService customerService)
{
    public async Task<IActionResult> OrderHistory(Guid memberKey, CancellationToken ct)
    {
        var customer = await customerService.GetByMemberKeyAsync(memberKey, ct);
        return customer is null ? NotFound() : View(customer);
    }
}
```

| Method | Purpose |
| --- | --- |
| `GetByEmailAsync(email)` | Lookup by email address |
| `GetByMemberKeyAsync(memberKey)` | Lookup linked to an Umbraco Member |
| `GetByIdAsync(customerId)` | Lookup by Merchello customer ID |
| `GetOrCreateByEmailAsync(parameters)` | Checkout lookup-or-create (called by checkout pipeline; avoid calling directly from storefront views) |
| `ConfirmMarketingOptInAsync(token)` | Validates a 7-day signed double-opt-in token and activates `AcceptsMarketing = true` (`ConfirmedOptIn`) |

!!! warning "Keep storefront controllers read-only"
    Mutation methods (`CreateAsync`, `UpdateAsync`, `DeleteAsync`, tag/account updates) return `CrudResult<T>` and belong in backoffice workflows (`/umbraco/api/v1/customers*`), not public storefront controllers.

## Backoffice Capabilities

Manage customer records in **Merchello → Sales → Customers** or via `/umbraco/api/v1/customers`:

- **Customers list cockpit:** Inspect **Lifetime spend (LTV)**, **Location**, **Marketing status**, **Tags**, **Account terms / Tax exempt**, **Orders**, and **Created** columns; sort by Name, Email, Orders, Lifetime spend, or Created; filter by Marketing status, Tag, Segment, Country, Flagged, Tax exempt, Account terms, **Member account** (`Linked account` / `No account` via `hasMemberAccount`), and Anonymised status; and execute built-in bulk actions (bulk add/remove tags, bulk add/remove manual segment membership, **Send activation invites**, and formula-safe CSV export of selected or filtered rows via `POST /umbraco/api/v1/customers/export`).
- **Migrated Customer Account Activation:** Invite unlinked or migrated customers to set a password and securely claim their imported `Customer` record and order history via **Send activation invites** in **Merchello → Sales → Customers**, the bulk selection bar, Customer Detail (**Linked member** panel), or **Merchello → Catalog & Marketing → Import & Export → Store Migration Studio** (`GET /umbraco/api/v1/customers/account-activation/summary`, `POST /umbraco/api/v1/customers/account-activation/send`, `POST /umbraco/api/v1/customers/{id}/send-account-activation`):
  - **Signed single-use invites & email:** Issues ASP.NET Data Protection-signed tokens (`Merchello.CustomerAccountActivation.v1`) backed by a single-use SHA-256 nonce hash (resending supersedes prior links), defaulting to **`7` days** expiry (configurable **`1–30` days**). Delivered via the `customer.account_activation` topic and built-in starter template **`CustomerAccountActivation.cshtml`**.
  - **Batch caps:** Explicit selection accepts up to **`200`** customers per request (`MaxExplicitCustomerBatchSize`); segment or store-wide waves send up to **`500`** eligible customers per run (`MaxWaveBatchSize`, returning `hasMoreEligible` for subsequent waves).
  - **Storefront redemption & protections:** Rendered by `CustomerAccountActivationController` using the `Checkout/ActivateAccount.cshtml` view (`<merchello-account-activation>`) at `/account/activate` (and store-prefixed `/{storePrefix}/account/activate`). `GET` performs read-only token validation without consuming the nonce (safe for email link scanners), `POST` enforces `[ValidateAntiForgeryToken]` and password complexity checks before creating/linking the Umbraco Member, both responses send `Cache-Control: no-store` and `Referrer-Policy: no-referrer`, and per-IP rate limits enforce **`20`/min on `GET`** (`account-activate-page:{ip}`) and **`10`/min on `POST`** (`account-activate-submit:{ip}`), with full GDPR DSAR/erasure hygiene and zero weakening of `HasCustomerHistoryAsync`. The new member has Umbraco's `EmailConfirmed`, because the link was sent to that address.
- **Unified Customer Detail workspace:** Click any customer row to open the routable Customer Detail workspace (`edit/customers/customer/:id`, backed by `GET /umbraco/api/v1/customers/{id}/detail` and `ICustomerProfileService`) organized into three tabs:
  - **Profile & orders:** Lifetime spend (LTV), Average Order Value (AOV), order count, outstanding balance & store credit KPIs, paginated order history table, full Saved Addresses CRUD (`POST`/`PUT`/`DELETE /umbraco/api/v1/customers/{id}/addresses` with Country + Region dropdowns), internal notes, tags, active segments, and editable contact, **Preferred language / culture** (`PreferredCulture`), marketing consent (with pending double-opt-in resend/cancel), `IsFlagged`, B2B account terms (`HasAccountTerms`, `PaymentTermsDays`, soft `CreditLimit`, [counted per store](../orders/statements.md#credit-limit)), tax exemption (`TaxExempt`, `TaxExemptionNumber`), and the **Privacy & lifecycle** sidebar card (DSAR, Anonymise/Erase, Merge).
  - **Billing & commerce:** Vaulted saved payment methods (with provider revocation via `DELETE /umbraco/api/v1/customers/{id}/payment-methods/{paymentMethodId}`, requiring `Merchello.Customers.Erase`), gift cards & store credit balances (masked codes only), subscriptions, and abandoned checkouts.
  - **Emails & consent:** Marketing consent audit history (`AuditTrailEntries` with `Source == "MarketingConsent"`) and exact-match outbound email delivery log.
- **Customer merging & GDPR privacy:** Deduplicate guest/member accounts with atomic merging, download GDPR DSAR data packages, delete zero-history customers, or execute Right-to-Erasure PII anonymization while preserving financial/tax records. See [GDPR, Privacy & Customer Merging](gdpr-and-privacy.md).

## Customer Segments

Customer Segments group buyers in the backoffice to target discounts and promotions ([`CustomerSegmentType.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Customers/Models/CustomerSegmentType.cs)):

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/customers/segments</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello Customer Segments Workspace](../assets/screenshots/backoffice-segments.png){ loading=lazy }

<figcaption><strong>Manual &amp; Automated Segments:</strong> Combine criteria-driven segments like <em>High Spenders</em> with hand-curated <em>VIP Customers</em> lists to gate targeted discounts.</figcaption>
</figure>

| Aspect | Manual | Automated |
| --- | --- | --- |
| Membership changes | Explicit via backoffice / `/umbraco/api/v1/customer-segments/{id}/members` | Automatic as customer metrics/properties change |
| Persistence | Persisted in `CustomerSegmentMember` | Evaluated on the fly from JSON criteria rules against customer aggregates |
| Best for | Curated VIP lists, B2B account groups | Spend/recency tiers, tag- or country-based rules |

### Criteria Fields (Automated Segments)

Rules target 24 fields from [`SegmentCriteriaField.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Customers/Models/SegmentCriteriaField.cs) with rich backoffice editors (populated Country/Collection/Culture/Currency dropdowns, Tag & Channel autocomplete, Yes/No boolean selectors, and zero-GUID Product Picker):

| Category | Fields |
| --- | --- |
| Order metrics & context | `OrderCount`, `TotalSpend`, `AverageOrderValue`, `FirstOrderDate`, `LastOrderDate`, `DaysSinceLastOrder`, `OrderCurrency`, `OrderChannel` |
| Purchase history | `PurchasedProduct`, `PurchasedSku`, `PurchasedCollection` |
| Customer profile & B2B | `DateCreated`, `Email`, `CountryCode` *(replaces legacy `Country` text field, which stays supported for existing segments)*, `Tag`, `PreferredCulture`, `IsRegisteredMember`, `TaxExempt`, `HasAccountTerms`, `IsFlagged` |
| Engagement | `AcceptsMarketing`, `HasActiveSubscription`, `HasAbandonedCheckout` |

Rules combine via `SegmentMatchMode` (`All` = AND, `Any` = OR) and `SegmentCriteriaOperator` (`Equals`, `NotEquals`, `GreaterThan`, `GreaterThanOrEqual`, `LessThan`, `LessThanOrEqual`, `Between`, `Contains`, `NotContains`, `StartsWith`, `EndsWith`, `IsEmpty`, `IsNotEmpty`). Automated segments support **live pre-save preview** (`POST /umbraco/api/v1/customer-segments/preview`) with KPI statistics and clickable customer profile rows before saving, plus **1-click CSV export** (`GET /umbraco/api/v1/customer-segments/{id}/export`) from both the Segments list and Segment Detail header for ESP or CRM sync. Only `IsActive = true` segments evaluate; built-in `IsSystemSegment = true` segments cannot be deleted.

### Storefront Discount Evaluation

No storefront segment API calls are needed. When a discount uses `DiscountEligibilityType.CustomerSegments` ([Segment Targeting](../discounts/discounts-overview.md#segment-targeting)), the discount engine checks [`ICustomerSegmentService.IsCustomerInSegmentAsync(segmentId, customerId, ct)`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Customers/Services/Interfaces/ICustomerSegmentService.cs), handling both manual DB checks and automated criteria evaluation transparently.

## Related Topics

- [GDPR, Privacy & Customer Merging](gdpr-and-privacy.md): DSAR exports, Right-to-Erasure anonymization, merging, and hardened deletion
- [Discounts Overview](../discounts/discounts-overview.md): segment-restricted discount eligibility (`DiscountEligibilityType`)
- [Checkout Flow](../checkout/checkout-flow.md): where `GetOrCreateByEmailAsync()` runs during checkout
- [Services and APIs Catalog](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/services-and-apis.md): customer and segment services and Admin API routes
