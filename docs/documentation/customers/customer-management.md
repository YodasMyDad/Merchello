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

During checkout, [`ICustomerService.GetOrCreateByEmailAsync()`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Customers/Services/Interfaces/ICustomerService.cs#L61) looks up the normalized lowercase billing email:

- **Existing customer:** links the new invoice, backfills `FirstName`/`LastName` from `BillingAddress.Name` if empty, and updates `AcceptsMarketing` only when an explicit marketing preference is submitted (respecting both opt-in and explicit opt-out, while preserving existing consent when omitted on non-consent flows such as sign-in, manual/draft orders, or express checkout without a checkbox). Also stamps `AcceptsMarketingUpdatedAtUtc`, `MarketingConsentSource`, and `MarketingOptInLevel`.
- **New customer:** creates a record from the billing email and address so guest checkout works out of the box. When **Require Marketing Double Opt-In** (`Checkout.RequireMarketingDoubleOptIn`, default `false`) is enabled in **Merchello > Store Settings > Checkout**, storefront opt-ins stay in `PendingConfirmation` (`AcceptsMarketing = false`) until confirmed via the signed email link (`/marketing/confirm`).

Merchello `Customer` (buyer record: invoices, tags, segments, saved payment methods, B2B terms) and Umbraco `Member` (site login) are separate entities. Link them optionally via `Customer.MemberKey` to power logged-in order history and saved payment methods.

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

Manage customer records in **Merchello > Customers** or via `/umbraco/api/v1/customers`:

- **Manual creation & editing:** Create customers (`POST /umbraco/api/v1/customers`) or update contact details, **Preferred language / culture** (`PreferredCulture`), `Tags`, `IsFlagged`, `AcceptsMarketing` (with read-only consent audit metadata showing opt-in level, source, and UTC update timestamp), `Notes`, and `MemberKey` links (`PUT /umbraco/api/v1/customers/{id}`).
- **Saved addresses CRUD:** Add, edit, set default, and delete customer billing/shipping addresses directly inside the Backoffice Edit Customer modal (`POST`/`PUT`/`DELETE /umbraco/api/v1/customers/{id}/addresses`) with populated Country and Region/State dropdowns.
- **B2B account terms & tax exemptions:** Configure `HasAccountTerms`, `PaymentTermsDays`, soft `CreditLimit` warnings (orders still proceed if exceeded), and B2B tax exemption flags (`TaxExempt`, `TaxExemptionNumber` forwarded to tax providers during checkout and invoicing; see [Tax Overview](../tax/tax-overview.md#customer-tax-exemptions)).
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

Rules target fields from [`SegmentCriteriaField.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Customers/Models/SegmentCriteriaField.cs):

| Category | Fields |
| --- | --- |
| Order metrics | `OrderCount`, `TotalSpend`, `AverageOrderValue`, `FirstOrderDate`, `LastOrderDate`, `DaysSinceLastOrder` |
| Customer properties | `DateCreated`, `Email`, `Country` |
| Custom | `Tag` |

Rules combine via `SegmentMatchMode` (`All` = AND, `Any` = OR) and `SegmentCriteriaOperator` (`Equals`, `NotEquals`, `GreaterThan`, `GreaterThanOrEqual`, `LessThan`, `LessThanOrEqual`, `Between`, `Contains`, `NotContains`, `StartsWith`, `EndsWith`, `IsEmpty`, `IsNotEmpty`). Only `IsActive = true` segments evaluate; built-in `IsSystemSegment = true` segments cannot be deleted.

### Storefront Discount Evaluation

No storefront segment API calls are needed. When a discount uses `DiscountEligibilityType.CustomerSegments` ([Segment Targeting](../discounts/discounts-overview.md#segment-targeting)), the discount engine checks [`ICustomerSegmentService.IsCustomerInSegmentAsync(segmentId, customerId, ct)`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Customers/Services/Interfaces/ICustomerSegmentService.cs#L76), handling both manual DB checks and automated criteria evaluation transparently.

## Related Topics

- [GDPR, Privacy & Customer Merging](gdpr-and-privacy.md): DSAR exports, Right-to-Erasure anonymization, merging, and hardened deletion
- [Discounts Overview](../discounts/discounts-overview.md): segment-restricted discount eligibility (`DiscountEligibilityType`)
- [Checkout Flow](../checkout/checkout-flow.md): where `GetOrCreateByEmailAsync()` runs during checkout
- [Services and APIs Catalog](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/services-and-apis.md): customer and segment services and Admin API routes
