---
description: Group customers into manual or automated criteria-based segments to target Merchello discounts and promotions.
---

# Customer Segments

Customer Segments group buyers in the backoffice to target discounts and promotions ([`CustomerSegmentType.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Customers/Models/CustomerSegmentType.cs)):

- **Manual:** explicit membership stored in `CustomerSegmentMember` and managed by backoffice users.
- **Automated:** dynamic membership evaluated on the fly from JSON criteria rules—no membership table is persisted.

## Criteria Fields (Automated Segments)

Rules target fields from [`SegmentCriteriaField.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Customers/Models/SegmentCriteriaField.cs):

| Category | Fields |
| --- | --- |
| Order metrics | `OrderCount`, `TotalSpend`, `AverageOrderValue`, `FirstOrderDate`, `LastOrderDate`, `DaysSinceLastOrder` |
| Customer properties | `DateCreated`, `Email`, `Country` |
| Custom | `Tag` |

Rules combine via `SegmentMatchMode` (`All` = AND, `Any` = OR) and `SegmentCriteriaOperator` (`Equals`, `NotEquals`, `GreaterThan`, `GreaterThanOrEqual`, `LessThan`, `LessThanOrEqual`, `Between`, `Contains`, `NotContains`, `StartsWith`, `EndsWith`, `IsEmpty`, `IsNotEmpty`). Only `IsActive = true` segments evaluate; built-in `IsSystemSegment = true` segments cannot be deleted.

## Manual vs Automated

| Aspect | Manual | Automated |
| --- | --- | --- |
| Membership changes | Explicit via backoffice / `/umbraco/api/v1/customer-segments/{id}/members` | Automatic as customer metrics/properties change |
| Persistence | Persisted in `CustomerSegmentMember` | Evaluated per request against customer aggregates |
| Best for | Curated VIP lists, B2B account groups | Spend/recency tiers, tag- or country-based rules |

## Storefront Impact

No storefront segment API calls are needed. When a discount uses `DiscountEligibilityType.CustomerSegments` ([Segment Targeting](../discounts/discounts-overview.md#segment-targeting)), the discount engine checks [`ICustomerSegmentService.IsCustomerInSegmentAsync(segmentId, customerId, ct)`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Customers/Services/Interfaces/ICustomerSegmentService.cs#L76)—which handles both manual DB checks and automated criteria evaluation transparently.

## Next Steps

- [Customer Management](customer-management.md) — customer auto-creation and Umbraco Member linking
- [Discounts Overview](../discounts/discounts-overview.md) — how segments gate `DiscountEligibilityType`
- [Services and APIs Catalog](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/services-and-apis.md) — customer and segment services and Admin API routes
