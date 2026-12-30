---
title: Gift Cards & Store Credit
description: Issue digital, physical, and store-credit gift cards with full ledger history, bulk code generation, PIN protection, split-tender checkout redemption, tax rules, expiration jobs, and GDPR anonymization.
---

# Gift Cards & Store Credit

<p class="merch-lead">
  Issue single or bulk digital gift cards, physical cards, and store credit with an immutable transaction ledger, hashed PIN security, split-tender checkout redemption, automated expiration reminders, and direct refunds to store credit.
</p>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-gift-cards</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Gift Cards and Store Credit Ledger in Backoffice](../assets/screenshots/backoffice-gift-cards.png){ loading=lazy }

<figcaption><strong>Gift Cards Ledger:</strong> Issue individual cards, bulk-generate batches, reload or adjust balances, suspend/cancel cards, and audit every credit/debit in the immutable Transaction Ledger.</figcaption>
</figure>

## Gift Card Issuance & Split-Tender Redemption Flow

```mermaid
flowchart LR
    Issue["Issue Gift Card<br/>(Backoffice, Checkout Purchase,<br/>Bulk Batch, or Automate Action)"] --> Active["Active Gift Card<br/>Secure Code + Hashed PIN + Ledger<br/>(merchelloGiftCards + Transactions)"]
    Active --> Apply["Shopper Applies Code at /checkout"]
    Apply --> Check{"Covers 100%<br/>of Order Total?"}
    Check -- Yes --> Zero["Complete via Gift Card<br/>($0 Remaining Due)"]
    Check -- No --> Split["Split-Tender Checkout<br/>Redeem Gift Card Balance +<br/>Charge Remainder on Selected Gateway"]
    Split --> Refund["Order Refund / Cancel<br/>Restores Gift Card Balance Atomically"]
```

## Tax, Currency & Security Rules

