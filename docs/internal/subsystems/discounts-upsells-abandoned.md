# Discounts, Upsells & Abandoned Checkout Recovery

Code-verified internal reference for Merchello's promotional, recommendation, and cart-recovery subsystems. See [architecture.md](../architecture.md), [services-and-apis.md](../services-and-apis.md), and [events-jobs-caching.md](../events-jobs-caching.md) for platform conventions; public guides live in [discounts-overview.md](../../documentation/discounts/discounts-overview.md), [upsells-overview.md](../../documentation/upsells/upsells-overview.md), [abandoned-cart.md](../../documentation/checkout/abandoned-cart.md), and [google-auto-discount.md](../../documentation/advanced/google-auto-discount.md).

---

## 1. Discounts

### 1.1 Schema, Models & Lifecycle

Two tables only (rules and type configs are JSON columns on `Discount`, not separate tables):

| Table | Entity | Key Columns / Indexes |
| --- | --- | --- |
| `merchelloDiscounts` | `Discount` | `Code` (`MaxLength(50)`, unique filtered `[Code] IS NOT NULL`), `Status` (indexed), `(StartsAt, EndsAt)` (indexed), `Value`/`RequirementValue` `(18,4)`, `ApplyAfterTax`, `Priority` (default `1000`, lower = higher), `ShowInFeed`, `FeedPromotionName`, `Timezone` (display-only; runtime uses UTC), JSON columns `TargetRulesJson`, `EligibilityRulesJson`, `BuyXGetYConfigJson`, `FreeShippingConfigJson`. No `CurrentUsageCount` column. |
| `merchelloDiscountUsages` | `DiscountUsage` | `DiscountId` + `InvoiceId` (unique index, prevents duplicate per-invoice usage; cascade FKs to `Discount` and `Invoice`), `(DiscountId, CustomerId)` index, `Amount` `(18,4)`, `DateCreated`. |

- **Enums:** `DiscountCategory` (`AmountOffProducts`, `BuyXGetY`, `AmountOffOrder`, `FreeShipping`), `DiscountMethod` (`Code`, `Automatic`), `DiscountValueType` (`FixedAmount`, `Percentage`, `Free` in `Accounting/Models`), `DiscountStatus` (`Draft`, `Active`, `Scheduled`, `Expired`, `Disabled`), `DiscountRequirementType` (`None`, `MinimumPurchaseAmount`, `MinimumQuantity`), `DiscountTargetType` (`AllProducts`, `SpecificProducts`, `Collections`, `ProductFilters`, `ProductTypes`, `Suppliers`, `Warehouses`), `DiscountEligibilityType` (`AllCustomers`, `CustomerSegments`, `SpecificCustomers`), `FreeShippingCountryScope` (`AllCountries`, `SelectedCountries`, `ExcludedCountries`), `DiscountValidationErrorCode` (`NotFound`, `Inactive`, `NotStarted`, `Expired`, `UsageLimitReached`, `CustomerUsageLimitReached`, `CustomerNotEligible`, `MinimumRequirementNotMet`, `NoApplicableProducts`, `AlreadyApplied`, `CannotCombine`).
- **Creation & updates (`DiscountFactory`, `DiscountService`):** `Create()` normalizes `Code` via `Trim().ToUpperInvariant()`, sets `Scheduled` when `StartsAt > UtcNow` else `Active`. `GenerateUniqueCode(length = 8)` draws from `ABCDEFGHJKLMNPQRSTUVWXYZ23456789` (no `0/O/1/I`). `CreateAsync`/`UpdateAsync` verify all referenced target/eligibility entity IDs exist in DB; updating schedule fields recalculates `Status` unless `Disabled`. `QueryAsync` with `DiscountOrderBy.UsageCount` falls back to `DateCreated` (usage is not a column on `Discount`). All mutations publish cancelable CRUD + `DiscountStatusChangingNotification`/`DiscountStatusChangedNotification`.
- **Feed promotions:** `ShowInFeed` and `FeedPromotionName` (falls back to `Name`) are actively consumed by `GoogleProductFeedGenerator` (`src/Merchello.Core/ProductFeeds/Services/GoogleProductFeedGenerator.cs`) for Google Merchant Center promotions feeds (`GET /api/merchello/feeds/{slug}/promotions.xml`).
- **No `IDiscountProvider`:** All four categories are handled directly by `DiscountEngine` + `BuyXGetYCalculator`.

#### Discount `ExtendedData` Keys (`Constants.ExtendedDataKeys`)

| Scope | Keys |
| --- | --- |
| Promotional line items | `DiscountId` (distinguishes promotional from manual), `DiscountCode`, `DiscountName`, `DiscountCategory`, `ApplyAfterTax`, `DiscountValueType`, `DiscountValue` |
| Manual line items | `DiscountValueType`, `DiscountValue`, `VisibleToCustomer`, `Reason` |
| Google Auto Discount line items | `IsGoogleAutoDiscount` (`"true"`), `GoogleAutoDiscountOfferId`, `GoogleAutoDiscountCode` |
| Product matching metadata | `ProductRootId`, `ProductTypeId`, `SupplierId`, `WarehouseId`, `CollectionIds`, `FilterIds` |

### 1.2 Engine, Targeting, Combinability & `ApplyAfterTax`

