---
title: Multi-Gateway Subscriptions
description: Sell recurring plans, Subscribe & Save selling plans (One-Time vs Subscribe & Save X%), $0 upfront free trials, and mixed carts across Stripe Billing, PayPal Subscriptions, and Braintree Recurring Billing with physical & digital renewal fulfilment, dunning emails, editable renewal shipping addresses, skip delivery, seat updates, in-app card switching, pause/resume, provider sync, self-service portal, checkout guardrails, AI Copilot, and Automate workflows.
---

# Multi-Gateway Subscriptions

<p class="merch-lead">
  Sell recurring subscriptions, <strong>Subscribe &amp; Save</strong> selling plans (One-Time Purchase or recurring discounts across multiple delivery intervals), <strong>$0 upfront free trials</strong>, and <strong>mixed carts</strong> across <strong>Stripe Billing</strong>, <strong>PayPal Subscriptions</strong>, and <strong>Braintree Recurring Billing</strong> via Merchello's <code>ISubscriptionPaymentProvider</code> companion interface.
</p>

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-subscriptions/edit/subscriptions?tab=selling-plans</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Subscriptions and Subscribe & Save Selling Plans in Merchello Backoffice](../assets/screenshots/backoffice-subscriptions.png){ loading=lazy }

<figcaption><strong>Subscriptions &amp; Selling Plans Workspace:</strong> Manage active subscribers and reusable <strong>Subscribe &amp; Save</strong> groups (One-Time or Subscribe vs. Subscription Only, recurring discounts, and <code>$0.00</code> upfront free trials) under <strong>Orders → Subscriptions</strong>.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-products/edit/products/{id}</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Product Subscription Billing and Subscribe & Save Selling Plans Settings](../assets/screenshots/backoffice-product-subscriptions.png){ loading=lazy }

<figcaption><strong>Product Subscription Settings:</strong> Configure fixed-cycle <strong>Recurring Subscription Billing</strong> (interval, count, free trial days, and optional gateway plan overrides) or attach reusable <strong>Subscribe &amp; Save Selling Plans</strong> right on the product's <strong>Details</strong> tab.</figcaption>
</figure>
</div>

## Recurring Billing & Renewal Lifecycle

```mermaid
flowchart LR
    Cart["Mixed or Subscription Cart<br/>(Member Auth + Recurring Consent)"] --> Initial["Checkout Creates Initial Invoice<br/>+ Provider Subscription<br/>(Stripe / PayPal / Braintree)"]
    Initial --> Active["Subscription: Active / Trialing<br/>(or Unpaid pending PayPal approval)"]
    Active --> Webhook["Provider Renewal / Dunning / Trial Webhook<br/>(Idempotent Deduplication)"]
    Webhook --> Renewal["Renewal Invoice + Physical Fulfilment<br/>(Stock Reservation + 3PL) or Digital Delivery<br/>+ 8 Email & Webhook Topics"]
    Active --> Self["Account Portal & Backoffice<br/>Pause / Resume / Cancel / Seat Qty / Sync"]
```

## Merchant Setup (Backoffice First)

1. Configure **Stripe**, **PayPal**, or **Braintree** under **Merchello → Configuration → Providers → Payments** with **Payment Vaulting enabled** and webhook signing configured so renewal, dunning, and trial-ending webhooks sync automatically.
2. Open any product under **Merchello → Catalog & Marketing → Products**, enable **Sell as a recurring subscription product** on the **Details** tab, and configure:
   - **Billing Interval (`BillingInterval`):** `Daily`, `Weekly`, `Monthly`, or `Yearly`
   - **Interval Count:** e.g., `3` + `Monthly` for quarterly billing
   - **Free Trial Days:** optional free trial window
   - **Gateway Plan IDs (optional for Stripe & PayPal, required for Braintree):** **Stripe Price ID** (`Stripe:PriceId`), **PayPal Plan ID** (`PayPal:PlanId`), and **Braintree Plan ID** (`Braintree:PlanId`), persisted cleanly in `ProductRoot.ExtendedData`. When omitted:
     - **Stripe** dynamically creates inline `price_data` for the product and resolves the customer's default vaulted payment method automatically (including Stripe Checkout redirect sessions).
     - **PayPal** automatically creates a PayPal Catalog Product and Billing Plan on demand using deterministic `PayPal-Request-Id` idempotency keys, returning a safe `https://` `ApprovalRedirectUrl` surfaced on Order Confirmation, the Customer Account Portal, and Backoffice until the subscriber activates recurring billing.
     - **Braintree** requires a pre-created Plan ID in the Braintree Control Panel; checkout automatically guards and hides Braintree whenever a subscription product lacks `Braintree:PlanId`.
