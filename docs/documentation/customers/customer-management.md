---
description: How Merchello creates and matches customers at checkout, links Umbraco members, and manages B2B account terms and tags.
---

# Customer Management

Merchello creates and matches customers automatically at checkout—no storefront registration code is required.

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

- **Existing customer:** links the new invoice, backfills `FirstName`/`LastName` from `BillingAddress.Name` if empty, and ratchets `AcceptsMarketing` upward (`false → true` only; never downgrades).
- **New customer:** creates a record from the billing email and address so guest checkout works out of the box.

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

!!! warning "Keep storefront controllers read-only"
    Mutation methods (`CreateAsync`, `UpdateAsync`, `DeleteAsync`, tag/account updates) return `CrudResult<T>` and belong in backoffice workflows (`/umbraco/api/v1/customers*`), not public storefront controllers.

## Backoffice Capabilities

Manage customer records, `Tags`, `IsFlagged`, `AcceptsMarketing`, B2B account terms (`HasAccountTerms`, `PaymentTermsDays`), and soft `CreditLimit` warnings (orders still proceed if exceeded) via the backoffice or `/umbraco/api/v1/customers`.

## Related Topics

- [Customer Segments](customer-segments.md) — manual and criteria-based groups for discount targeting
- [Discounts Overview](../discounts/discounts-overview.md) — segment-restricted discount eligibility
- [Checkout Flow](../checkout/checkout-flow.md) — where `GetOrCreateByEmailAsync()` runs during checkout