- **`IDiscountEngine` (`DiscountEngine`):**
  - `ValidateDiscountAsync` checks in strict order: `Status == Active` -> `StartsAt`/`EndsAt` UTC window -> `TotalUsageLimit` -> `PerCustomerUsageLimit` -> eligibility rules -> minimum requirements -> target product presence (`AmountOffProducts`/`BuyXGetY`) -> `AppliedDiscountIds` duplicate guard.
  - `GetApplicableAutomaticDiscountsAsync(context)` loads all active automatic discounts via `IDiscountService.GetActiveAutomaticDiscountsAsync()` (no pagination truncation), validates, calculates, filters `TotalDiscountAmount > 0`, sorts by `Priority` asc.
  - `ApplyDiscountsAsync(discounts, lineItems, context)` is a **pure calculation** returning `ApplyDiscountsResult` (does not mutate `lineItems` or call `ILineItemService`); decrements `runningSubTotal` after each product/BOGO/order discount so subsequent percentage discounts apply to the adjusted subtotal.
  - Checkout UI input visibility: `MerchelloCheckoutController` checks `IDiscountService.HasActiveCodeDiscountsAsync()` (verifies active window AND remaining total usage limit before showing the promo code box).
- **Target matching (`DiscountTargetMatcher`):** Exclusions (`IsExclusion = true`) always win and run first. Empty rule list or exclusions-only without inclusions matches everything not excluded. `SpecificProducts` matches `ProductId` OR `ProductRootId`. In `CheckoutDiscountService.BuildDiscountContextAsync`, add-ons inherit parent metadata via `ParentLineItemId` (fallback `DependantLineItemSku`). **Strict shipping-context rule:** once `session.SelectedShippingOptions.Count > 0`, `WarehouseId`/`SupplierId` are resolved strictly from assigned shipping groups; unassigned items receive `null` instead of falling back to line-item metadata.
- **Eligibility & minimum requirements:** Eligibility rules use OR semantics; `CustomerSegments` checks `context.CustomerSegmentIds` first, then falls back to `ICustomerSegmentService.IsCustomerInSegmentAsync` when `CustomerId` is present. `MinimumPurchaseAmount` and `MinimumQuantity` are evaluated over **target-matching line items** (not the whole cart when target rules are defined).
- **Combinability (`CanCombine`, `FilterCombinableDiscounts`):** Strictly symmetric, both discounts must permit each other's category (`BuyXGetY` shares the `ProductDiscounts` flag). `FilterCombinableDiscounts` sorts by `Priority` asc and greedily keeps each discount that combines with **every** already-selected discount.
- **`ApplyAfterTax` reverse-calculation (`DiscountEngine`):**
  ```csharp
  // AmountOffProducts (per unit): taxMultiplier = item.IsTaxable && item.TaxRate > 0 ? 1 + item.TaxRate / 100m : 1m
  var grossUnit = Round(item.UnitPrice * taxMultiplier);
  var grossDiscount = isPercent ? Round(grossUnit * (discount.Value / 100m)) : Math.Min(discount.Value, grossUnit);
  var preTaxDiscountPerUnit = Math.Min(Round(grossDiscount / taxMultiplier), item.UnitPrice);
  // AmountOffOrder: computes afterTaxDiscount on gross line sum, allocates proportionally across lines
  // (remainder on final line), divides each line by its own taxMultiplier, and caps at LineTotal & context.SubTotal.
  ```
- **`FreeShipping` (`CalculateFreeShipping`):** Null config waives full `ShippingTotal`. Otherwise enforces `CountryScope` (`SelectedCountries` / `ExcludedCountries`), requires **every** selected shipping group (`context.SelectedShippingOptionIds`, fallback `SelectedShippingOptionId`) to be in `AllowedShippingOptionIds` when configured, and rejects when `ExcludeRatesOverAmount && ShippingTotal > ExcludeRatesOverValue`.

### 1.3 `BuyXGetYCalculator` Mechanics

- Resolves `Buy` and `Get` pools via `DiscountTargetMatcher` (`AllProducts` -> empty rules).
- `triggersEarned = floor(buyQty / BuyTriggerValue)` (`MinimumQuantity`) or `floor(buyLineTotal / BuyTriggerValue)` (`MinimumPurchaseAmount`). Max discountable units = `triggersEarned * GetQuantity`, capped by `PerOrderUsageLimit * GetQuantity`.
- **Buy/Get overlap (`MinimumQuantity` and `MinimumPurchaseAmount`):** A single unit cannot satisfy both Buy and Get. Both quantity-based and spend-based triggers reserve the qualifying Buy units first so items cannot self-qualify for both Buy and Get:
  1. Zero-price items (`UnitPrice == 0`) are always consumed for Buy first (they are skipped during Get discounting).
  2. For `SelectionMethod.Cheapest`: expensive non-zero items are consumed for Buy first, preserving cheapest items to discount.
  3. For `SelectionMethod.MostExpensive`: cheap non-zero items are consumed for Buy first, preserving most expensive items to discount.

### 1.4 Checkout Orchestration, Usage Limits & Status Job