3. Optionally create ready-to-enable **Subscription Emails** (`SubscriptionCreated`, `SubscriptionRenewed`, `SubscriptionPaymentFailed`, `SubscriptionTrialEnding`, `SubscriptionPaused`, `SubscriptionResumed`, `SubscriptionCancelled`, `SubscriptionEnded`) via **Merchello → Configuration → Emails** (**Create Starter Emails**).
4. Optionally create reusable **Subscribe & Save Selling Plan Groups** under **Merchello → Sales → Orders → Subscriptions → Selling Plans** to let shoppers choose **One-Time Purchase** OR **Subscribe & Save** (percentage off, fixed amount off, fixed recurring price, or **$0 upfront free trial**) across multiple intervals (weekly, monthly, quarterly, yearly), then attach groups to any product via the **Subscribe & Save Selling Plans** panel on the Product **Details** tab (existing single-cadence `Sell as a recurring subscription product` products continue working seamlessly via fallback).
5. Manage live subscribers under **Merchello → Sales → Orders → Subscriptions** (`Trialing`, `Active`, `PastDue`, `Paused`, `Cancelled`, `Ended`, `Unpaid`), including one-click **Sync** from the payment provider, **Skip Next Delivery**, editable **Renewal Shipping Address** with recalculated shipping estimates, dunning failure counters/reasons, and clickable renewal invoice links.

!!! warning "Cancel first, then remove a payment package"
    Without the package of its payment provider, Merchello cannot tell the provider to stop. A subscription of that provider can then not be paused or resumed, and Merchello refuses to cancel it, because the provider would go on charging the customer. Cancel its subscriptions before you remove the package. A customer with an active subscription cannot be erased either.

    **When the provider does not cancel a subscription,** because its package is gone or it no longer knows the subscription, stop it in the dashboard of the provider first. Then press **Cancel** in Merchello. It says what the provider answered and asks whether you stopped it there yourself. When you confirm, the subscription ends at once in the shop, and the audit trail says who confirmed it. Do not confirm it when you did not stop it: the customer would go on paying.

## Subscribe & Save Selling Plans & $0 Upfront Free Trials

- **One-Time vs Subscribe & Save:** Attach one or more `SellingPlanGroup`s to any product. When `AllowOneTimePurchase` is enabled, shoppers can toggle between One-Time Purchase and Subscribe & Save frequencies on the product page; setting `AllowOneTimePurchase = false` enforces subscription-only purchase. Identical SKUs added under One-Time and different selling plans stay as separate basket line items so mixed frequencies never collide.
- **Pricing adjustments (`SellingPlanDiscountType`):** Each `SellingPlan` configures `PricingAdjustmentType` + `PricingAdjustmentValue`: `None` (`0`, standard price), `Percentage` (`10`, e.g. 15% off), `FixedAmount` (`20`, e.g. $5 off in store currency), or `FixedPrice` (`30`, e.g. $19.99 fixed recurring unit price).
- **Per-plan gateway plan overrides:** Each `SellingPlan` exposes optional explicit gateway override properties—`StripePriceId`, `PayPalPlanId`, and `BraintreePlanId`—so individual cadence/discount tiers can bind directly to pre-created provider plans without overriding the whole product.
- **$0 upfront free trials:** Enable **Trial Days > 0** and **$0 upfront free trial** (`IsZeroUpfrontTrial = true`) on a selling plan to collect and vault a shopper's payment method today at `$0.00` without charging upfront—using Stripe `SetupIntent`, Braintree card verification vaulting, PayPal Vault Setup, or an existing saved payment method—while provisioning the recurring discounted rate once the trial ends. Regular non-trial `$0` checkouts remain blocked for subscriptions.

## Shipping on Renewals

Every renewal of a physical product charges its delivery as well. The shopper sees the full amount in checkout before they subscribe, and later in the account portal and the subscription emails.

| Plan | What a renewal charges | What the shopper reads |
| --- | --- | --- |
| Default | Product + delivery, tax included | The full amount, *"Includes £4.00 shipping"*. Before a delivery option is chosen: *"Plus shipping on each renewal"* |
| **Free shipping on renewals** switched on (`SellingPlan.FreeRenewalShipping`) | Product only | *"Free shipping on renewals"* |
| Your own **Stripe Price ID** or **PayPal Plan ID**, paid with that provider | Exactly the price of that Stripe price or PayPal plan. Merchello never adds shipping, because your price may already include it | The product amount |
| Digital product | Product only | The product amount |

