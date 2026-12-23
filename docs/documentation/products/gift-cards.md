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

- **Non-taxable at purchase (`LineItemType.GiftCard = 5`):** Purchasing a gift card is treated as a cash-equivalent store-credit exchange (`0%` tax at purchase); standard product/shipping VAT or sales tax applies when the recipient redeems the balance toward goods.
- **Issued when the order is paid:** Purchased gift cards are issued as soon as the invoice is fully paid. If the order is on hold because of a late or second payment, they are issued when staff release the order.
- **Currency enforcement:** Gift cards are issued in a specific ISO 4217 currency (`CurrencyCode`) and can only be redeemed against orders in the matching currency.
- **PIN hashing & brute-force protection:** Optional PINs are stored hashed (never plaintext). Both `/checkout/gift-cards/apply` and `/check-balance` share a per-IP rate limit (`10 req/min/IP`) plus `GiftCardPinFailureTracker`, locking out a card after **5 failed PIN attempts within 15 minutes**.
- **Automated expiration & emails:** `GiftCardExpirationJob` runs hourly across every active store via `MultiStoreBackgroundJobHelper`, marking expired cards and dispatching the `gift_card.delivered` and `gift_card.expiring` (7-day warning) email topics.

## Merchant Setup (Backoffice First)

1. Navigate to **Merchello → Catalog & Marketing → Gift Cards** to manage issued cards, balances, statuses (`Inactive`, `Active`, `Depleted`, `Expired`, `Suspended`, `Cancelled`), and immutable ledger transactions (`Activation`, `Redemption`, `Reload`, `Refund`, `Adjustment`, `Expiration`, `Transfer`, `Cancellation`).
2. Click **Issue Gift Card** (single Digital, Physical, or Store Credit card) or **Bulk Generate** to mint promotional batches with optional prefixes and expiration dates.
3. Select any card to **Reload**, **Adjust Balance**, **Suspend**, or **Cancel**—every mutation appends a `GiftCardTransaction`.
4. Drop Merchello's self-hosted **`<merchello-gift-card-balance>`** widget (or `@await Component.InvokeAsync("MerchelloGiftCardBalance")`) onto any storefront page so shoppers can check balances anytime ([Web Components Reference](../widgets/web-components.md#merchello-gift-card-balance)).

## 1-Click Store Credit at Checkout & Account Portal

Reloadable `GiftCardType.StoreCredit` cards issued directly to a customer (for example via Backoffice [Returns & RMA](../orders/returns-and-rma.md) store-credit settlements or `IGiftCardService.CreateGiftCardAsync`) automatically power **1-Click Store Credit** with zero duplicate ledger tables:

- **Account Portal Balance Summary:** `<merchello-account-portal>` displays an **Available Store Credit** summary banner (total active balance grouped by currency) alongside **Store Credit** and **Gift Card** badges in the customer's Gift Cards tab (`GET /api/merchello/account/gift-cards`).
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
| **Customer Portal (`/api/merchello/account`)** | `GET /gift-cards` *(authenticated member's assigned cards)* |
| **Backoffice (`/umbraco/api/v1/gift-cards`)** | `GET ""`, `GET /{id}`, `GET /by-code/{code}`, `POST ""`, `POST /bulk`, `POST /{id}/activate`, `POST /{id}/suspend`, `POST /{id}/cancel`, `POST /{id}/reload`, `POST /{id}/adjust`, `GET /{id}/transactions` |

!!! tip "Split-Tender Safety & Abandoned Redirect Reversal"
    If a primary payment method is declined after a gift card was redeemed for split-tender checkout, Merchello voids the captured gift card payment and immediately credits the balance back. If the gateway's answer never arrives, the gift card stays redeemed until the payment is settled either way (see [Unconfirmed payments](../payments/payment-system-overview.md#unconfirmed-payments)). If a shopper abandons a hosted redirect or 3DS challenge after applying a gift card, `UnpaidInvoiceExpirationJob` automatically refunds the gift card balance and releases reserved inventory once the invoice expires.

### AI & Automation Integration

- **`Umbraco.Automate`:** Triggers on `Gift Card Created` / `Gift Card Redeemed`, plus the **`Issue Gift Card`** action.
- **`Umbraco.AI`:** Query card balances and history via `GetGiftCardTool` and `SearchGiftCardsTool`.

## Related Guides

- [Widgets Overview](../widgets/index.md) · [Customer Account Portal](../storefront/drop-in-widgets.md)
- [Checkout Flow](../checkout/checkout-flow.md) · [Automation Actions](../automation/actions.md) · [GDPR & Privacy](../customers/gdpr-and-privacy.md)