- **`CheckoutDiscountService` (`src/Merchello.Core/Checkout/Services/CheckoutDiscountService.cs`):**
  - Rate limit on code application: key `discount-code-attempts:{basketId}`, **5 attempts/min** via `IRateLimiter`.
  - `RefreshPromotionalDiscountsAsync` (also delegated by `RefreshAutomaticDiscountsAsync`): snapshots persisted code discounts (`ExtendedData["DiscountCode"]` + `DiscountId`), strips all promotional discount line items (preserving manual discounts and Google auto discounts), recalculates basket, revalidates codes + active automatic discounts, resolves conflicts via `FilterCombinableDiscounts`, reapplies in priority order with running subtotal, and emits warning messages for invalidated or non-combinable codes. Invoked on basket add/remove/quantity/address/shipping/init and order creation.
  - Line items are added via `ILineItemService.AddDiscountLineItem` using `DiscountValueType.FixedAmount` for the computed monetary amount (linked by `LinkedSku` for `AmountOffProducts`/`BuyXGetY`, order-level otherwise), storing `DiscountId`, `DiscountCode`, `DiscountName`, `DiscountCategory`, `ApplyAfterTax`, original `DiscountValueType`, and `DiscountValue` in `ExtendedData`. Presence of `DiscountId` distinguishes promotional from manual discounts.
  - Publishes `DiscountCodeApplyingNotification` (cancelable), `DiscountCodeAppliedNotification`, `DiscountCodeRemovedNotification`.
- **Race-safe usage enforcement (`IDiscountService.TryRecordUsageAsync`):** Inside an `EFCoreScope`, verifies no duplicate `(DiscountId, InvoiceId)`, checks `TotalUsageLimit` and `PerCustomerUsageLimit` counts against `merchelloDiscountUsages`, inserts `DiscountUsage`, and catches unique-constraint `DbUpdateException` returning `false`.
  - `InvoiceService.CreateOrderFromBasketAsync` calls `TryRecordUsageAsync` with **soft enforcement** (logs warning and still creates the order if a race exceeded the limit).
  - `InvoiceEditService.EditInvoiceAsync` syncs edits via `RemoveUsageAsync` and `TryRecordUsageAsync`.
  - `InvoiceService.ApplyPromotionalDiscountAsync` (`POST /umbraco/api/v1/orders/{invoiceId}/apply-discount`) routes through `IDiscountEngine` + `IDiscountService.TryRecordUsageAsync` so invoice-level promotional discounts obey target rules, BXGY, multi-currency conversion, and usage limits consistently with checkout. Note that `GetUsageCountAsync` counts `merchelloDiscountUsages`, whereas `GetPerformanceAsync` and `GetUsageSummaryAsync` aggregate `LineItems` (`LineItemType.Discount` with `ExtendedData["DiscountId"]`) on non-deleted, non-cancelled invoices.
- **`DiscountStatusJob` (`src/Merchello.Core/Discounts/Services/DiscountStatusJob.cs`):** `BackgroundService` gated by `HostedServiceRuntimeGate` (30s startup delay, 1m `PeriodicTimer`, skips during `ISeedDataInstallationState.IsInstalling` or DB-not-ready, SQLite lock retry). Transitions `Active -> Expired` (`EndsAt < now`) and `Scheduled -> Active` (`StartsAt <= now`); publishes cancelable `DiscountStatusChangingNotification` inside scope and `DiscountStatusChangedNotification` after `scope.Complete()`.

### 1.5 Google Auto Discounts

- **Middleware (`GoogleAutoDiscountMiddleware`, registered via `MerchelloStartupFilter` -> `app.UseGoogleAutoDiscount()`):** Intercepts `GET` requests with `?pv2=<JWT>`, iterates enabled feed merchant IDs (`IProductFeedService.GetAutoDiscountMerchantIdsAsync`), and validates via `IGoogleAutoDiscountService.ValidateAndParseAsync`: verifies `m` == merchantId, `exp > UtcNow`, ES256 signature (P1363 64-byte or DER) against JWK/PEM cached 24h (`merchello:google-auto-discount:public-key`) from `ProductFeedSettings.GoogleAutoDiscountPublicKeyUrl` (default `https://www.gstatic.com/shopping/merchant/auto_discount/signing_key.json`), and extracts `p` (price), `dp` (percent), `dc` (code), `c` (currency), `o` (offerId).
- Encrypts `GoogleAutoDiscountActiveDto` via ASP.NET DataProtection (`Purpose = "MerchelloGoogleAutoDiscount"`) into `merchello_gad` cookie via `StorefrontCookieHelper` (defaults: `HttpOnly`, `Secure`, `SameSite=Lax`, `IsEssential`; respects `Merchello:Cookies` `SameSite`/`Domain`/`Path`), clamps `PageExpiryUtc = min(now + 30m, exp)` and `CheckoutExpiryUtc = min(now + 48h, exp)`, sets `HttpContext.Items["MerchelloGoogleAutoDiscount"]`, and 302-redirects stripping `pv2`.
- `StorefrontApiController.AddToBasket` auto-applies via `CheckoutDiscountService.ApplyGoogleAutoDiscountAsync` when `CheckoutExpiryUtc > now` and `OfferId == ProductId`; deduplicates existing `IsGoogleAutoDiscount` line for the same SKU and tags `IsGoogleAutoDiscount`, `GoogleAutoDiscountOfferId`, `GoogleAutoDiscountCode`.

### 1.6 Discount API Routes