- **How delivery is priced:** a flat rate is worked out for the subscribed product alone. A carrier's live rate is only known for the whole first parcel, so a product that shipped with others pays its share by weight.
- **An ID counts for its own provider only.** With only a Stripe Price ID on the plan, a shopper who pays with PayPal or Braintree is charged delivery as usual. The checkout text follows the chosen payment method. The product page shows *"Plus shipping on each renewal"* unless every enabled subscription provider has its own ID.
- **Braintree** needs a plan for its billing cycle, but always charges the amount Merchello sends. The price, add-ons and discounts of the Braintree plan are not used.
- **Changing quantity or address:** Merchello changes the amount at the payment provider first and saves the change only when the provider accepts it. A flat rate is worked out again; a live carrier rate stays as it was.
- **Correcting a street never changes the price.** An address in the same country, region and postcode keeps its price, also when you raised your rates or removed the delivery option, warehouse or supplier since.
- **A dearer address needs a yes first.** When a new address makes each renewal cost more, the portal shows the old and the new total, and saves only after the customer agrees. Staff see the same question in the Backoffice. A cheaper or equal price is saved at once.
- **A higher quantity asks too.** The portal and the Backoffice show the old and the new total before they save it. A lower quantity is saved at once.
- **PayPal** asks the customer to approve every new amount. Until they do, the old amount, quantity and address stay in use, and the portal says so. Correcting the street in the meantime changes nothing about that. An approval link keeps working after the customer took the change back: if they approve it anyway, they get what they pay for, and a staff note on the next renewal says so.
- **Renewals that arrive late:** a renewal can be billed just before a change and reach Merchello after it. The order then holds what was paid for, not what the subscription says today. When the quantity or address was changed recently and the paid amount does not show which one was paid for, the order goes **on hold** with the reason. Check it against the payment before you release it.
- **Discounts in the provider's dashboard**, such as a Stripe coupon, do not stop renewals. The invoice records what was paid, a staff note shows the paid and the expected amount, and the order is sent. That also counts for a regular renewal with nothing left to pay, such as with a 100 % coupon or a credit: its invoice is paid and nobody gets a reminder. If less than a tenth of the price was paid, or nothing while the provider does not say that it is a regular renewal, the order goes **on hold**, because it may be a mistake.
- **Braintree:** also switch on the webhook `subscription_billing_skipped` in the Control Panel. Braintree sends it instead of a charge when a credit or a discount covers a renewal.
- **Charges in the middle of a period:** when you change a subscription in the Stripe dashboard with proration, Stripe charges the difference at once. Merchello records that payment as an invoice with an order **on hold**, because no new period starts. Release it only when something extra should be sent. A digital product gets a staff note and no new downloads. Merchello never prorates by itself.
- **Skipping a delivery** at Stripe makes an invoice of 0.00 there. Merchello ignores it. A renewal that a coupon or a credit covers in full is still sent, also right after a skip. When Merchello cannot tell the two apart, the order goes **on hold** with the reason, and the skipped date stays. That happens when an invoice has no price at all and does not end on the skipped date, such as free time you gave in the Stripe dashboard.
- **Paused subscriptions** stay paused when a payment for a bill from before the pause arrives. The renewal itself is made as usual.
- **Existing subscriptions** keep the amount they were sold at. Changing a plan or a shipping rate never changes them.

### Braintree Subscriptions With a Wrong Price

Earlier versions could save the price of all items together as the price of one item. A Braintree subscription for 2 items at £10 then shows £40 per renewal, while Braintree charges £20.

- Click **Sync** on Braintree subscriptions with a quantity above 1. Merchello then takes the amount that Braintree really charges.
- Until then, the quantity of such a subscription cannot be changed. The customer is asked to contact you, and the log shows both amounts.
- When the quantity was already changed, Braintree itself charges the wrong amount. **Sync** cannot see that, so the quantity stays locked. (A price that you raised at Braintree yourself is accepted with **Sync**, also when it is exactly two or three times the old one. If an earlier version had already taken over such a price, it is accepted only when the quantity was never changed.) Compare the subscription with its first order, refund what was too much, and let the customer subscribe again.

## Paid Subscriptions That Were Not Set Up

