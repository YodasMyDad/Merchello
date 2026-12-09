---
title: Gift Cards & Store Credit
description: Issue digital, physical, and store-credit gift cards with full ledger history, split-tender checkout redemption, GDPR anonymization, and AI/Automate support.
---

# Gift Cards &amp; Store Credit

Gift cards drive upfront cash flow, holiday revenue, and frictionless customer-service credits—without forcing customers to pay only with a single voucher when their order exceeds the card balance.

Merchello ships a complete **Gift Card &amp; Store Credit ledger** (`IGiftCardService` + `GiftCardPaymentProvider`) supporting digital, physical, and store-credit cards, **split-tender checkout** (gift card balance + remaining amount on Stripe/PayPal/etc., or `$0` completion when the gift card covers 100%), Backoffice management, Customer Account Portal balance checks, GDPR anonymization, and `Umbraco.AI` / `Umbraco.Automate` integrations.

## Gift Card Issuance &amp; Split-Tender Redemption Flow

```mermaid
flowchart LR
    Issue["Issue Gift Card\n(Backoffice, Checkout Purchase,\nor Automate Action)"] --> Active["Active Gift Card\nSecure Code + Immutable Ledger\n(merchelloGiftCards + Transactions)"]
    Active --> Apply["Shopper Applies Code at /checkout"]
    Apply --> Check{"Covers 100%\nof Order Total?"}
    Check -- Yes --> Zero["Complete via Gift Card\n($0 Remaining Due)"]
    Check -- No --> Split["Split-Tender Checkout\nRedeem Gift Card Balance +\nCharge Remainder on Selected Gateway"]
    Split --> Refund["Order Refund / Cancel\nRestores Gift Card Balance Atomically"]
```

## Merchant Setup (Backoffice First)

1. Navigate to **Merchello &gt; Sales &gt; Gift Cards** to view issued cards, active balances, statuses (`Inactive`, `Active`, `Depleted`, `Expired`, `Suspended`, `Cancelled`), and immutable ledger transactions.
2. Click **Create Gift Card** to issue a Digital, Physical, or Store Credit card directly (setting currency, initial balance, optional recipient email/name, personal message, and optional expiration date).
3. Use **Reload**, **Adjust Balance**, or **Suspend / Reactivate** inside any Gift Card detail drawer—every mutation records an audited `GiftCardTransaction`.
4. To let shoppers buy gift cards on your storefront, mark a product as a Gift Card product; once paid, Merchello activates the card and sends the recipient email automatically.

!!! warning "GDPR &amp; Zero-Secret Safety"
    When a customer requests GDPR Right-to-Erasure (`ICustomerPrivacyService.EraseCustomerAsync`), Merchello scrubs recipient names, emails, and personal messages from gift cards while preserving accounting ledger balances and transaction amounts.

## Developer Customization (C#)

```csharp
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
```

### Storefront Checkout Gift Card Endpoints

- `GET /api/merchello/checkout/gift-cards` — returns applied gift cards and recalculated remaining balance due for the active checkout session
- `POST /api/merchello/checkout/gift-cards/apply` — validates and applies a gift card code (and optional PIN) to the active checkout session (shares a per-IP rate-limit bucket with `check-balance` and enforces a per-card lockout after 5 failed PIN attempts per 15 minutes)
- `DELETE /api/merchello/checkout/gift-cards/{giftCardId}` — removes an applied gift card from the session
- `POST /api/merchello/checkout/gift-cards/check-balance` — anonymous, non-enumerating balance check (shares the per-IP rate-limit bucket and per-card PIN lockout)

!!! tip "Split-Tender Safety &amp; Abandoned Redirect Reversal"
    If a primary payment method is declined after a gift card was redeemed for split-tender checkout, Merchello voids the captured gift card payment and immediately credits the balance back (leaving the invoice `Unpaid` and retryable). If a shopper abandons a hosted redirect or 3DS challenge after applying a gift card, `UnpaidInvoiceExpirationJob` automatically refunds the gift card balance and releases reserved inventory once the invoice expires.

### AI &amp; Automation Integration

- **`Umbraco.Automate`:** Trigger workflows on `Gift Card Created` and `Gift Card Redeemed`, or automatically reward VIP customers with the **`Issue Gift Card`** action!
- **`Umbraco.AI`:** Query card balances and history via `GetGiftCardTool` and `SearchGiftCardsTool`.

## Related Guides

- [Drop-In Widgets &amp; Customer Account Portal](../storefront/drop-in-widgets.md)
- [Checkout Flow](../checkout/checkout-flow.md)
- [Automation Actions](../automation/actions.md)
- [GDPR, Privacy &amp; Merging](../customers/gdpr-and-privacy.md)