| Controller / Base | Routes |
| --- | --- |
| `DiscountsApiController` (`/umbraco/api/v1`) | `GET/POST discounts`, `GET/PUT/DELETE discounts/{id}`, `POST/PUT discounts/{id}/activate`, `POST/PUT discounts/{id}/deactivate`, `GET discounts/generate-code`, `GET discounts/validate-code` & `GET discounts/check-code` (`{ isAvailable, available }`), `GET discounts/{id}/performance`, `GET discounts/usage-report` |
| `CheckoutApiController` (`/api/merchello/checkout`) | `POST discount/apply`, `DELETE discount/{discountId}` |
| `OrdersApiController` (`/umbraco/api/v1`) | `POST orders/preview-discount`, `POST orders/{invoiceId}/apply-discount` |
| `ProductFeedsPublicController` (`/api/merchello/feeds`) | `GET {slug}/promotions.xml`, `GET auto-discount/active` (204 when inactive) |

---

## 2. Upsells

### 2.1 Schema, Settings, Enums & Rule Lifecycle

- **Tables:** `merchelloUpsellRules` (`UpsellRule`: `Status`, `(StartsAt, EndsAt)` indexes; `Priority` default `1000`, `MaxProducts` default `4`, `SuppressIfInCart` default `true`, `DisplayLocation`, `CheckoutMode`, `DefaultChecked`, `AutoAddToBasket`, JSON columns `TriggerRulesJson`, `RecommendationRulesJson`, `EligibilityRulesJson`, `DisplayStylesJson`) and `merchelloUpsellEvents` (`UpsellEvent`: cascade FK to `UpsellRule`; indexes on `UpsellRuleId`, `(UpsellRuleId, EventType)`, `DateCreated`; `Amount` `(18,4)`).
- **Config (`UpsellSettings`, section `Merchello:Upsells`):** `MaxSuggestionsPerLocation = 3`, `CacheDurationSeconds = 300`, `EventRetentionDays = 90`, `EnablePostPurchase = true`, `PostPurchaseFulfillmentHoldMinutes = 5`. (No `Enabled` or `PostPurchaseTimeoutSeconds` property.)
- **Enums & serialization:** `UpsellDisplayLocation` (`[Flags]`: `None=0, Checkout=1, Basket=2, ProductPage=4, Email=8, Confirmation=16, All=31`) intentionally serializes as an **integer** (no `JsonStringEnumConverter`) for frontend bitwise checks; all other upsell enums serialize as strings (`CheckoutUpsellMode`: `Inline`, `Interstitial`, `OrderBump`, `PostPurchase`; `UpsellSortBy`: `BestSeller`, `PriceLowToHigh`, `PriceHighToLow`, `Name`, `DateAdded`, `Random`; `UpsellTriggerType`: `ProductTypes`, `ProductFilters`, `Collections`, `SpecificProducts`, `Suppliers`, `MinimumCartValue`, `MaximumCartValue`, `CartValueBetween`). Cart value thresholds store JSON in `TriggerIds` (`{"value": 100}` or `{"min": 80, "max": 100}`).
- **Lifecycle & caching:** `UpsellFactory.Create` sets `Scheduled` if `StartsAt > now`, else **`Draft`** (never auto-`Active`; activation is explicit via `UpsellService.ActivateAsync`, which resolves `Scheduled` vs `Active`). `UpdateAsync` validates `EndsAt >= StartsAt` and never mutates `Status`. `UpsellService.GetActiveUpsellRulesAsync` caches active rules in `ICacheService` (distributed-invalidatable under `"merchello:upsells:active"`, tag `"merchello:upsells"`, fallback `IMemoryCache`) for `CacheDurationSeconds` and invalidates on any CRUD/status change.
- **Per-surface styling (`UpsellDisplayStyles`):** Optional style overrides across 7 surfaces (`CheckoutInline`, `CheckoutInterstitial`, `PostPurchase`, `Basket`, `ProductPage`, `Email`, `Confirmation`) x 12 element slots; sanitized on create/update by `UpsellDisplayStylesSanitizer` (regex-whitelisted hex/rgb/hsl/named colors, allowed border styles, `BorderWidth` 0–12, `BorderRadius` 0–64).

#### Checkout Display Modes (`CheckoutUpsellMode`)

| Mode | Evaluated Location | Runtime Behavior |
| --- | --- | --- |
| `Inline` (default) | `Checkout` | Collapsible banner above checkout form (Light-DOM Lit `<merchello-checkout>` / `checkout-app.js`) |
| `Interstitial` | `Checkout` | Replaces checkout left column until dismissed (`shouldShowInterstitial()`) |
| `OrderBump` | `Checkout` | Inline checkbox in checkout form; `DefaultChecked = true` renders pre-checked (opt-out) |
| `PostPurchase` | `Confirmation` | One-click post-payment page (`/checkout/post-purchase/{invoiceId}`, `PostPurchase.cshtml` + `post-purchase.js`); requires vaulted payments |

### 2.2 `UpsellEngine` Evaluation Pipeline

Entry points: `GetSuggestionsAsync`, `GetSuggestionsForLocationAsync`, `GetSuggestionsForInvoiceAsync` (`Location = Email`, uses `1 / invoice.PricingExchangeRate` and absolute URLs), `GetSuggestionsForProductAsync` (synthetic single-item context at `ProductPage`). Line-item enrichment runs through `UpsellContextBuilder` (loads variants via `IProductService.GetVariantsByIds`; resolves `SupplierId` from first `ProductRootWarehouse` by `PriorityOrder` with a supplier, fallback `ProductWarehouse`).