The first payment and the subscription at the provider are two steps, so the second can fail. The order then shows **Paid subscriptions that were not set up**, with the reason and a **Set up subscription** button. It does not charge the first period again: billing starts at the next date.

- **The provider gave no clear answer:** the subscription may exist already. Look in the provider's dashboard first; the button works after you confirm that it is not there.
- **Part of the order was refunded:** the subscription still starts when the refund clearly belongs to other products. When that is not certain, it waits for you. When its own money was given back, it never starts.
- **Orders on hold for a late or second payment:** the subscription starts when you release the order.

## Checkout Guardrails (`ICheckoutPaymentGuardService`)

When a basket contains one or more subscription items, Merchello enforces seven strict safety rules automatically:

1. **Authenticated Umbraco Member required:** Guest shoppers must sign in or create an account inline before paying.
2. **Explicit recurring consent required:** `acceptedRecurringBilling == true` must be submitted (showing *"Due Today"* separately from *"Recurring Schedule"*).
3. **Subscription-capable vaulted provider only:** Only enabled providers implementing `ISubscriptionPaymentProvider` with `SupportsVaultedPayments == true` and `IsVaultingEnabled == true` are returned in checkout payment options; non-supporting providers are rejected on submit.
4. **Product-level gateway plan validation:** `ValidateSubscriptionProviderForProductsAsync` verifies provider-specific prerequisites (such as `Braintree:PlanId` on every subscription product in the basket) before charging.
5. **Forced payment vaulting:** `SavePaymentMethod` is enforced `true` so renewal charges have a valid payment method on file, and newly vaulted saved payment methods are linked back onto provisioned subscriptions automatically. When the buyer was not signed in, only the payment method of the order's own payment is used, never one from the account with the same address. Without one, the subscription is not set up and the order gets a staff note. A signed-in member whose address belongs to another customer gets a new customer record at the provider for this order, and the method is not saved in an account. When the shop links the member to the customer later, a card that they save in the account belongs to another record at the provider, so it cannot replace the card of this subscription: `PUT /subscriptions/{id}/payment-method` answers `400` with the reason. The customer cancels the subscription and starts a new one.
6. **Express Checkout disabled:** Express wallet submissions return `ErrorCode = "SUBSCRIPTION_NOT_SUPPORTED"`.
7. **Zero-dollar / 100%-gift-card checkout disabled (except vaulted $0 free trials):** `POST /complete-free-order` blocks all subscription baskets, and non-trial `$0` subscriptions require a positive charge; only verified **$0 upfront free trial** selling plans with a vaulted payment method on file may settle at `$0.00` today.

!!! info "Physical & Digital Renewals, Tax Handling & Entitlement Revocation"
    - **Physical product renewals:** `SubscriptionService.ProcessRenewalWebhookAsync` creates a `LineItemType.Product` renewal order assigned to the subscription's saved/priority warehouse with `OrderStatus.ReadyToFulfill`, reserves warehouse stock via `IInventoryService` (backordered stock moves the order to `OrderStatus.AwaitingStock`; without any stock the order goes on hold with the reason on the order page, and nothing is reserved until you release it), and submits eligible orders to `IFulfilmentSubmissionService` post-commit. When the site stops in between, [`UnfinishedOrderJob`](../background-jobs/background-jobs.md) does the rest.
    - **Digital product renewals & revocation:** Digital renewals mark the order `Completed`, issue fresh download links via `IDigitalProductService.CreateDownloadLinksWithStatusAsync`, and publish `DigitalProductDeliveredNotification`. `DigitalProductService` automatically revokes subscription download access when a subscription enters `Cancelled`, `Ended`, `Paused`, or `Unpaid` while keeping access active during `Active` (including `CancelAtPeriodEnd`), `Trialing`, and `PastDue`, and never revoking one-time digital items purchased in mixed carts.
    - **Tax & deduplication:** On net-priced stores (`PricesIncludeTax = false`), Merchello provisions the recurring gateway amount as **net + destination tax** (stamping `SubscriptionTaxIncludedInRenewal` in `Subscription.ExtendedData`) and splits each settled renewal webhook back into accurate `SubTotal`, `Tax`, and `Total` amounts. Tax-exempt authenticated B2B members are billed net with `Tax = 0`. Every renewal webhook deduplicates on `ProviderInvoiceId` and fallback `transactionId` so replayed webhooks never create duplicate renewal invoices.

## Self-Service Portal & Backoffice REST APIs