- **Non-taxable at purchase (`LineItemType.GiftCard = 5`):** Purchasing a gift card is treated as a cash-equivalent store-credit exchange (`0%` tax at purchase); standard product/shipping VAT or sales tax applies when the recipient redeems the balance toward goods. The reports work the same way: a sold card is no sale, and is shown on its own as [Gift cards sold](../reporting/reporting-overview.md#kpi-summary-sales-breakdown).
- **Issued when the order is paid:** Purchased gift cards are issued as soon as the invoice is fully paid. See [When a bought card is issued](#when-a-bought-card-is-issued) for orders on hold, refunds and disputes.
- **Currency enforcement:** Gift cards are issued in a specific ISO 4217 currency (`CurrencyCode`) and can only be redeemed against orders in the matching currency.
- **PIN hashing & brute-force protection:** Optional PINs are stored hashed (never plaintext). Both `/checkout/gift-cards/apply` and `/check-balance` share a per-IP rate limit (`10 req/min/IP`) plus `GiftCardPinFailureTracker`, locking out a card after **5 failed PIN attempts within 15 minutes**.
- **Automated expiration & emails:** `GiftCardExpirationJob` runs hourly across every active store via `MultiStoreBackgroundJobHelper`, marking expired cards and dispatching the `gift_card.delivered` and `gift_card.expiring` (7-day warning) email topics.

## When a Bought Card Is Issued

A gift card is money: once it is spent, you cannot take it back. Merchello therefore issues a bought card only when the invoice is paid in full and nothing speaks against it. When a card is not issued, a note on the order says why and what you can do.

| Situation | What happens |
| --- | --- |
| The order is on hold | The card waits, whatever the reason for the hold. It is issued when you release the order. The short [post-purchase offer](../upsells/upsells-overview.md) window does not make it wait |
| The order is cancelled | No card. Other orders on the same invoice still get theirs |
| Part of the invoice was refunded before the card was issued | See [Part refunds before a card is issued](#part-refunds-before-a-card-is-issued) |
| A payment is disputed | The card waits. It is issued when you win the dispute and the order is not on hold. If you lose it, the chargeback counts like a refund: a card that you still have the money for is issued. If the dispute ends in another way, a note asks you to decide |
| The card could not be saved | The note says so. Press **Issue gift card** on the order to try again |

### Part refunds before a card is issued

A refund is an amount. It does not say which item it was for, so Merchello works that out. Only money that was really paid back counts. When a payment provider cannot charge the last digits of a currency, such as HUF through PayPal, that difference is not a refund.

| The refund | What happens |
| --- | --- |
| Is less than a card cost, and the other items explain it | The card is issued |
| Belongs to a [return](../orders/returns-and-rma.md), a cancelled order or a line that you removed | The card is issued |
| Is for the whole invoice, or can only be for the card, because nothing else on the invoice is left for that amount | No card |
| Could be for the card or for something else, such as a jacket that costs as much | The card waits for you |
| Is for the jacket and a part of the card, or for the card and a part of the jacket. For example, 60.00 back for a card of 50.00 and a jacket of 30.00 | The card waits for you |
| Is only a part of the price of a card, and nothing else is on the invoice | The card waits for you |

A waiting card is at the top of the order, with a note on the timeline. If the customer should still get it, press **Issue gift card**. If the refund was for the card, there is nothing to do. The line of a gift card on an order cannot be changed, removed or discounted: refund it, or cancel the order. Each card can be issued once. You need the **Manage Gift Cards** permission.

### Refunds and disputes after a card was issued

A customer can use a bought card only while you have the money for it: what was paid, minus refunds, minus lost disputes. Whenever money goes back, Merchello looks at the cards of that invoice again, and a note on the order says what happened.

| What happened | The card |
| --- | --- |
| All the money went back, in one or more steps, or the invoice was cancelled and no money was kept | Is taken back |
| The invoice was cancelled, but you still have the money | Works until you refund it, and a note says so |
| The order with the card was cancelled, and its money was refunded, before or after | Is taken back. Until you refund the order, the customer can still use the card, and a note says so |
| The order with the card was cancelled, and less was refunded than the card cost | Works. The refund was for something else |
| The order with the card was cancelled, and a refund can have been for the card or for something else | Is suspended, and you decide |
| A part was refunded, and the other items cost at least that much | Stays usable |
| A part was refunded, and the other items cost less than that | Is suspended, and you decide |
| A dispute was opened | Is suspended until the dispute ends |
| The dispute was won, or lost while the money you kept still covers the card | Is active again |
| The dispute was lost, and the money you kept does not cover the card | Is taken back when nothing is left. Otherwise it stays suspended, and you decide |
| The gateway reports later that a captured payment was denied, and the other payments do not cover the card | Is suspended, and a note says so |

- **Taken back** means cancelled. A card that was partly or fully spent is suspended instead: you cannot get the spent money back, and the note says how much it is.
- **You decide** in one step: activate the card under **Gift Cards**, or leave it suspended. Merchello does not suspend it again for refunds that were made before you activated it, only for a new one. A refund that failed and is made again is a new one.
- When exactly the price of a usable card was refunded, a note reminds you that the card still works.
- An invoice that was refunded in full and is paid again gets no new card by itself. A note asks you to issue one.
- A card that staff suspended, or that another open dispute suspended too, stays suspended when a dispute is won.
- When the site stops just after the refund, or a card cannot be saved at that moment, Merchello looks at the cards again after about 15 minutes. If it fails three more times, a note asks you to check them.

## Who Can See a Full Code

Whoever knows a code can spend the card, so Merchello shows `****-1234` in lists, details, notes, exports, automations and AI answers.

- **When you issue a card**, the full code is shown once. The same goes for a batch from **Bulk Generate**: copy or download the codes before you close it.
- **Later**, press **Reveal code** on the card. You need the **Reveal Gift Card Codes** permission, and the [audit trail](../store-configuration/audit-trail.md) records who looked.
- **The number on a physical card** is hidden in the same way when it is the code, also when it is printed in groups or without `GC-`.
- **Search** finds a card by its whole code or by the last four characters, not by any other part. The last four do not work for codes that are too short to show them.
- **To change a card** you need the **Manage Gift Cards** permission. See [Permissions & RBAC](../store-configuration/permissions-and-rbac.md).
- **Who a card is for** (name, e-mail address and message) is shown to staff with the **View Customers** permission.

## Merchant Setup (Backoffice First)

1. Navigate to **Merchello → Catalog & Marketing → Gift Cards** to manage issued cards, balances, statuses (`Inactive`, `Active`, `Depleted`, `Expired`, `Suspended`, `Cancelled`), and immutable ledger transactions (`Activation`, `Redemption`, `Reload`, `Refund`, `Adjustment`, `Expiration`, `Transfer`, `Cancellation`).
2. Click **Issue Gift Card** (single Digital, Physical, or Store Credit card) or **Bulk Generate** to mint promotional batches with optional prefixes and expiration dates. Tick **Can be reloaded** if you want to add money to the card later. It is off by default and cannot be chosen afterwards.
3. Select any card to **Reload** (only when it can be reloaded), **Adjust Balance**, **Suspend**, or **Cancel**—every mutation appends a `GiftCardTransaction`.
4. Drop Merchello's self-hosted **`<merchello-gift-card-balance>`** widget (or `@await Component.InvokeAsync("MerchelloGiftCardBalance")`) onto any storefront page so shoppers can check balances anytime ([Web Components Reference](../widgets/web-components.md#merchello-gift-card-balance)).

## 1-Click Store Credit at Checkout & Account Portal

Reloadable `GiftCardType.StoreCredit` cards issued directly to a customer (for example via Backoffice [Returns & RMA](../orders/returns-and-rma.md) store-credit settlements or `IGiftCardService.CreateGiftCardAsync`) automatically power **1-Click Store Credit** with zero duplicate ledger tables:

- **Account Portal Balance Summary:** `<merchello-account-portal>` displays an **Available Store Credit** summary banner (total active balance grouped by currency) alongside **Store Credit** and **Gift Card** badges in the customer's Gift Cards tab (`GET /api/merchello/account/gift-cards`).
- **Cards sent to an email address:** Anybody can register with somebody else's address. A card that was sent to an address, and not issued to the customer, is therefore only listed when the member proved that the address is theirs. Setting a password with the link from the **Forgot password** email or from an [account invitation](../customers/customer-management.md) proves it (Umbraco's `EmailConfirmed`). Without that, the card can still be spent with its code.
- **1-Click Checkout Application:** When a signed-in member has active, PIN-free `GiftCardType.StoreCredit` matching the active checkout currency, Checkout automatically displays a **Store Credit** card in the Order Summary with one-click **Apply Store Credit** (`POST /api/merchello/checkout/gift-cards/apply-store-credit`) and **Remove** (`DELETE /api/merchello/checkout/gift-cards/store-credit`) controls.
- **Security & FIFO Guarantees:** Both endpoints enforce CSRF validation (`StorefrontCsrfValidator`), authenticated member ownership, and currency matching; raw store credit codes are never exposed in responses; expiring credits are consumed first (FIFO by `ExpirationDate`); signing out or switching accounts automatically prunes account-bound store credit from the checkout session; and standard gift card guards (no buying gift cards with store credit, recurring payment method required for subscriptions) apply consistently.

!!! warning "GDPR & Zero-Secret Safety"
    When a customer requests GDPR Right-to-Erasure (`ICustomerPrivacyService.EraseCustomerAsync`), Merchello scrubs recipient names, emails, and personal messages from gift cards while preserving accounting ledger balances and transaction amounts.

## Developer Usage (`IGiftCardService`)

```csharp
// Issue store credit to a customer
var created = await giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
{
    CardType = GiftCardType.StoreCredit,
    InitialBalance = 50.00m,
    CurrencyCode = "GBP",
    IssuedToCustomerId = customer.Id,
    RecipientEmail = customer.Email,
    RecipientName = customer.FirstName,
    ActivateImmediately = true,
    ExpirationDate = DateTime.UtcNow.AddYears(1)
}, cancellationToken);

// Credit a refund directly back onto a gift card
await giftCardService.RefundToGiftCardAsync(new RefundToGiftCardParameters
{
    GiftCardId = giftCardId,
    Amount = 25.00m,
    InvoiceId = invoiceId,
    Description = "Partial return credited to store credit",
    PerformedBy = currentUserName
}, cancellationToken);
```

### REST API Reference

| Surface | Endpoints |
| --- | --- |
| **Storefront Checkout (`/api/merchello/checkout/gift-cards`)** | `GET ""`, `POST /check-balance`, `POST /apply`, `POST /apply-store-credit` *(authenticated 1-click FIFO store credit)*, `DELETE /store-credit`, `DELETE /{giftCardId:guid}` *(10 req/min/IP + 5-failure PIN lock)* |
| **Customer Portal (`/api/merchello/account`)** | `GET /gift-cards` *(cards issued to the member's customer, and cards sent to their confirmed address)* |
| **Backoffice (`/umbraco/api/v1/gift-cards`)** | `GET ""`, `POST /search` *(the same search, in the body)*, `GET /{id}`, `POST /by-code` *(code in the body)*, `POST /{id}/reveal-code`, `POST ""`, `POST /bulk`, `POST /{id}/activate`, `POST /{id}/suspend`, `POST /{id}/cancel`, `POST /{id}/reload`, `POST /{id}/adjust`, `GET /{id}/transactions`, `GET /purchased/{invoiceId}` *(bought cards that wait for staff)*, `POST /purchased/{invoiceId}/issue` *(`{ lineItemId, issuanceIndex }`; `409` when the card was issued already)* |

!!! info "Full codes in the Backoffice API"
    `code` is only filled in the responses of `POST ""` and `POST /bulk`. Everywhere else it is `null`, and `maskedCode` has the last four characters. `POST /{id}/reveal-code` returns the full code, needs `Merchello.GiftCards.ViewCodes`, and writes an audit entry each time. To find a card by its code, use `POST /by-code` with `{ "code": "…" }`. To search for a code that a customer typed or read out, use `POST /search` with `{ "search": "…", "page": 1, "pageSize": 25 }`, as the Backoffice does. `GET /by-code/{code}` and `GET ?search=` still work, but put the code into the logs of web servers and proxies.

!!! tip "Split-Tender Safety & Abandoned Redirect Reversal"
    If a primary payment method is declined after a gift card was redeemed for split-tender checkout, Merchello voids the captured gift card payment and immediately credits the balance back. If that credit fails, Merchello tries again, also after a restart. If the card was cancelled or has expired in the meantime, a note on the order asks staff to give the customer the money back another way. If the gateway's answer never arrives, the gift card stays redeemed until the payment is settled either way (see [Unconfirmed payments](../payments/payment-system-overview.md#unconfirmed-payments)). If a shopper abandons a hosted redirect or 3DS challenge after applying a gift card, `UnpaidInvoiceExpirationJob` automatically refunds the gift card balance and releases reserved inventory once the invoice expires.

### AI & Automation Integration

- **`Umbraco.Automate`:** Triggers on `Gift Card Created` / `Gift Card Redeemed`, plus the **`Issue Gift Card`** action.
- **`Umbraco.AI`:** Query card balances and history via `GetGiftCardTool` and `SearchGiftCardsTool`.

## Related Guides

- [Widgets Overview](../widgets/index.md) · [Customer Account Portal](../storefront/drop-in-widgets.md)
- [Checkout Flow](../checkout/checkout-flow.md) · [Automation Actions](../automation/actions.md) · [GDPR & Privacy](../customers/gdpr-and-privacy.md)