1. Load cached active rules matching `DisplayLocation` bitmask; filter by schedule (`StartsAt <= now < EndsAt`) and eligibility (OR across `AllCustomers`, `CustomerSegments`, `SpecificCustomers`).
2. `UpsellTriggerMatcher`: OR across trigger rules; cart-value triggers sum `UnitPrice * Quantity`. Filter extraction uses **`ExtractFilterIds`** (specific filter *value* IDs, not group IDs) present on matching line items, grouped into `Dictionary<FilterGroupId, HashSet<FilterId>>`.
3. **Batch fetch:** Collects recommendation IDs across all matched rules grouped by `UpsellRecommendationType` and executes 1 `ProductService.QueryProducts` call per distinct type (`AmountPerPage = 200`, `AvailabilityFilter = Available`, `OrderBy = Popularity` if any rule for that type uses `BestSeller`, `IncludeSiblingVariants = location != Email`).
4. **Per rule:** Empty `RecommendationRules` returns a **message-only** `UpsellSuggestion` (`Products = []`). Otherwise: deduplicate by `ProductRootId` within the rule (cross-rule product overlap is intentional) -> apply `MatchTriggerFilters` (optionally narrowed by **`MatchFilterIds`**; candidate must match at least one extracted filter per required group) -> region filter (`CanServeRegion` checks product & root warehouses; **returns `true` if product has no warehouses assigned**) -> `SuppressIfInCart` (excludes matching `ProductId` or `ProductRootId`) -> `AvailableForPurchase && CanPurchase` -> sort (`BestSeller` preserves query order; `Random` uses `Random.Shared.Next()`) -> take `MaxProducts`.
5. Sort suggestions by `Priority` asc and cap at `UpsellSettings.MaxSuggestionsPerLocation`.
- **Price display gotcha:** `UpsellProduct.TaxAmount` and `FormattedTaxAmount` are populated **only when `PriceIncludesTax == true`** (displaying included tax), and `null` when tax-exclusive.

### 2.3 Auto-Add Opt-Out & Removal Tracking

- **`AutoAddUpsellHandler` (`[NotificationHandlerPriority(2300)]`, `BasketItemAddedNotification`, `BasketItemQuantityChangedNotification`, `BasketItemRemovedNotification`):** Exits early if no active rules have `AutoAddToBasket == true`. Reads default country DB-first from `IMerchelloStoreSettingsService`, evaluates `IUpsellEngine.GetSuggestionsAsync`, removes orphaned auto-added items whose trigger conditions are no longer met, filters to auto-add rules, skips items already in basket or suppressed in `CheckoutSession.RemovedAutoAddUpsells` (`(UpsellRuleId, ProductId)`), creates line items via `LineItemFactory.CreateAutoAddProductLineItem` + `ILineItemService.AddLineItem` directly (**bypassing `ICheckoutService.AddToBasket` to avoid recursive notifications**), tags `ExtendedData["MerchelloAutoAddedByUpsellRule"] = ruleId`, recalculates basket totals, and updates per-request cache.
- **`AutoAddRemovalTracker` (`[NotificationHandlerPriority(2250)]`, `BasketItemRemovedNotification`):** Runs before `AutoAddUpsellHandler` (`2300`). When a removed item carries `Constants.ExtendedDataKeys.AutoAddedByUpsellRule`, persists `RemovedAutoAddRecord(UpsellRuleId, ProductId)` via `ICheckoutSessionService.TrackRemovedAutoAddAsync` so it is not re-added in the same session.

### 2.4 Email Enrichment, Attribution, Analytics & Status Job

| Handler / Service | Priority / Lifetime | Trigger & Responsibility |
| --- | --- | --- |
| `PaymentPostPurchaseHandler` | `1700` | `PaymentCreatedNotification`: initializes post-purchase hold window before fulfilment submission (ignores `"Post-purchase upsell"`) |
| `UpsellEmailEnrichmentHandler` | `2050` | `OrderCreatedNotification`, `InvoiceSavedNotification`, `PaymentCreatedNotification` (before `EmailNotificationHandler` at `2100`); attaches `State["UpsellSuggestions"]` |
| `UpsellConversionHandler` | `2200` | `OrderCreatedNotification`: attributes conversions from `Invoice.ExtendedData["MerchelloUpsellImpressions"]` |
| `AutoAddRemovalTracker` | `2250` | `BasketItemRemovedNotification`: records removed auto-add items in `CheckoutSession` |
| `AutoAddUpsellHandler` | `2300` | `BasketItemAddedNotification`, `BasketItemQuantityChangedNotification`, `BasketItemRemovedNotification`; auto-adds `AutoAddToBasket` items unless previously removed and removes orphaned triggers |
| `UpsellAnalyticsService` | **Singleton** (`IDisposable`) | Buffers impressions/clicks (5s / 500 batch); writes conversions immediately |