| Surface | Endpoints |
| --- | --- |
| **Customer Portal (`/api/merchello/account`)** | `GET /subscriptions`, `GET /subscriptions/{id}`, `POST /subscriptions/{id}/pause`, `POST /subscriptions/{id}/resume`, `POST /subscriptions/{id}/cancel`, `POST /subscriptions/{id}/skip`, `PUT /subscriptions/{id}/quantity`, `PUT /subscriptions/{id}/shipping-address`, `PUT /subscriptions/{id}/payment-method`, `POST /subscriptions/{id}/portal` *(hosted provider billing portal URL)* |
| **Backoffice (`/umbraco/api/v1/subscriptions`)** | `GET ""`, `GET /metrics`, `GET /{id}`, `POST /{id}/cancel`, `POST /{id}/pause`, `POST /{id}/resume`, `POST /{id}/skip`, `PUT /{id}/quantity`, `PUT /{id}/shipping-address`, `PUT /{id}/payment-method`, `POST /{id}/sync` *(pull latest state from payment provider)* |
| **Backoffice Orders (`/umbraco/api/v1`)** | `GET /orders/{invoiceId}/subscription-set-up` *(paid subscriptions that do not exist)*, `POST /orders/{invoiceId}/subscription-set-up` *(`lineItemId`, `hasCheckedProvider`)* |
| **Backoffice Selling Plans (`/umbraco/api/v1`)** | `GET/POST /selling-plans`, `GET/PUT/DELETE /selling-plans/{id}`, `GET/PATCH/PUT /products/{productRootId}/selling-plans` *(`PATCH` adds and removes single groups, `PUT` replaces the list)* |

`PUT /subscriptions/{id}/shipping-address` answers **`409 Conflict`** when each renewal would cost more. Nothing has been changed then. Show the customer `formattedCurrentRenewalTotal` and `formattedNewRenewalTotal`, and send the request again with the total they agreed to:

```json
{ "shippingAddress": { "addressOne": "1 Rue de la Paix", "countryCode": "FR" }, "confirmedRenewalTotal": 19.00 }
```

If the price changed again in the meantime, the answer is another `409` with the newest total.

`PUT /subscriptions/{id}/quantity` does not ask by itself: `{ "quantity": 3 }` is saved at once. To show the new total first, also send the total the customer sees now (`renewalTotal`) as `confirmedRenewalTotal`. When that is not the total for the new quantity, nothing is changed and you get the same `409` answer. Send the request again with `newRenewalTotal` once the customer agrees.

Drop `<merchello-account-portal>` (or `@await Component.InvokeAsync("MerchelloAccountPortal")`) onto `/account` to give subscribers capability-aware self-service actions—`pause`, `resume`, `cancel`, `skip` next delivery, `quantity` updates, `shipping-address` updates (with one-click copy from saved addresses and recalculated shipping validation), `payment-method` switching across saved vaulted methods, and hosted billing `portal` launch—plus dunning alerts, PayPal recurring approval CTAs, and expandable billing invoice history ([Customer Account Portal](../storefront/drop-in-widgets.md)).

## Developer Customization (`ISubscriptionPaymentProvider`)

Because `ISubscriptionPaymentProvider` is a companion interface (zero breaking changes to `IPaymentProvider`), any custom gateway can opt into subscriptions cleanly:

```csharp
using Merchello.Core.Payments.Providers;
using Merchello.Core.Subscriptions.Providers.Interfaces;
using Merchello.Core.Subscriptions.Providers.Models;

public class MyGatewayPaymentProvider : PaymentProviderBase, ISubscriptionPaymentProvider
{
    public SubscriptionProviderCapabilities SubscriptionCapabilities => new()
    {
        SupportsPause = true,
        SupportsQuantityChange = true,
        SupportsCancelAtPeriodEnd = true,
        SupportsTrialPeriods = true,
        SupportsSkipNextBilling = true,
        SupportsPaymentMethodChange = true,
        SupportsRenewalShipping = true,
        SupportsSafeCreateRetry = true,
        ReportsRenewalTotal = false
    };

    public Task<ProviderSubscriptionResult> CreateSubscriptionAsync(
        CreateProviderSubscriptionRequest request, CancellationToken ct = default) { /* ... */ }

    public Task<ProviderSubscriptionResult> CancelSubscriptionAsync(
        string providerSubscriptionId, bool cancelAtPeriodEnd = true, string? reason = null,
        CancellationToken ct = default) { /* ... */ }

    public Task<ProviderSubscriptionResult> PauseSubscriptionAsync(
        string providerSubscriptionId, DateTime? resumeAtUtc = null, CancellationToken ct = default) { /* ... */ }

    public Task<ProviderSubscriptionResult> ResumeSubscriptionAsync(
        string providerSubscriptionId, CancellationToken ct = default) { /* ... */ }

    // Preferred overload — passes unitAmount for gateways like Braintree that bill total recurring price
    public Task<ProviderSubscriptionResult> UpdateSubscriptionQuantityAsync(
        string providerSubscriptionId, int quantity, decimal? unitAmount, CancellationToken ct = default) { /* ... */ }
}
```