- **Email rendering:** `Views/Emails/Shared/_UpsellSuggestions.cshtml` delegates to `@Html.Mjml().UpsellSuggestions(Model)` via `notification.GetUpsellSuggestions()`.
- **Conversion attribution:** `StorefrontUpsellController.GetSuggestions` merges displayed suggestions into `CheckoutSession.UpsellImpressions` (`AddUpsellImpressionsAsync`, deduplicated per `(UpsellRuleId, DisplayLocation)`). On checkout, `InvoiceService` serializes `UpsellImpressions` to `Invoice.ExtendedData["MerchelloUpsellImpressions"]`. `UpsellConversionHandler` matches purchased `Order.LineItems` `ProductId`s against those impressions and records `Conversion` events directly (`Amount = lineItem.Amount`, unit price).
- **Analytics buffer & formulas (`UpsellAnalyticsService`):** `ConcurrentQueue<UpsellEvent>` flushes every **5s** or **500** events under `SemaphoreSlim` (lazy timer suppresses `ExecutionContext` flow; failed batches are requeued; remaining events flush synchronously on `Dispose`).
  - `CTR = Clicks / Impressions * 100`, `ConversionRate = Conversions / Clicks * 100`, `AverageOrderValue = Revenue / Conversions`.
  - `GetSummaryAsync` (and `TopPerformers`, top 5) ranks by `Revenue` desc and computes decimal revenue sums in memory (SQLite `ef_sum` avoidance).
- **`UpsellStatusJob` (`BackgroundService`):** `HostedServiceRuntimeGate`, 30s delay, 1m timer, skips during seed install. Transitions `Scheduled -> Active` and `Active -> Expired` (invalidates cache; does **not** publish status notifications), sweeps expired post-purchase `OnHold` orders via `IPostPurchaseUpsellService.ReleaseExpiredHoldsAsync()`, and deletes `UpsellEvents` older than `EventRetentionDays` hourly via `ExecuteDeleteAsync`.

### 2.5 Post-Purchase One-Click Flow (`PostPurchaseUpsellService`)

- **Initialization:** Called by `CheckoutPaymentsOrchestrationService.ResolvePostPurchaseRedirectAsync` after payment + `SaveFromCheckoutAsync` (redirects to `/checkout/post-purchase/{invoiceId}` if eligible, else `/checkout/confirmation/{invoiceId}`). All payment completion DTOs (`ProcessPaymentResultDto`, `PaymentReturnResultDto`, `ExpressCheckoutResponseDto`, `CaptureWidgetOrderResultDto`) expose `HasPostPurchaseOffers` for headless SPA routing, while non-post-purchase `Confirmation` upsells are returned in `OrderConfirmationDto.ConfirmationUpsells` from `GET /api/merchello/checkout/confirmation/{invoiceId}`. `PaymentPostPurchaseHandler` (`[NotificationHandlerPriority(1700)]` on `PaymentCreatedNotification`) covers non-checkout webhook/API payments and ignores `Description == "Post-purchase upsell"` to prevent re-trigger loops.
- **Eligibility & hold state:** Requires `EnablePostPurchase`, non-empty `invoice.CustomerId` (no guests), provider `SupportsVaultedPayments && IsVaultingEnabled`, customer-owned `SavedPaymentMethod`, and active `UpsellDisplayLocation.Confirmation` rules with `CheckoutMode == PostPurchase`. Places all orders `OnHold` and stores on `Invoice.ExtendedData`: `PostPurchaseEligible`, `PostPurchaseWindowStartUtc`, `PostPurchaseWindowEndsUtc` (`now + PostPurchaseFulfillmentHoldMinutes`), `PostPurchaseProviderAlias`, `PostPurchaseSavedMethodId`, `PostPurchaseOriginalOrderStatus` (JSON `Dictionary<Guid, OrderStatus>`).
- **Security:** Both `/checkout/post-purchase/{invoiceId}` (`MerchelloCheckoutController`, `no-store` cache headers, `Checkout/PostPurchase` + `Client/public/js/checkout/post-purchase.js`) and all `PostPurchaseUpsellController` endpoints verify the Data Protection-signed `Request.Cookies["Merchello.ConfirmationToken"]` against `invoiceId` (returns `403 Forbidden` on mismatch; `POST {invoiceId}/add` additionally requires an authenticated Umbraco member owning `invoice.CustomerId`).
- **Shipping delta & multi-currency:** `BuildEditRequestAsync` checks warehouse fulfillment (`GetFulfillmentOptionsForProductAsync`) and tracked stock (`IInventoryService`), builds a virtual basket re-grouped via `IOrderGroupingStrategyResolver` (preserving flat `so:` and dynamic `dyn:` `SelectionKey`s) to compute `OrderShippingUpdateDto` updates, converts store amounts via locked `Invoice.PricingExchangeRate` (`ConvertToPresentmentCurrency`), and previews via `IInvoiceEditService.PreviewInvoiceEditAsync` (`chargeAmount = subTotalDelta + taxDelta + max(0, shippingDelta)`).
- **Fail-closed charge / record / edit ordering (`AddToOrderAsync`):**
  1. Validate active window, `UpsellRuleId` + `ProductId` eligibility against active post-purchase offers, customer ownership, saved card expiry (`ExpiryMonth/ExpiryYear`), stock, and preview `chargeAmount > 0`.
  2. `ISavedPaymentMethodService.ChargeAsync` (`Description = "Post-purchase upsell"`, `IdempotencyKey`): **does not create a `Payment` row**.
  3. `IPaymentService.RecordPaymentAsync` (`Description = "Post-purchase upsell"`, `IdempotencyKey`). **Fail-closed:** if recording fails after charge, logs `Critical`, calls `ReleaseHoldAsync`, returns failure, and **does not edit the invoice**.
  4. `IInvoiceEditService.EditInvoiceAsync` (`AuthorName = "PostPurchase"`). If edit fails after charge + record, logs `Critical` and returns `Success = true` with support warning `ErrorMessage`.
  5. Calls `ReleaseHoldAsync` (restores `PostPurchaseOriginalOrderStatus`, fallback `OrderStatus.ReadyToFulfill`) and `RecordConversionAsync` (`DisplayLocation = Confirmation`).
- **Hold release:** Holds are released by `AddToOrderAsync`, `SkipUpsellsAsync`, lazily when `GetAvailableUpsellsAsync` observes an expired window, AND proactively every minute by `UpsellStatusJob` (`ReleaseExpiredHoldsAsync`) so abandoned browser tabs never leave orders stuck `OnHold`.

### 2.6 Upsell API Routes

| Controller / Base | Routes |
| --- | --- |
| `UpsellsApiController` (`/umbraco/api/v1`) | `GET/POST upsells`, `GET/PUT/DELETE upsells/{id}`, `POST upsells/{id}/activate`, `POST upsells/{id}/deactivate`, `GET upsells/{id}/performance`, `GET upsells/dashboard`, `GET upsells/summary` |
| `StorefrontUpsellController` (`/api/merchello/storefront/upsells`, in `merchello-storefront` OpenAPI) | `GET /?location=...&countryCode=...&regionCode=...`, `GET product/{productId}`, `POST events` (batch impressions/clicks -> 204) |
| `PostPurchaseUpsellController` (`/api/merchello/checkout/post-purchase`, in `merchello-storefront` OpenAPI) | `GET {invoiceId}`, `POST {invoiceId}/preview`, `POST {invoiceId}/add`, `POST {invoiceId}/skip` (all require `Merchello.ConfirmationToken`; `/add` also requires authenticated invoice owner) |

---

## 3. Abandoned Checkout Recovery

### 3.1 Schema, Settings & State Machine

- **Table `merchelloAbandonedCheckouts` (`AbandonedCheckout`):** `BasketId` is **nullable** (`Guid?`, unique filtered index `[BasketId] IS NOT NULL`, FK `OnDelete(DeleteBehavior.SetNull)` so rows survive basket deletion for reporting); `RecoveryToken` (`MaxLength(64)`, unique filtered index `[RecoveryToken] IS NOT NULL`); `Email` (254), `CustomerName` (256), `CurrencyCode` (10), `CurrencySymbol` (5), `BasketTotal` `(18,4)`, `ItemCount` (product line items only); explicit UTC `ValueConverter`s on all 8 `DateTime` columns; indexes on `CustomerId`, `Email`, `Status`, `DateAbandoned`, `LastActivityUtc`. `ExtendedData` stores `BillingAddressJson` and `ShippingAddressJson` snapshots so addresses survive session expiry or cross-device recovery.
- **Settings (`AbandonedCheckoutSettings`, section `Merchello:AbandonedCheckout`, runtime-overridable via `IMerchelloStoreSettingsService.GetRuntimeSettings*()`):** `AbandonmentThresholdHours = 1.0` (job clamps `>= 0.5`), `RecoveryExpiryDays = 30` (clamps `>= 1`), `CheckIntervalMinutes = 15` (clamps `>= 5`), `RecoveryUrlBase = "/checkout/recover"`, `FirstEmailDelayHours = 1`, `ReminderEmailDelayHours = 24`, `FinalEmailDelayHours = 48`, `MaxRecoveryEmails = 3`. (No `Enabled` flag.)

```text
Active (0) ──[inactivity > threshold]──> Abandoned (10) ──[recovery link]──> Recovered (20)
  ▲                                           │  │                                │
  └──[checkout activity: resets emails=0]─────┘  └──[DateAbandoned > expiry]──> Expired (40)
  ▲                                                                               │
  └──[checkout activity: resets RecoveryEmailsSent=0, DateAbandoned=null]─────────┘
  (Active | Abandoned | Recovered) ──[PaymentCreatedNotification: PaymentSuccess]──> Converted (30)
```

- **Activity tracking (`TrackCheckoutActivityAsync`):** Created on first email capture; concurrent creation races catch unique-`BasketId` `DbUpdateException`, clear `ChangeTracker`, and update the winning row. Updated by `CheckoutApiController.CaptureEmail`, `CheckoutService.InitializeCheckoutAsync`, `SaveAddressesAsync` (including `CaptureAddress` with `IsPartial = true`), `SaveShippingSelectionsAsync`, `UpdateLineItemQuantity`, and `CheckoutDiscountService.ApplyDiscountCodeAsync`.
- **Re-abandonment reset (`ResetRecoveredOrAbandonedToActive`):** Any checkout activity on an `Abandoned` or `Recovered` record resets `Status = Active`, `RecoveryEmailsSent = 0`, and `DateAbandoned = null`, enabling a full new abandonment & 3-stage email sequence if the customer leaves again.
- **Payment-gated conversion (`AbandonedCheckoutConversionHandler`, priority `1500`):** Subscribes to `PaymentCreatedNotification` (NOT `InvoiceService.CreateOrderFromBasketAsync` so pre-payment invoice creation never prematurely terminates recovery). Requires `PaymentSuccess && PaymentType == Payment`, looks up `invoice.BasketId`, skips `Converted`/`Expired`, and calls idempotent `MarkAsConvertedAsync` (publishes `CheckoutRecoveryConvertedNotification` once).

### 3.2 Recovery Tokens, Links & Basket Restoration