!!! note "Braintree seat quantity updates require `unitAmount`"
    Braintree stores total recurring price rather than a separate seat-count field. `ISubscriptionService.UpdateQuantityAsync` calls the 3-argument `UpdateSubscriptionQuantityAsync(providerSubscriptionId, quantity, unitAmount)` overload automatically (`Price = Round(unitAmount * Math.Max(1, quantity))`).

!!! warning "Bill `RenewalTotal`, not `UnitAmount`"
    `CreateProviderSubscriptionRequest.ShippingAmount` is the delivery of one renewal, tax included. `RenewalTotal` is what each renewal must charge: `UnitAmount × Quantity + ShippingAmount`.

    - **Set `SupportsRenewalShipping = true`** when your provider bills `RenewalTotal`, and implement `UpdateSubscriptionRenewalAmountAsync` so that quantity and address changes can change it.
    - **Without the flag nothing is charged short.** Merchello then sends the whole renewal as one item: `Quantity = 1`, `UnitAmount = RenewalTotal`, no `ShippingAmount`. A change that needs another amount is refused, and the customer is asked to cancel and subscribe again.
    - **Set `SupportsSafeCreateRetry = true`** only when a second create for the same order cannot make a second subscription. `Metadata["idempotencyKey"]` and `Metadata["initialLineItemId"]` stay the same for a retry; `Attempt` goes up only after a definite refusal. When `IsRetry` is true, look for the first subscription before you create one.
    - **Return `ProviderSubscriptionResult.Unknown(message)`** after a timeout or a lost connection, never `Failed`. Staff are then asked to look at the provider before they try again. A change of quantity or amount without a clear answer is kept, and applied once a webhook reports it.
    - **In `SubscriptionWebhookData`**, set `IsRegularRenewal = true` when the provider says that it is the bill for a new period, also when nothing had to be paid. Set `IsBetweenPeriods = true` for a charge that starts no period. Do not report an event without any charge or new period, such as a moved billing date, as a renewal.
    - **`Amount` in other events** is the price of one item. Send `Quantity` with it, or leave it out when you only know the total.
    - **Set `ReportsRenewalTotal = true`** when the provider knows one price and no quantity, and return it as `ProviderSubscriptionResult.RenewalTotal`. Merchello compares it with its own price before it changes a quantity.

### Emails, Webhooks, Automation & AI Copilot

- **Transactional Emails (8 Topics & Built-In MJML Templates):** `subscription.created`, `subscription.renewed`, `subscription.payment_failed`, `subscription.trial_ending`, `subscription.paused`, `subscription.resumed`, `subscription.cancelled`, `subscription.ended`.
- **Outbound Webhooks (8 Topics):** `subscription.created`, `subscription.renewed`, `subscription.payment_failed`, `subscription.trial_ending`, `subscription.paused`, `subscription.resumed`, `subscription.cancelled`, `subscription.ended`.
- **Triggers (`Umbraco.Automate` — 8 Triggers):** `Subscription Created`, `Subscription Renewed`, `Subscription Payment Failed`, `Subscription Trial Ending`, `Subscription Paused`, `Subscription Resumed`, `Subscription Cancelled`, `Subscription Ended`.
- **Actions (`Umbraco.Automate` — 4 Actions):** `Pause Subscription`, `Resume Subscription`, `Update Subscription Quantity`, `Cancel Subscription`.
- **Umbraco.AI Copilot & Built-in MCP:** `SearchSubscriptionsTool`, `GetSubscriptionTool`, `MerchelloSubscriptionEntityAdapter`, plus MCP tools `search_subscriptions`, `get_subscription`, and `get_subscription_metrics`.

## Related Guides

- [Widgets Overview](../widgets/index.md) · [Customer Account Portal](../storefront/drop-in-widgets.md)
- [Payment Providers](../payments/payment-providers.md) · [Email System](../email/email-overview.md) · [Webhook API](../api/webhook-api.md) · [Automation Triggers](../automation/triggers.md)