- **Token format:** 32 bytes from `RandomNumberGenerator.GetBytes(32)` encoded as URL-safe Base64 (`+ -> -`, `/ -> _`, trim `=`; 43-char opaque DB-backed token, not HMAC). Expires after `RecoveryExpiryDays`.
- **Link building (`BuildRecoveryLink`):** Combines `_settings.RecoveryUrlBase` + `/{token}`, resolving relative paths against DB-backed `StoreSettings.WebsiteUrl`. Note `GenerateRecoveryLinkAsync` reuses an existing non-expired token (including from `POST .../regenerate-link`).
- **Restoration (`RestoreBasketFromRecoveryAsync`):** Rejects unknown/expired tokens, `Converted`/`Expired` status, or deleted baskets. Restores `Currency`/`CurrencySymbol` and `BillingAddressJson`/`ShippingAddressJson` snapshots onto the `Basket`. Transitions to `Recovered` and publishes `CheckoutRecoveredNotification` **once** (idempotent on repeated link clicks). Neither entry point deletes a prior basket; guest `MerchBasketId` cookie (30d, `HttpOnly`, default `SameSite=Lax`, built via `StorefrontCookieHelper` respecting `Merchello:Cookies`) is written only when `!basket.CustomerId.HasValue`.
  - **Browser route** `GET /checkout/recover/{token}` (`MerchelloCheckoutController.HandleRecoveryLinkAsync`): restores & saves basket, sets guest cookie, redirects to `/checkout/information` (also redirects there on error).
  - **JSON API** `GET /api/merchello/checkout/recover/{token}` (`CheckoutApiController`): IP rate-limited (`cart-recovery:{clientIp}`, **10 req/min**, returns `429`), restores & saves basket, sets guest cookie, validates stock/shipping via `IStorefrontContextService.GetBasketAvailabilityAsync(...)`, and returns `{ success, message, basket, hasUnavailableItems, unavailableItems }` (`404` on invalid/expired/converted).
  - **Validation API** `GET /api/merchello/checkout/recover/{token}/validate`: same 10/min IP rate limit; returns `{ valid, basketTotal, formattedTotal, itemCount, customerEmail }` without mutating state.

### 3.3 Detection Job, 3-Stage Email Sequence, Stats & Admin Routes

- **`AbandonedCheckoutDetectionJob` (`BackgroundService`):** `HostedServiceRuntimeGate`, 30s startup delay, re-reads DB-backed settings each loop, wraps each cycle in `ExecuteWithSqliteLockRetryAsync`:
  1. `DetectAbandonedCheckoutsAsync`: marks stale `Active` rows `Abandoned`, generates recovery token, and publishes `CheckoutAbandonedNotification` (`checkout.abandoned`) **after** `scope.Complete()`.
  2. `SendScheduledRecoveryEmailsAsync`: queries `Status == Abandoned && RecoveryEmailsSent < MaxRecoveryEmails` and publishes per stage, incrementing `RecoveryEmailsSent` & `LastRecoveryEmailSentUtc`:
     - Stage 1 (`CheckoutAbandonedFirstNotification`, `checkout.abandoned.first`): `RecoveryEmailsSent == 0` and `DateAbandoned + FirstEmailDelayHours <= now`.
     - Stage 2 (`CheckoutAbandonedReminderNotification`, `checkout.abandoned.reminder`): `RecoveryEmailsSent == 1` and `LastRecoveryEmailSentUtc + ReminderEmailDelayHours <= now`.
     - Stage 3 (`CheckoutAbandonedFinalNotification`, `checkout.abandoned.final`): `RecoveryEmailsSent == 2` and `LastRecoveryEmailSentUtc + FinalEmailDelayHours <= now`.
  3. `ExpireOldRecoveriesAsync`: transitions `Abandoned` rows with `DateAbandoned < now - expiryThreshold` to `Expired`.
  - All 6 topics (`checkout.abandoned`, `.first`, `.reminder`, `.final`, `checkout.recovered`, `checkout.converted`) are wired to `EmailNotificationHandler` (priority `2100`) and `WebhookNotificationHandler` (`2200`). Snapshots preserve the customer's display `CurrencyCode`/`CurrencySymbol` (converting `BasketTotal` from store currency via `IExchangeRateCache` when available) and format totals consistently through `ICurrencyService`.
- **Analytics & SQLite quirks (`GetPagedAsync`, `GetStatsAsync`):** Casts `BasketTotal` to `(double)` on SQLite for `MinValue`, `Total` sort, and `SumAsync` (`ef_compare`/`ef_sum` avoidance). `TotalAbandoned` counts `Abandoned + Recovered + Converted` (excludes `Active` and `Expired`); `TotalRecovered` counts `Recovered + Converted`; `RecoveryRate = Recovered / Abandoned * 100`; `ConversionRate = Converted / Abandoned * 100`; `TotalValueRecovered` sums `BasketTotal` of `Converted` rows only.
- **Admin API (`AbandonedCheckoutApiController`, `/umbraco/api/v1/abandoned-checkouts`):** `GET /`, `GET /{id}` (returns address snapshots, basket product line items, and active `RecoveryLink`), `GET /stats`, `POST /{id}/resend-email` (requires `Status == Abandoned` and non-empty `Email`; sends next stage 1–3 and increments via `MarkRecoveryEmailSentAsync`), `POST /{id}/regenerate-link`.
