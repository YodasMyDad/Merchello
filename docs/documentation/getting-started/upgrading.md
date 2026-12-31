---
description: Upgrade Merchello from v1.x, 2.x, or 3.x to 2.x (Umbraco 17 LTS), 3.x (Umbraco 18), or 4.x (Umbraco 19 / .NET 11), including automated Upgrade Assistant, pre-flight CLI scanner, breaking changes, and security hardening.
---

# Upgrading Merchello (v1.x / 2.x / 3.x to 2.x / 3.x / 4.x)

Merchello uses **sequential major versions** — one dedicated release line per Umbraco CMS major version — with all **11** NuGet packages (`Umbraco.Community.Merchello`, `.Core`, `.Core.Sqlite`, `.Core.SqlServer`, `.AI`, `.Automate`, `.Search`, `.uSync`, `.Deploy`, `.Testing`, `.StarterSite`) published in lockstep:

| Merchello Line | Branch | Umbraco CMS | `Umbraco.AI.Core` *(optional)* | `Umbraco.Automate.Core` *(optional)* | Target |
| --- | --- | --- | --- | --- | --- |
| **`2.x`** | `v17/main` *(tracked by `main`)* | `[17.4.0, 18.0.0)` (Umbraco 17 LTS) | `[17.9.0, 18.0.0)` | `[17.6.0, 18.0.0)` | `net10.0` |
| **`3.x`** | `v18/main` | `[18.0.0, 19.0.0)` (Umbraco 18) | `[18.9.0, 19.0.0)` | `[18.6.0, 19.0.0)` | `net10.0` |
| **`4.x`** | `v19/main` | `[19.0.0, 20.0.0)` (Umbraco 19) | `[19.0.0, 20.0.0)` | `[19.0.0, 20.0.0)` | `net11.0` |

!!! info "Why separate `2.x` (Umbraco 17), `3.x` (Umbraco 18), and `4.x` (Umbraco 19) packages?"
    Each Umbraco major release introduced binary- or platform-level breaking changes: Umbraco 18 renamed `IEfCoreScope<T>` → `IEFCoreScope<T>`, replaced Swashbuckle with `Microsoft.AspNetCore.OpenApi`, expanded `IPublishedElement`, and renamed `ContentFinderByUrlNew` → `ContentFinderByUrl`; Umbraco 19 targets `.NET 11` (`net11.0`), switches Backoffice auth to `httpOnly` cookies, splits single/multi property editor UIs, and updates `BlockEditorConverter.ConvertToElement`. Dedicated major lines let NuGet resolve the exact compatible build automatically while maintaining **100% EF Core migration parity** across `2.x`, `3.x`, and `4.x`.

## Automated v1 → v2 Upgrade Tools

### 1. Pre-Flight CLI Scanner *(Run Before `dotnet build`)*

Run [scripts/upgrade-v1-to-v2.ps1](https://github.com/YodasMyDad/Merchello/blob/main/scripts/upgrade-v1-to-v2.ps1) before building to catch compile-time and source-file issues:

```powershell
# Audit repository (add -Json for CI output)
.\scripts\upgrade-v1-to-v2.ps1 -Path C:\Projects\MyStore

# Optional: apply safe local source fixes (bumps Merchello 1.x refs and adds --color-*-rgb vars)
.\scripts\upgrade-v1-to-v2.ps1 -Path C:\Projects\MyStore -ApplyFixes -TargetVersion <2.x-version>
```

Checks `.csproj`/`Directory.Packages.props` (Umbraco `>= 17.4.0`, Merchello `1.x` refs, 9 removed transitive packages), C# APIs (`GetDownloadLinkExpiryDays()`, `WorldPayValue.Amount`, `QuotedShippingCost`, `IPresenceTrackingService`, `SectionAccessContent`, duplicate `AddMerchello()`, custom `IOrderGroupingStrategy` notifications, updated interfaces), Razor/JS checkout/email overrides, and `appsettings*.json` hygiene.

### 2. Interactive Backoffice Upgrade Assistant *(Runs Automatically on First 2.x Boot)*

On first boot, `RunMerchMigration` detects `v1.x` schemas (`Initial` / `AddAutoDiscountConfigToProductFeed` with no v2 migrations applied), records upgrade state, and **auto-pauses `UnpaidInvoiceExpirationJob`** to protect legacy unpaid checkout invoices. Opening **Merchello** as an Administrator launches the 4-step **Upgrade Assistant** (re-openable anytime from **Overview** or **Health Checks** via `v1-upgrade-readiness`):

| Step | Checks | 1-Click Actions / Guidance |
| --- | --- | --- |
| **1. Permissions & Mode** | Non-Admin groups missing `Merchello.Section`; preserved Store Mode (`Advanced` vs `Simple`) | Grant `Merchello.Section` + granular permission preset (`Full Access`, `Store Manager`, `Catalog Editor`, `Order Fulfilment`, `Read-Only`). |
| **2. Settings, Secrets & Invoices** | v1 merchant `appsettings.json` keys; plaintext provider/webhook/FTP/UCP secrets; legacy unpaid invoices | **Import to Backoffice Settings**, **Encrypt All Secrets Now** (`dp::v1::`), **Protect Legacy Invoices & Resume Job** (or **Allow Auto-Expiration & Resume**). |
| **3. Security & Providers** | `DownloadTokenSecret` (digital products); WorldPay `webhookSecret`; Stripe/Mollie test-mode keys; Braintree currencies; Supplier Direct SFTP `HostFingerprint`; webhook SSRF/redirects/`FormUrlEncoded`; Data Protection persistence | **Generate 64-Char Secret**, inline **Save WorldPay Secret**, live SSH.NET **Fetch & Pin Fingerprint**, direct edit links. |
| **4. Views, Extensions & Finish** | `~/Views/Checkout/*`, custom `IPaymentProvider`/JS adapters, `~/Views/Emails/*`, custom `IOrderGroupingStrategy` | Exact `file:line` findings + copyable `<merchello-checkout>` / `window.MerchelloPaymentAdapters` snippets. |

## Quick Triage: What Affects Your Upgrade?

| Your Setup | What Affects You | Action Needed |
| --- | --- | --- |
| **Standard store** (default views, no custom C# providers) | Automatic EF Core migrations (45 in total, 43 of them added after v1.x); existing stores stay in Advanced Mode | Back up DB, update NuGet packages, boot app ([Step-by-Step Checklist](#step-by-step-upgrade-checklist-v10x-v200)). |
| **Non-Admin editors, managers, or API users** | Dedicated `SectionAccessMerchello` policy (was `SectionAccessContent`) | Grant **Merchello** section under **Users → User Groups** ([§1](#1-backoffice-signalr-authorization-policy)). |
| **Custom `~/Views/Checkout/*` or payment adapters** | Checkout rewritten from Alpine.js to self-hosted Light-DOM Lit | Update overridden views/RGB CSS vars and `window.MerchelloPaymentAdapters` ([§2](#2-checkout-frontend-rewrite-alpinejs-removed-light-dom-lit)). |
| **Digital products, SFTP, WorldPay/Braintree, multi-node** | Fail-closed security defaults & Data Protection encryption | Set `DownloadTokenSecret` (≥32 chars), SFTP `HostFingerprint`, WorldPay `webhookSecret`, persistent Data Protection keys ([§3](#3-fail-closed-security-operational-hardening)). |
| **Upgrading within `2.x`, `3.x`, or `4.x`** | Your code keeps compiling and migrations run by themselves, but some things behave differently, and a few need a check | Follow [Upgrading to 2.17.0, 3.17.0 or 4.17.0](#this-release). |
| **Upgrading Umbraco 17 (`2.x`) → Umbraco 18 (`3.x`)** | Umbraco 18 binary-breaking APIs (`IEFCoreScope<T>`, native OpenAPI, `ContentFinderByUrl`) | Update NuGet packages to `3.x` and custom C#/TS code ([Umbraco 17 → 18](#upgrading-from-umbraco-17-v2x-to-umbraco-18-v3x)). |
| **Upgrading to Umbraco 19 (`4.x` / `.NET 11`)** | Direct upgrades from `v1.x`, `2.x`, or `3.x` (one-way DB upgrade), `.NET 11` runtime, cookie-based backoffice auth, split property editors, `uSync/v19/` | Follow [Upgrading to Umbraco 19 (`v4.x`)](#upgrading-to-umbraco-19-v4x) below. |

---

## Upgrading to 2.17.0, 3.17.0 or 4.17.0 { #this-release }

For shops on 2.16.0, 3.16.0, 4.16.0 or earlier. The content is the same for Umbraco 17 (`2.x`), 18 (`3.x`) and 19 (`4.x`). This release corrects faults in privacy, payments, tax, imports and shops with several stores. There are no database migrations, and your own code keeps compiling. Install [2.17.5, 3.17.5 or 4.17.5](#new-in-2175) right away: it has everything below.

Most shops are done after the first list. If you come from a version before 2.15.0, 3.15.0 or 4.15.0, follow [that section](#upgrading-to-2150) as well.

### Before You Upgrade { #before-2170 }

1. **Back up three things: the database, the site files and the [Data Protection keys](./go-live-checklist.md).** On SQLite, stop the site first and then copy the database file. Keep this backup: you may need it for the [check of earlier erasures](#check-customer-data).
2. **Finish imports that are waiting.** An import that somebody prepared but did not start keeps its settings, but check its preview again after the upgrade.
3. **Finish or note open orders with a bundle** before you change that bundle. Orders from before the upgrade still follow the catalogue. New orders remember their own parts.

### After You Upgrade { #after-2170 }

**Everybody**

1. **Reload every Backoffice page that was open** before you save anything.
2. **Check your cart email opt-outs** ([below](#check-cart-opt-outs)). 2.16.0 deleted some of them.
3. **Check earlier customer exports and erasures** ([below](#check-customer-data)).
4. **Open Health Checks.** It now reports two default stores and a refused Shopify access token.
5. **Look at the email list in the Backoffice** (**Emails**). Without a mail server, emails now wait for up to seven days and say why. Earlier versions called them *sent*, although they never left.
6. **Look for paid orders without a shipment.** An order that an older version never sent to your fulfilment provider is not sent by the upgrade.
7. **Clear your CDN or proxy cache** for `/api/merchello/storefront/reviews/photos/` when customers can add photos to reviews. Merchello now removes hidden camera data, such as where a photo was taken, but a cache can still hold the old files.

**Only if you use it**

| You use | Do this |
| --- | --- |
| Imports of products | [Check the prices](#check-imported-prices) of imports made with the option *GROSS*. |
| Imports of orders, with prices that include tax | [Find those orders](#check-imported-orders). They are not changed automatically. |
| Several stores | [Check which store is the default](#check-the-default-store), and look at the open orders of archived stores. |
| A fulfilment provider (3PL) with several stores | Check the provider of each warehouse and supplier. A paid order whose store has no account at that provider now shows as not sent, with the reason. A store that ships by hand from a shared warehouse needs a warehouse of its own without a provider. |
| Staff without **View Customers** | They no longer see customer data in the email and webhook logs, the waiting list, gift cards, reviews and the audit trail. Give their group **View Customers** if they need it. API keys work the same way. |
| Webhooks with your own headers | Look at each header once. One that was saved again or renamed in an earlier version may have lost its value, and the receiver got `********`. Enter it again. |
| Automations | *Invoke Merchello Action* on an invoice or a product now needs **Edit Orders & Payments** or **Edit Catalog** instead of **Edit Store Settings**: check the user of the automation. Orders that an automation cancelled can still have an open invoice. Cancel these by hand, or the customer keeps getting reminders. |
| Umbraco Automate | Its run history can hold customer data and is not cleaned by an erasure. Shorten how long it is kept ([GDPR](../customers/gdpr-and-privacy.md)). |
| Mollie | [Check your Mollie payments](#check-mollie-payments). Earlier versions missed some. |
| Payment links | Links that were left open on cancelled or refunded orders are now shown on the order. Close them there. |
| Braintree with 3D Secure required | A card that cannot be looked up at Braintree is refused. Test one payment. |
| Shop Pay | Refunds and disputes made in Shopify are only booked when Shopify accepts your **Admin API Access Token**. Health Checks says when it does not. |
| FedEx outside the euro and US dollar | Rates can appear that were missing until now, for example in the UK and Switzerland. Check your markup. |
| PayPal | Refunds and disputes with an accent or apostrophe in the event were refused. Send them again from the webhook log at PayPal. |
| Draft orders in another currency than the store, or made with **Duplicate** | Check the amounts before you send them. |
| Digital products | A paid order with a download and a typed-in item is no longer completed by itself. Send the item and complete the order. |
| Product addresses with capitals or a slash at the start or end | They gave a 404. Save the product again. When two products have the same address, change one. |
| Tax groups | If you once deleted a tax group that delivery used, check the tax on delivery. Such a group can no longer be deleted. |
| AI assistants (MCP) | Changing a market also needs **Edit Catalog**, and reading gift cards also needs **View Discounts & Upsells**. Bundle proposals that were waiting must be made again. |
| Product feeds with margin labels | In a shop with tax-inclusive prices, the labels change. They now compare the cost with the price without tax. |
| Reviews that you imported with their photos | Hidden camera data is taken out of the photos, also of those that you imported earlier ([2.17.5](#new-in-2175)). Clear your CDN or proxy cache of the media library. |
| Your own addresses for Google's category lists (`TaxonomyUrls`) | An address that redirects, or needs more than 15 seconds, no longer works, and the list in the product editor stays empty. Enter the final address. |

#### Cart emails: opt-outs that were deleted { #check-cart-opt-outs }

2.16.0, 3.16.0 and 4.16.0 removed finished carts after 90 days, together with the opt-out of a shopper who had clicked **Unsubscribe** in a cart email. **These opt-outs cannot be restored.** From now on they are kept.

A customer with a record in your shop keeps *Accepts marketing: no*. A guest without one can get cart emails again. Choose one:

- Switch on **Require Marketing Consent** in the abandoned cart settings. Then only shoppers who agreed get cart emails.
- Or restore the database backup from before 2.16.0 somewhere else and look up who unsubscribed (`SELECT DISTINCT Email FROM merchelloAbandonedCheckouts WHERE IsUnsubscribed = 1`). For each address, open the customer, or create one. Switch **Accepts marketing** on and save, then switch it off and save. Only a choice that was saved counts.

If you never ran 2.16.0, 3.16.0 or 4.16.0, nothing was deleted.

#### Customer exports and erasures { #check-customer-data }

An order can have the email address of another customer, for example when somebody paid with their partner's wallet. Until now, a data export of the first customer then also contained data of the second one, and an erasure also changed or deleted data of the second one: carts, gift cards, drafts, reviews and emails.

This matters only if you exported or erased customers. This query lists the orders with the address of another customer:

```sql
SELECT i.InvoiceNumber, i.DateCreated, i.CustomerId, i.BillingEmail, i.ShippingEmail, c.Email AS OtherCustomer
FROM merchelloInvoices i
JOIN merchelloCustomers c
  ON c.Id <> i.CustomerId
 AND (LOWER(c.Email) = LOWER(i.BillingEmail) OR LOWER(c.Email) = LOWER(i.ShippingEmail))
ORDER BY i.DateCreated;
```

- **Exports:** did you export a customer whose ID is in the list? Then the file may contain data of the customer in the last column. Ask for the file to be deleted, make a new export, and decide whether you must report it.
- **Erasures:** an erasure removes the address from the order, so the query no longer finds it. Run it on a backup from before the erasure. What was removed from the other customer can only come from that backup.

#### Prices from a product import { #check-imported-prices }

The option *GROSS (Including Tax — convert to NET)* always took the tax off. In a store whose own prices include tax, those products are now **too cheap by the tax**: 100.00 with 20% tax became 83.33. Compare a few prices with your file. To correct them, import the file again. The options now say what is in the file:

- **Store prices as they are in the file** is the default, and does what *NET* did. Imports and presets from before the upgrade keep doing this.
- **Prices in the file include tax** no longer changes the prices in such a store.
- **Prices in the file exclude tax** adds the tax in such a store.

In a customer import, the choice for rows without an email address did the opposite of what it said. Look for customers with a made-up address if you changed it.

#### Imported orders with tax-inclusive prices { #check-imported-orders }

These orders were stored as if the tax came on top. Reports show too much for them, a return suggests too much money, and an edit raises the total. New imports are correct. **Older ones are not changed automatically**, because reports you already filed may be based on them. This query lists them:

```sql
SELECT i.InvoiceNumber, i.DateCreated, i.SubTotal, i.Discount, i.Tax, i.Total
FROM merchelloInvoices i
JOIN merchelloOrders o ON o.InvoiceId = i.Id
WHERE i.PricesIncludeTax = 0 AND ABS(i.Tax) > 0 AND i.Source LIKE '%"import"%'
GROUP BY i.Id, i.InvoiceNumber, i.DateCreated, i.SubTotal, i.Discount, i.Tax, i.Total
HAVING ABS(i.SubTotal - i.Discount + SUM(o.ShippingCost) - i.Total) < 0.02
ORDER BY i.DateCreated;
```

- **You no longer need to work with them:** leave them. Remember that sales in reports for that time are too high by the tax.
- **You want them right:** revert the import under **Run History** (runs are kept for 90 days) and import the file again. Orders that were paid, shipped or returned since are kept, so treat those one by one.
- **Before a refund or an edit of such an order,** check the amount against what the customer paid.

#### The default store { #check-the-default-store }

Only for shops with several stores. Each time the settings of the first store were saved, it became a default store again, next to the one you had chosen.

1. Open **Stores**. When two stores are marked as default, press **Make this the only default store** on the right one.
2. If you made another store the default in an earlier version, orders from before you had several stores can appear in the wrong store. Make the first store the default, and then the right store again. They go back to the first store. The first store is the one with the key `default`. Records of the right store that were saved without a store, such as reviews and imported orders, go there too, so look at those first.
3. A default store uses the **global** provider accounts, not its own. Check payments and delivery of a store that you made the default. The **Provider Overrides** tab shows settings that it does not use.
4. Look at the paid orders of each store that were never sent to your fulfilment provider.
5. Look at archived stores. Their webhooks were refused until now. From this version on they finish their open orders and subscriptions, so an old order can move on after the upgrade.

### What Changes for You and Your Customers { #changes-2170 }

- **Gift cards are no longer counted as sales when they are bought,** because the sale is what the card pays for later. Reports for past periods change too. They show the cards on their own as *Gift cards sold* and *Gift cards redeemed*. Compare with what you filed.
- **Dates and times** in the Backoffice and on the account page are in the time zone of the person who looks.
- **When a wallet gives no clear answer,** the shopper is no longer told that the payment failed. The return page finds the paid order.
- **An order is refused with a message** when the shopper picks another country in the shop after the delivery address was saved. They confirm the address and go on.
- **Tax-exempt buyers** see and pay delivery without tax everywhere, also in quotes, renewals and emails.
- **Signed-in shoppers who pay with a wallet** get the order under the address of their account, not of the wallet.
- **An edit of an order uses the tax rate of the day of the sale.** TaxJar can only give today's rate. Stripe Tax does the same for a sale of more than 30 days ago.
- **A restart in the middle of a refund, or a changed bundle,** no longer leaves stock, gift cards or downloads wrong. When something could not be finished, the order has a note for staff.
- **Order numbers go on** when a shop has many older or imported numbers in another form, such as `INV-000123` next to `INV-0124`. Before, such a shop could take one new order and then no more.
- **After you switch stores,** the Backoffice asks again before unsaved changes are lost.
- **A subscription whose payment package was removed** can no longer be paused or resumed, and only be cancelled after you stopped it at the provider yourself. Otherwise the provider would go on charging ([Subscriptions](../products/subscriptions.md)).

### What Developers Must Change { #developers-2170 }

- **Dates now end in `Z`** in API answers, webhooks and exports, because they are UTC. Remove code that adds a `Z` itself or reads the value as local time.
- **Build your own code again** against the new packages. The source compiles, but some constructors have new optional parameters.
- **JavaScript payment adapters:** `teardown()` must also stop a form that is still loading ([Custom Payment Providers](../extending/creating-payment-providers.md)). Checkout error events have a new `error_type` ([Checkout](../checkout/checkout-razor.md)).
- **Your own return page or headless shop:** when the answer has `isUnknownVisitor: true`, thank the buyer without showing the order ([Checkout API](../api/checkout-api.md)).
- **Custom properties of an order** cannot use the names of Merchello's own records, such as `PaymentLink:` or `DataSync:`. The API answers `400`.
- **Import API, prices of products:** `taxPriceMode: 0` now means that the prices in the file exclude tax. In a store with tax-inclusive prices the tax is added: 100.00 becomes 120.00 with 20% tax. Send `2` to store the prices as they are, as `0` did before. In other stores nothing changes.
- **Import API, sessions:** send `sessionFingerprint` with a commit to be warned with `409` when the session changed. Saving a session without `columnMappings` keeps the mapping.
- **Webhook API:** send `********` back under the same name to keep the value of a header. Under a new name it is refused. A header that you leave out of `headers` is removed; without `headers`, all of them stay. When you change the target URL, send every value again: saved values never go to another address.
- **UCP:** a request can have 50 lines and 256 KB. `Identity Linking` is gone, because it never worked.
- **Packages that keep customer data elsewhere** can add themselves to the erasure checklist with `IExternalCustomerDataStore` ([GDPR](../customers/gdpr-and-privacy.md)).
- **The product availability widget** uses the low stock threshold of the store. A `low-stock-threshold` on your page still wins.

### New in 2.17.1, 3.17.1 and 4.17.1 { #new-in-2171 }

There is nothing to do first, and no database migration.

- **Check your invoice number template** in **Store Settings > General & Policies**. The help text named placeholders that do not exist: `{YYYY}`, `{YY}`, `{MM}`, `{DD}` and `{RAND:4}`. They are printed as they are, so an order is called `{YYYY}-00042`. Use `{Prefix}`, `{Year}`, `{Month}`, `{Day}`, `{Seq}`, `{Seq:00000}` and `{StoreKey}`, and press **Preview**. Numbers that were already given do not change.
- **Refused PayPal and Braintree payments** now tell the shopper what to do, for example to choose another card. Before, they saw a technical text.
- **Saved cards show the name of the card brand** as people know it, such as *Mastercard*, for cards saved from now on.

### New in 2.17.2, 3.17.2 and 4.17.2 { #new-in-2172 }

There is nothing to do first, and no database migration.

- **PayPal Pay Later works again when a shopper asks to save the payment method** and PayPal has not approved your business account for saving. Before, PayPal refused the whole order. Now the shopper pays, nothing is saved, and the log has a warning. The same goes for your own checkout when it asks PayPal to save. The normal PayPal button of the Merchello checkout never asks to save, so it always worked.
- **To let shoppers save PayPal,** ask PayPal to approve your account ([the two steps](../payments/saved-payment-methods.md)). Until then, you can switch off saving for PayPal in Merchello, and the box disappears.

### New in 2.17.3, 3.17.3 and 4.17.3 { #new-in-2173 }

There is nothing to do first, and no database migration.

- **Addresses stay as the shopper left them when they sign in during checkout.** This is about customers who left a basket with an address, came back as a guest and signed in at checkout. Before, the address could be gone, or **Use shipping address as billing address** was no longer ticked and the payment form did not open.
- **A different billing address no longer replaces the delivery address.** Before, this could happen when a customer came back to their basket in another browser or a new session. The page showed the billing address as the delivery address, and an order placed like that is sent there. Orders that were already placed do not change.
- **Your own checkout page:** read `GET /api/merchello/checkout/state` after a sign-in and fill in the form from it, because the basket can have come back with addresses. `shippingSameAsBilling` is now `false` when the basket has two different addresses.

### New in 2.17.4, 3.17.4 and 4.17.4 { #new-in-2174 }

There is no database migration. One thing to check afterwards: [lost subscriptions](#check-lost-subscriptions).

**Fixed at checkout**

- **An order no longer ends a subscription to news and offers by itself.** Before, a subscriber who placed an order without touching the box, or in a shop that does not show it, was no longer subscribed afterwards.
- **The box for news and offers also counts while a card form is open.** Before, ticking or unticking it after the form had opened was not saved, so a shopper who changed their mind stayed subscribed.
- **On a shared computer, the next customer no longer gets the details of the previous one.** When a guest leaves an address and somebody else signs in, the items stay. The address, notes, gift message and gift cards of the guest are taken out, also from the page. Reminder emails for that basket no longer go to the guest.
- **What a guest typed is kept when they sign in.** If their own older basket has no address yet, it gets the one they just typed, with the notes and the way of delivery.
- **Pickup and delivery can no longer be mixed up between two browsers.** Before, a customer who chose pickup on their phone and went on at their computer could get an order that was to be delivered to the address of the shop, or pay for delivery of an order they collect.
- **Choosing delivery again after pickup brings back the address and the delivery instructions.** This also works when the pickup location was closed in the meantime.
- **A checkout page that is still open saves its address again when the customer starts another basket in a second browser.** Before, the card form said that the billing name was missing, although the form was filled in.
- **The card form opens by itself once the order can be placed.** This is about a page that opened with a problem, for example a pickup location that was closed or had no stock. Before, when the shopper chose another location or delivery and the total stayed the same, the place of the card form stayed empty until they pressed **Pay**.
- **With pickup, the page says that an order cannot be picked up at that location.** Before, it talked about the delivery address, or said nothing after **Pay**.
- **A basket link shows two different addresses as two.** This is about reminder emails and links from AI assistants.
- **Pressing the button of a reminder link several times at once always works.**

**Fixed elsewhere**

- **On SQLite, creating an account or signing in could hang for about ten minutes** when something else was saved at the same moment. SQL Server never had this.
- **A payment provider that sends its answer very slowly is now stopped at the time limit.** Before, the limit did not count while an answer was coming in.

**Your own checkout page:** `POST /api/merchello/checkout/addresses` has a new optional field, `hasExplicitMarketingPreference`. Send `false` when the shopper did not touch the box and it is not ticked. Without the field nothing changes: `acceptsMarketing: false` then ends a subscription.

`POST /api/merchello/checkout/sign-in` has one too, `areDetailsTypedHere`. Send `true` when the shopper typed the address on the page that signs in, so that it stays. When the answer has `areDetailsRemoved: true`, clear your form: it shows details of somebody else, and saving them would put them in the customer's basket.

#### Lost subscriptions { #check-lost-subscriptions }

This matters only if you send news and offers to customers with **Accepts marketing**. This query lists the customers whose subscription ended with an order:

```sql
SELECT Email, FirstName, LastName, AcceptsMarketingUpdatedAtUtc
FROM merchelloCustomers
WHERE AcceptsMarketing = 0
  AND MarketingOptInLevel = 0
  AND MarketingConsentSource IN ('checkout', 'express_checkout', 'ucp')
ORDER BY AcceptsMarketingUpdatedAtUtc DESC;
```

- **Your shop never showed the box:** they all lost their subscription through this fault. Open each customer, switch **Accepts marketing** on and save.
- **Your shop shows the box, or did so before:** customers who really unticked it are in the list too, and Merchello cannot tell them apart. The same goes for customers who never confirmed when you use double opt-in. Do not switch them on without asking them.

### New in 2.17.5, 3.17.5 and 4.17.5 { #new-in-2175 }

There is no database migration. **If you take payments with Mollie, [check your Mollie payments](#check-mollie-payments) after the update.**

**Payments**

- **Merchello now receives the messages of Mollie.** Mollie sends its normal webhooks as a form, and every version until now answered them with an error. So an order was only marked as paid when the shopper came back to the shop after paying. Payments of a shopper who closed the browser, payments with a payment link, and refunds and chargebacks from the Mollie dashboard were missing. Mollie's newer, signed webhooks did work, in shops that set them up with a **Webhook Signing Secret**.
- **A payment can have two open disputes.** Before, the end of the first one closed both: the order looked settled, and gift cards from it could be used again. Now the payment stays disputed until the last dispute has ended. This works when the gateway names its disputes; WorldPay does not.
- **You can make a payment link for an order that was placed with a purchase order.** Before, the panel said that a payment was still being processed.

**Subscriptions**

- **Staff can cancel a subscription that the payment provider does not cancel,** for example because its package is gone. Stop it at the provider yourself first. Then press **Cancel** as usual, and confirm that you did ([Subscriptions](../products/subscriptions.md)).

**Several stores**

- **A change of the default store is refused when it would switch a store to other payment accounts.** The default store always uses the global provider settings. A store with settings of its own cannot become the default until you revert them to **Global**, and the message names them.
- **The default store keeps open carts from before 2.17.0,** also when its key is not `default`. Before, its guests lost them.

**Reports**

- **Customer spend no longer counts gift cards that a customer bought.** The order that is paid with the card counts. This changes the customer list, segments, the customer value reports and the average order value of a customer. A segment such as *spent more than 500* can lose members.
- **The product report no longer takes the discount on a gift card off the other products** of the order.

**Products and stock**

- **A shop that hides its stock levels no longer sends them to the browser.** Before, the page did not show them, but the number was in the source of the page, in the API and in some messages.
- **A product on open orders cannot become a bundle with separate parts.** Before, the stock that those orders had reserved stayed reserved for ever. Finish the orders first.
- **Two products can no longer get the same URL in a translation.** Before, one of the two could not be reached. Products that have the same URL now keep it until you change one.

**Reviews**

- **Photos that you imported before 2.17.0 lose their hidden camera data,** such as where they were taken. This happens once, about ten minutes after the first start. Clear your CDN cache of the media library afterwards.
- **When you erase or delete a customer, the photos of their imported reviews are deleted too.** Before, they stayed in the media library with the name of the customer. For customers that you erased earlier, look in the media library under **Products**, in the folders that start with `reviews-`.

**Backoffice**

- **Promotions of a product feed:** the start and end say that they are in your own time zone. Before, the label said UTC. The times themselves do not change.
- **Setup instructions** of tax providers are easier to read, and those of fulfilment providers are now shown.
- **When you may not do something, or are signed out,** the message says so. Before, it was `HTTP 403:`.
- **The limits for uploads count again.** Umbraco read every upload before Merchello could check who sent it and how large it was.
- **Installing sample data or the starter storefront goes on when the browser is closed.** Before, it stopped halfway and could not be finished.

**Your own storefront or code**

- `availableStock` and `maxOrderableQuantity` of `GET /api/merchello/storefront/products/{id}/availability` are `null` when the store hides its stock levels. Look at `hasStock`, and ask with the `quantity` you want. In C#, `ProductAvailabilityDto.AvailableStock` is now an `int?`.
- **If you started from the starter site,** copy `Views/Products/Default.cshtml`, `Views/Products/Partials/_ProductPurchasePanel.cshtml` and `wwwroot/scripts/storefront/product-page.js` again, or make the same changes. Your own page still puts the stock count in its source.
- `POST /umbraco/api/v1/subscriptions/{id}/cancel` answers `409` when the provider did not cancel it. `POST …/cancel-stopped` cancels it in the shop only.
- **Your own payment provider:** set `IsUnnamedDispute` on the webhook result when your gateway does not say which dispute an event is about.

#### Mollie payments { #check-mollie-payments }

This query lists the orders that a customer went to Mollie for and that have no payment in Merchello:

```sql
SELECT i.InvoiceNumber, i.DateCreated, i.BillingEmail, i.Total, i.CurrencyCode, i.IsCancelled
FROM merchelloInvoices i
WHERE i.ExtendedData LIKE '%mollie%'
  AND NOT EXISTS (SELECT 1 FROM merchelloPayments p WHERE p.InvoiceId = i.Id AND p.PaymentSuccess = 1)
ORDER BY i.DateCreated DESC;
```

1. Wait a day after the update. Mollie repeats a message that was refused for about a day, so the latest payments still come in by themselves.
2. Most orders in the list are from shoppers who changed their mind. Look in the Mollie dashboard whether the payment is **Paid**.
3. **Paid, and the order is open:** record the payment on the order by hand, and send the order.
4. **Paid, and the order was cancelled:** the customer paid for nothing. Refund it at Mollie, or place the order again.
5. Then look at **refunds and chargebacks** in the Mollie dashboard. Record the ones that Merchello does not have.

---

## Upgrading to 2.15.0, 3.15.0 or 4.15.0 { #upgrading-to-2150 }

For shops on 2.14.2, 3.14.2, 4.14.1 or earlier. The content is the same for Umbraco 17 (`2.x`), 18 (`3.x`) and 19 (`4.x`). This release corrects many faults in payments, refunds, tax, stock, subscriptions and imports, so some things work differently. Go through the two checklists, then read the parts you use.

If you come from `v1.x`, follow the [v1 checklist](#step-by-step-upgrade-checklist-v10x-v200) as well.

### Before You Upgrade

1. **Back up three things: the database, the site files and the [Data Protection keys](./go-live-checklist.md).** Without the keys, saved provider credentials cannot be read. On SQLite, stop the site first and then copy the database file.
2. **Several servers:** stop them all before the first one starts with the new version.
3. **Umbraco Deploy:** update the target site before the source site. `2.14.2` and older refuse packages from this version ([details](../extending/config-sync-and-devops.md#different-merchello-versions)).
4. **Overdue reminders:** second and later reminders were never sent since 2.0. They are now, also for old unpaid invoices: at most one a day per customer and about 50 a day per store. If you do not want that, set **Max Overdue Reminders** to `1` before you upgrade, or cancel those invoices.
5. **DataSync files** older than 30 days are deleted soon after the first start. Download what you want to keep, or raise `Merchello:DataSync:ArtifactRetentionDays`.

Three small database migrations run by themselves at the first start. If the server stops halfway, start it again and it goes on. With a very large number of orders on SQL Server this can take longer than a few minutes. Let it finish.

### After You Upgrade

**Everybody**

1. **Reload every Backoffice page that was open** before you save anything.
2. **Add the new webhook events** at your payment provider ([table below](#webhook-events-to-add)).
3. **Open Health Checks** and look at *Products Missing Warehouses*. A physical product without a stock record in a linked warehouse now shows as out of stock everywhere. Checkout already refused it.
4. **Enable the emails *Password Reset* and *Customer Account Activation*** under **Emails**. Customers need them to confirm their address.
5. **Check who may use gift cards** ([Permissions and settings](#permissions-and-settings)).
6. **Add three cookies to your cookie policy**, all `HttpOnly` and only set when needed: `MerchOwnBasketId` (30 days, a guest's own cart while they pay a quote), `Merchello.SetAsideBaskets` (30 days, a second cart) and `MerchAgentCheckout` (7 days, the checkout of an AI agent).
7. **Look at the orders on hold.** The order page now says why, and has a **Release hold** button.
8. **Look once for paid orders without a shipment.** An order that an older version forgot to send to your fulfilment provider is not sent by the upgrade.

**Only if you use it**

| You use | Do this |
| --- | --- |
| Subscriptions with physical products | New subscriptions charge delivery on every renewal. To keep renewals free of it, switch on **Free shipping on renewals** on the selling plan. |
| Avalara, Stripe Tax or TaxJar with recording switched on | Renewals and returns for store credit are now reported too, but not those from before the upgrade. Enter these at the provider, and check the tax returns you have filed. Also open and save the quotes that are still open. |
| WorldPay | Ask WorldPay to confirm that your account can use the Payments API with 3D Secure. Keep the Card Payments API enabled as well, until payments from before the upgrade can no longer be refunded. To cancel a payment when the security code or address does not match, use the setting **If Card Details Do Not Match**. |
| Shop Pay | Add an **Admin API Access Token** if you want Backoffice refunds and refund/dispute webhook enrichment; checkout now reconciles synchronous charges with `orders/paid` webhooks automatically via the per-session `sourceIdentifier` ([details](../payments/payment-providers.md#shop-pay)). |
| Mollie or WorldPay | Check open disputes by hand. A chargeback now counts as lost at once, but older ones stay open. |
| Kustom | *Pay now*, *Pay later* and *Slice it* are gone, because they opened the same page. A shop that offered only one of them keeps Kustom, with that name and fee. Set up a discount that was limited to one of them again. |
| Braintree | Test a saved card. The charge is refused when your account does not support API request keys: ask Braintree to enable them. Open each subscription with a quantity above 1 and press **Sync** ([why](../products/subscriptions.md#braintree-subscriptions-with-a-wrong-price)). |
| A restricted Stripe API key | Give it read access to PaymentIntents, refunds and subscriptions. |
| ShipBob | Check that the webhook is still enabled at ShipBob, and that the token has `orders_read`. Webhooks now create shipments, so customers can get both the *shipment created* and the *shipment shipped* email. Enable only one if you do not want both. |
| Live carrier rates | Checkout waits 10 seconds for a carrier instead of 30. For a slow carrier, raise `Merchello:CarrierQuoteTimeoutSeconds` (at most `30`). |
| DataSync or ProductSync | Remove `StaleRunTimeoutMinutes` from both sections in `appsettings.json`, or set it to `10`. With an old, higher value, imports wait that long after a crash. |
| A tax rate with three or four decimals | Enter it again. `8.875` was stored as `8.88`. |
| Merchello.Search | Rebuild the search index once. |
| Product feeds | Compare a few prices: a feed now shows what shoppers from its country pay. A page cache or CDN must include the query string in its cache key ([details](../product-feeds/product-feeds-overview.md)). |
| Several stores | Check the providers of each store. A store without its own payment settings now follows the global test mode. |
| Bulk edit → *Assign warehouses* | Check **Track stock** on products you assigned this way. It may have been switched off. |
| Post-purchase offers with an external tax provider | Look for overpaid orders with a payment *Post-purchase upsell*. While the provider was down, an older version could charge the wrong amount. |
| Automations that refund or capture in a loop | They now do so in every round, not only in the first. |
| AI assistants (MCP) | Proposals that were waiting can only be cancelled. Ask for them again. |
| The starter site | Your site owns its copy of that code. Compare it with the new template if you want the fixes. |

#### Webhook events to add

Merchello cannot add these to an existing webhook at the provider.

| Provider | Add |
| --- | --- |
| PayPal | `PAYMENT.CAPTURE.DECLINED`, `PAYMENT.REFUND.FAILED`, `BILLING.SUBSCRIPTION.UPDATED` |
| Braintree | *Refund: Failed*, `subscription_billing_skipped` |
| Revolut | `ORDER_FAILED` |
| WorldPay | `error`, `expired` |

Stores that share the global payment account no longer need a webhook each. If you keep several Stripe endpoints, enter all their signing secrets, separated by commas.

### What Changes for You and Your Customers

**Payments**

- **"We don't know" is no longer "declined".** When a gateway gives no clear answer, the customer is asked not to pay again, and the order gets a note. After 15 minutes they can choose to pay another way ([Unconfirmed payments](../payments/payment-system-overview.md#unconfirmed-payments)).
- **Late and double payments are recorded.** A payment for an order that had expired reopens it **On Hold**. An order that staff cancelled stays cancelled. Both get a note.
- **A capture takes no more than the order still owes.**
- **Orders with money on them cannot be deleted.** Refund or void first.
- **Saved cards and PayPal accounts belong to the account holder.** At checkout one is saved only when the signed-in customer owns the order.
- **A chargeback at Mollie or WorldPay** marks the invoice as charged back, holds orders that are not sent yet and takes back gift cards. When you win the dispute, the payment counts again. WorldPay sends no message for that, so look there yourself.
- **New ways to pay:** TrueLayer, and **Pay by Bank** in Stripe. Both are off until you switch them on. Payments that need 3D Secure now work with WorldPay, Shop Pay and Opayo.

**Refunds and returns**

- **A refund without a clear answer blocks other refunds of that order** until somebody looks at the gateway and records what it shows, in the **Refund** window. Staff with a refund limit cannot answer "not refunded" for their own refund.
- **A return is refunded over all payments of the order in one step.** Parts that no gateway can refund, such as a purchase order, must be confirmed by staff.
- **After a refund of a paid order, no money is asked for.** What you add to the order later is due, and only that: on the order page, in statements, reminders and payment links. When the order still had a balance due, the refund is due again ([Refunds](../payments/refunds.md)).

**Orders, stock and delivery**

- **A hold that staff placed stays** until staff release it. Shipments, payments, a fulfilment provider or a custom status no longer end it ([Orders on Hold](../orders/order-holds.md)).
- **Shipped or Completed without a shipment takes the items from stock**, and is refused when the warehouse does not have enough. If you corrected that stock by hand until now, stop doing so.
- **An order is not sent to a fulfilment provider twice.** When it is not certain that it arrived, it waits as *Fulfilment Failed* until staff confirm. An order that already has a shipment is not sent, also not with **Retry Fulfilment**. An order that was refunded in full is not sent automatically, but staff can still send it.
- **An order that could not be sent after payment** now says so, and Merchello tries again.
- **An order on hold of which a part was refunded** is sent when the hold ends, if nothing more has to be paid.
- **When the site stops right after a payment**, order emails, webhooks, renewals and sending to the fulfilment provider are finished about 15 minutes later.
- **When an edit makes an order fully paid**, everything starts that a payment starts, for example gift cards, downloads and sending.
- **Editing an order also works out its promotions again.** If a paid order becomes cheaper, refund the difference.
- **Low stock warnings** look at each warehouse the shop sells from.

**Quotes**

- **A quote is a promise.** Prices, discount, delivery and tax stay as quoted. When the buyer enters another country or region, the tax is worked out again, and they are told before they pay ([What a Payment Link Promises](../orders/draft-orders-and-quotes.md#what-a-payment-link-promises)).
- **You cannot change a quote that was ordered or is being paid.** A quote with only custom items can now be paid.
- **A custom item that is taxable needs a tax group.** You choose it in the quote. Without one no tax is added, and you now get a warning. Quotes you already saved keep their price.

**Prices and tax**

- **Prices with and without tax can be in one basket.** Each line is taxed correctly.
- **Selling abroad with destination VAT:** product pages and baskets show the price with the VAT of the shopper's country, which is what checkout charged already.
- **The shopper pays exactly the total on the page.** When the total changes at the last moment, they see the new one before anything is charged. In a foreign currency the total can differ by some cents from before.
- **When you raise a fixed delivery price,** shoppers who are in checkout keep the old one for at most 30 minutes.
- **Payment method fees** are shown including tax where prices are.
- **When your tax provider does not answer,** sales and refunds are sent again for about eight days, and post-purchase offers are refused instead of charging an estimate.

**Pages and emails for customers**

- **No cancellation email while a customer is still ordering.** Changing the email address or country in checkout replaces the unpaid order, and that used to send one.
- **An order paid with a gift card and a card** shows both payments, and no longer an amount that is still due. Order emails and invoices (PDF and HTML) do the same. They say *Remaining due* instead of *Balance After Credit*, and only when money is due.
- **A payment or download link that does not work** opens a page of your shop instead of a line of code. Somebody who must sign in first gets a button to `/account`.
- **Back in stock emails and reminders of a left basket** show the prices as in the shop, with tax where the shop shows it.
- **Statuses in email subjects** are words, such as *Ready to Fulfill* instead of *ReadyToFulfill*.

**Subscriptions**

- **Existing subscriptions keep their price** and are not charged for delivery. To change that, the customer has to subscribe again.
- **A dearer address or a higher quantity** is saved only after the customer, or staff, agrees to the new total.
- **A renewal goes on hold** when it is not clear what was paid for.

**Gift cards and downloads**

- **A gift card follows the money.** It is issued when the order is paid and not on hold, and suspended or taken back when the money goes back. When it is not clear, you decide ([When a Bought Card Is Issued](../products/gift-cards.md#when-a-bought-card-is-issued)).
- **A card can be reloaded only when you ticked *Can be reloaded*** while issuing it. Cards issued on the Gift Cards screen before had no such choice and cannot be reloaded; adjust their balance instead.
- **Full codes are hidden.** Reading one needs a permission and is recorded in the audit trail.
- **Digital parts of a bundle are delivered.** Buyers need an account for such a bundle.
- **Download links stop while an order is on hold,** and get the lost time back.

**Customers and accounts**

- **Orders placed without signing in** show in the account with the same address only after the member confirms that address. The account has a button for it. The same goes for gift cards sent to an email address.
- **A guest who signs in while a basket is being paid** keeps two baskets apart instead of getting one with everything. The other comes back afterwards.
- **Erasing a customer is refused while a payment has no clear answer,** as it is with open orders. Staff can go on with a tick box.

**Marketing and reviews**

- **The link in a recovery email opens a page with a button.** The basket is restored after the click, so mail scanners no longer count as recovered baskets.
- **An automatic upsell adds one unit, once.** What the shopper removes stays out.
- **Your own tracking scripts no longer run** on pages with a secret link, such as recovery, unsubscribe and the return from a payment. Purchases are still tracked on the confirmation page.

**Imports and Config Sync**

- **An import removes nothing without your confirmation.** Blank cells and missing pictures, variants or rates only count after you tick the box in step 4 ([What an Import Changes](../products/product-import-export.md#what-an-import-changes)).
- **Unclear rows are errors.** A number that cannot be read, an unknown warehouse or a row that fits two records is never guessed.
- **An import of your own export does not end a hold,** and a shipped order no longer becomes *Completed*.
- **Imports run one after the other,** on all servers.
- **Adding or removing a product option keeps the variants,** with their stock, SKU and price.
- **uSync and Umbraco Deploy:** a setting that is missing from a file stays as it is on the target, and a file with an error changes nothing. The files change once. uSync imports Merchello's files at every start only when `Merchello:uSync:ImportAtStartup` is `true`.

### What You May See for Old Orders

- **Reports for past periods can change.** Sales, tax and customer value go up where a paid order was lowered and the difference refunded, or where an order was paid twice and one payment refunded: that refund was subtracted twice. Customer spend goes down by store credit for returns, so customers can enter or leave a segment. If you filed tax with the old report, compare those periods.
- **Customer statements** can show other figures for customers who paid again after a refund, were refunded a part payment, or paid too much. They now close with what the invoices say is due. New line types are *Credit Reversal* and *Rounding*.
- **Orders that were refunded before the upgrade** ask for nothing when all payments together reach the total. The new rule for refunds counts from the next refund or change. Did you add an item after a refund, and is it not paid yet? Write that order down before you upgrade, because its page may no longer show the amount as due. When the customer pays, use **Record Payment**.
- **Orders on hold** can say "No reason was recorded".
- **Internal notes of older orders** can hold texts that are not meant for others. Check them before you send the order to a supplier.
- **Returns that were in `Processing`** are never sent again by themselves. Look at the gateway and answer ([Returns](../orders/returns-and-rma.md#when-a-refund-does-not-finish)).
- **Paid subscriptions that were not set up** are listed on the order. Look in the provider's dashboard before you set one up. Renewal invoices of 0.00 on the day of a skipped delivery at Stripe were made by mistake.
- **Bundles with a digital part** that were paid before the upgrade: send the files with the automation action **Regenerate Download Links**.
- **Orders placed without signing in** before the upgrade stay visible in the account.
- **Exports:** export again before you move orders or Merchello Extended files. Older files do not hold the exact amount paid or the order status.

### What Developers Must Change

**Build your own code again** against the new packages, also class libraries and packages of others that use Merchello. The source compiles, because every new interface member has a default. But constructors and some factory methods have new optional parameters, and a DLL that was built against an older version then stops with a `MissingMethodException`.

**Your own checkout page or headless shop**

- **Express wallets:** use `amount` from `GET /express-config` and `total` from `POST /express/quote`, never your own sum. Send `approvedTotal` and `approvedCurrency` with `POST /express`, and `customerData` with `/express-payment-intent`. A wallet amount below the order total is refused ([Express Checkout](../checkout/express-checkout.md#never-charge-more-than-the-wallet-showed)).
- **Before you confirm a payment**, call `POST /payment-session/check`. When a payment is refused, read `GET /payment-session/hold` ([Checkout API](../api/checkout-api.md)).
- **Keep the `idempotencyKey`** until `isPaymentAttemptOver` is `true`. `status: "unconfirmed"` is not a decline.
- **Send the total that your page shows** as `orderTotalShown` and `orderCurrencyShown` when you pay. Without them, Merchello cannot warn the shopper when the order costs something else ([Checkout API](../api/checkout-api.md)).
- **`errorMessageKey: "checkout.totalChangedPayAgain"`:** load `/state` again, show the new total and let the buyer press Pay again. For quotes, send back `basket.quoteTotal` as `quoteTotalShown` and show `formattedChangedQuoteTax`. `/draft/{token}` can answer `410`.
- **AI agent checkouts:** when `isAgentCheckout` is `true` in `/state`, call `POST /payment-session/start` when the buyer presses Pay.
- **Recovery links:** use `POST /recover/{token}` when the shopper presses a button. `GET` still works for scripts and servers, but is obsolete.
- **Subscriptions:** show `renewalTotal`, not `amount × quantity`. `PUT .../shipping-address` answers `409` with the new total when it is higher. Repeat it with `confirmedRenewalTotal`.
- **`isShippingPending`** means that the delivery cost is not known yet. Show "Calculated at checkout", not free delivery.
- **Post-purchase page:** send the preview's `total` as `shownTotal` to `/add`. `400` can mean that the total changed, and `409` with `isPending: true` that a payment is still being processed. `canRetry: true` means try later. Guests get `404`.
- **Answers that changed:** `/api/merchello/account/*` gives `404` with `code: "no_customer"` for a member without a customer, `/storefront/basket/update` gives `400` when there is no basket, and `/pay` and `/process-direct-payment` return an object with `errorMessage` instead of plain text. `paymentMethod` of an order can name more than one method.
- **Payment and download links** (`/checkout/draft/{token}`, `/api/merchello/downloads/{token}`) that do not work answer with a page when the request accepts `text/html`. Leave that out of `Accept` to get JSON.

**Your own views, emails and texts**

| Your copy of | Change |
| --- | --- |
| `Views/Checkout/_Layout.cshtml` | Put `@if (!Model.HasTokenInAddress)` around `analytics.js`, the custom script and other tracking. |
| `Views/Checkout/_OrderSummary.cshtml`, `OrderStatus.cshtml` | Add the row for `AdjustmentsAfterTax`, or the rows may not add up to the total. Show `Payments` and `AmountDue` instead of your own sum of gift cards, or an order that is paid can show an amount due. For the row *Refunded*, use `RefundedAmount` and `FormattedRefundedAmount`. An older copy keeps working without the new rows. |
| `Views/Checkout/RecoveryStatus.cshtml` | Add the button for `SignInUrl`. |
| `Views/Reviews/Submit.cshtml` | Remove the script that changes the address. With it, the page breaks on a reload. |
| The emails `LowStockAlert`, `OrderConfirmation` and `ShipmentPickedUp` | Take over the change to show the name of the warehouse instead of its ID, and to leave the customer's name out of the pickup address. Older copies keep working. |
| The three emails about a left basket | Use `AbandonedCartItems(n.LineItems, n.TotalRows)` to show delivery, discount and tax as well. |
| `Views/Checkout/PostPurchase.cshtml` | Add `data-post-purchase-subtitle` to the subtitle, so that it follows the offer. |
| The recovery page | New view `RecoveryContinue.cshtml`. Do not submit its form by script. |
| Any email template | Search for a letter directly before `@if` (`[a-z]@if`). That code is printed in the email. Change `contact us@if (…) { … }` to `contact us@{ if (…) { … } }` ([Email](../email/email-overview.md)). |
| Subscription emails | Use `sub.GetRenewalTotal()` for the amount. `sub.Amount` is one unit without delivery. |
| Order and shipment emails | Use `InvoiceLineItemsTable(items, invoice)` instead of `LineItemsTable`. |
| The order status email | `{{Reason}}` no longer has internal reasons. |
| `Price` and `ProductCard` widgets | Show the tax rate with `ToString("0.####")`. With `"0.##"`, 8.875% shows as 8.88%. |
| A widget view | End script addresses with `?v=@MerchelloAssets.Version` (`@using Merchello.Widgets`). |
| Checkout translations | Add the new keys, such as `checkout.paymentNeedsCheck`, `checkout.paymentCheckKeepsFailing`, `checkout.totalChangedPayAgain`, `checkout.quoteTaxChanged` and `checkout.recoveryContinue…`. Until you do, shoppers see the built-in text. |
| Views that show prices abroad | Pass the home rate from `GetCrossBorderHomeTaxRateAsync` to `GetDisplayPriceAdjustment` and `GetCatalogPriceDisplayMultiplier`. |
| Category pages that sort by price | Set `GetShownPricesAsync` to sort by the prices on the page ([example](./starter-site-walkthrough.md#categorycontroller)). |

**Your own providers**

| Provider | Change |
| --- | --- |
| Payment: refunds | **Return `RefundResult.Refused(...)` when the gateway clearly said no.** `Failure(...)` now means "nobody knows": the refund counts as made and blocks others until staff answer. |
| Payment: charges | Return `PaymentResult.Declined(...)` for a clear decline and `TransientFailure(...)` when you cannot tell. Use the codes `payment_not_found` and `invoice_mismatch` only when they are certain. |
| Payment: currency | A payment in another currency than its invoice is refused. When you leave `CurrencyCode` out, it is that of the invoice. |
| Payment: customer | `CustomerId` on a payment request can be empty, or the invoice ID when a card is kept for one order only. |
| Payment: captures and links | Implement `IPaymentCaptureProvider`, so that a lost capture can be repeated. `DeactivatePaymentLinkAsync` returns `true` only when nobody can pay with the link any more. |
| Payment: webhooks | A failed `WebhookProcessingResult` is answered with `500` instead of `400`, so the gateway sends the event again. |
| Payment: subscriptions | Bill `RenewalTotal`, and set `SupportsRenewalShipping`. |
| Payment: AI agents | Implement `IAgentPaymentProvider` when an agent can finish a payment with your method. |
| Payment adapter (JavaScript) | Call `onChargeSent` and `onChargeAnswered`, or return `status: "unconfirmed"`. |
| Tax with transaction recording | A request without an answer is sent again with the same reference, so a repeat must be safe. Return `Refused(...)` when nothing was recorded. Renewals come with an empty `TransactionId`. |
| Fulfilment | Return `FulfilmentOrderResult.Unclear(...)` after a timeout and `Refused(...)` after a clear no. Throw when the inventory cannot be read. |
| Shipping | Set `ShippingRateQuote.Outage` when the carrier is down. An exception in a delivery date method no longer counts as "available, no surcharge". |

The guides under [Custom Payment Providers](../extending/creating-payment-providers.md), [Tax](../extending/creating-tax-providers.md), [Fulfilment](../extending/creating-fulfilment-providers.md) and [Shipping](../extending/creating-shipping-providers.md) have the details.

**Your own handlers and services**

- **When handlers run:** handlers that can stop a change run before it, outside the database transaction (including `ProductSaving` on product updates and bulk edits). What they save stays saved when the change is stopped. `InvoiceSaving` shows the expected invoice number; the saved one can be higher. Handlers of `*Created`, `*Saved` and `*Changed` run a little later than before ([Notifications](../notifications/notification-system.md)).
- **Handlers can run twice** for the same order when the site stopped in between. Check the order or invoice ID before you do something outside Merchello. The methods of an `IOrderStatusHandler` can run twice when the database is busy: only change the order there.
- **If you removed `FulfilmentOrderSubmissionHandler` to send paid orders yourself,** Merchello now sends them after about 15 minutes. To prevent that, leave no fulfilment provider enabled, or cancel `FulfilmentSubmittingNotification` (this also stops your own calls to `IFulfilmentSubmissionService.SubmitOrderAsync`).
- **Reminders of a left basket:** `LineItems` and `FormattedTotal` in `CheckoutAbandonedFirstNotification`, `CheckoutAbandonedReminderNotification` and `CheckoutAbandonedFinalNotification` now have the prices that the checkout shows: with tax where the shop shows it, and with add-ons. `BasketTotal` is unchanged.
- **`BalanceDue`** of `CalculatePaymentStatus` no longer has money that was refunded and is not owed. That part is in the new `RefundedNotOwed`. Add the two to get the old figure.
- **`InvoicePaidByEditNotification`** is new. Listen to it as well if you listen to `PaymentCreated` or `PaymentCaptured` to find paid invoices.
- **`OrderStatusChanged`** is now also published for shipments, expired checkouts, imports and late payments. Check `SuppressCustomerMessages` before you message a customer. The shipment notifications and `InvoiceCancelledNotification` have the same property.
- **New exceptions:** `LockBusyException` when an order stays busy for 30 seconds (nothing was saved), and `StoreSettingsUnavailableException` when the settings cannot be read. Do not catch the last one to use other values.
- **An `IPriceAdjuster`** with a taxed charge gives slightly less VAT when the order has a discount, because the discount goes to the goods first. Changing or refunding an older order of this kind can move its tax by some cents. With an external tax provider the adjuster sees your shop's own tax rates. The order takes over the adjustments that the shopper saw. Your adjuster is no longer asked again when the order is made, unless the basket changed or had no adjustments.
- **Baskets:** do not set `ConcurrencyStamp` on a new basket, and clear it when you copy one under a new ID. `SaveBasketAsync` throws `DbUpdateConcurrencyException` when a stored basket is gone.
- **Saving a card from your own code:** set `SignedInCustomerId` next to `SavePaymentMethod`, or the card is kept for that order only.
- **`UpdateShippingAddressAsync`** of `ISubscriptionService` refuses a move that makes the subscription dearer. Use the overload with `ConfirmedRenewalTotal`.
- **`ImportPackageJsonAsync` and `ImportFromFolderAsync`** import the good items before they throw.
- **Your own version of a built-in service** keeps working as before, but misses the new protection against double payments and lost money. The easiest way is to derive from the built-in class. If you wrap it instead, let your class implement the extra interface as well, and pass its calls to the built-in service:

    | You replaced | Also implement |
    | --- | --- |
    | `IInvoiceService` | `ICheckoutInvoiceService` and `IInvoiceDeletionService` |
    | `ICheckoutService` | `IAgentCheckoutBuyerService` |
    | `ICheckoutPaymentsOrchestrationService` | `ICheckoutPaymentSessionCheckService` |
    | `IPaymentLinkService` | `IPaymentLinkConfirmationService` |
    | `IPaymentService` | No interface: your class must derive from `PaymentService` |

- **Changed types:** `GiftCardListItemDto.Code`, `UpdateWarehouseStockDto.Stock` and `TrackStock`, and the lists in `StoreConfigSnapshotDto` are nullable. Amounts and quantities in the settings of Automate actions are `string`, because they can hold a binding.

**API clients**

| Endpoint | What is different |
| --- | --- |
| Gift cards | `code` is `null` except in the answer that creates a card. Call `POST /gift-cards/{id}/reveal-code` when you need it. Search with `POST /gift-cards/by-code` and `/search`, because the `GET` versions put codes into server logs. |
| Refunds | An idempotency key belongs to one refund. Use a new key after a refusal. |
| Returns | `POST /returns/{id}/refund` can answer `400` after a part was refunded: read the return. Send `manualAmountPaid` for the part you paid by hand, and `unconfirmedRefunds` for a refund without an answer. Cancelling with `refundsNotMade` needs a signed-in user, so an API key gets `401`. |
| Orders | `balanceDue`, `balanceStatus` and `isOverdue` no longer count money that was refunded on a paid order. A paid order of 80 with 30 refunded had a `balanceDue` of 30, and now has 0. Webhooks, automations and AI tools have the same. A payment link for such an order is refused. The line of a gift card cannot be changed or removed. |
| Settings, stores, products | Use the new `PATCH` endpoints to change single values. `PUT` still replaces everything. When you send back a `version` that is out of date, you get `409` ([Admin API](../api/admin-api.md#changing-store-settings-and-assignments)). |
| Discounts | When you send back `dateUpdated` and somebody saved in between, you get `409`. |
| Stock | Fields that you leave out stay as they are, also `stock`. Send `expectedStock` to be warned about changes. |
| Imports | A commit clears and removes nothing unless you send `clearBlankValues` with the fingerprint from the preview. |
| Exports | There are new columns. Read by name, not by position. More than 50,000 orders give `400`. |
| Draft orders | Send the `id` of each line. A line without `id` counts as new. |
| Customers | `DELETE` answers `200` with `warnings` when something is left to do, otherwise `204`. `POST /customers/{id}/erase` gives `409` while a payment has no clear answer. |
| `POST /orders/delete` | Also returns `refused`, with the reasons. |
| Deactivating a payment link | Answers `400` when the provider does not close it. |

**Webhooks, automations and AI agents**

- **`order.status_changed`** arrives for more changes. [`reason`](../webhooks/webhooks-overview.md#orderstatus_changed-reasons) says what happened. Ignore orders you do not know: some were never paid. Automations that email customers should filter on the new status and the reason.
- **Update Order Status** no longer ends a hold when there is something to check, for example an open dispute or a missing payment. Tick **Release Holds Despite Warnings** to keep the old behaviour. Pay-later orders need this.
- **A setting that refers to an empty value** (`$Section:Key`) makes the step fail instead of meaning "everything".
- **AI agents (UCP)** follow the rules of the checkout page: they pay the method fee, must give the required fields, and hand over to the buyer (`requires_escalation`) where the shop needs an account, agreed terms or a card payment. Read `status`, not only the HTTP code. See [UCP](../ucp/ucp-overview.md).
    - An agent pays only the total it was shown. If something changed, it gets `total_changed` or `checkout_changed` and nothing is charged.
    - `totals` can have a row `adjustment`, for what your shop adds or takes off after tax. `order.adjusted` is also sent when a refund fails later.
    - `complete_in_progress` means that the payment is not certain yet. Do not pay again.
    - Card gateways such as Stripe and Braintree are no longer offered to agents. The buyer pays on the checkout page.
    - A purchase order needs a number. A customer with an account or account terms places it on the checkout page.
    - Order emails and webhooks go out once the order is paid, not when the agent tries to pay. Buyers of an agent get no emails about a left basket. If staff recorded the payment of an agent's order in the old version while its checkout was still open, "Order Confirmed" and the `order.created` webhook are sent once more at the first start. Nothing is charged again.

### Permissions and Settings

| Change | What happens |
| --- | --- |
| **Manage Gift Cards** (`Merchello.GiftCards.Manage`) is new | Needed to issue or change a gift card, also for Automate. Groups and API keys with `Merchello.Discounts.Write` get it once, at the first start. |
| **Reveal Gift Card Codes** (`Merchello.GiftCards.ViewCodes`) is new | Needed to read a full code. Granted in the same way. Groups with only `Merchello.Discounts.Read` no longer see codes. Take it away from API keys that do not need it. |
| Gift cards through an AI assistant | Needs `Merchello.GiftCards.Manage` as well as `Merchello.Orders.Write`. If AI write proposals are on at the first start, every group with `Merchello.Orders.Write` gets it once. |
| Config Sync with markets | Importing needs `Merchello.Catalog.Write` as well, exporting needs `Merchello.Catalog.Read`. |
| Users and API keys that are limited to some stores | Can no longer save the translation of a collection or a filter, because all stores share these. |
| MCP connections | Customer names need `customers:read`, and the number of orders of a customer needs `orders:read`. `Merchello:Mcp:AllowCopilotWriteProposals` must be `true` for product imports by Copilot as well. |
| `StaleRunTimeoutMinutes` of `Merchello:DataSync` and `Merchello:ProductSync` | Now the minutes without a sign of life. The default is `10` (it was `120` and `60`). |
| `Merchello:CarrierQuoteTimeoutSeconds` | New, default `10`. |
| `Merchello:uSync:ImportAtStartup` | New, default `false`. |

On SQL Server we now recommend [`READ_COMMITTED_SNAPSHOT`](../advanced/umbraco-ef-core.md#read-committed-snapshot). Merchello does not switch it on for you.

### Going Back to 2.14.2 { #going-back }

**Restore the database, the site files and the Data Protection keys from your backup.** Orders and payments made since then are missing: enter them again from the gateway's list.

We do not support going back with the upgraded database. In our test 2.14.2 started on it and could sell, but we did not test payments, refunds or shipping. If you have no other way:

1. **Before you go back,** stop new orders. Answer every open question about a refund or capture, finish returns in `Processing`, handle orders that wait for a confirmation from the fulfilment provider, and issue waiting gift cards. Look at every order with a fulfilment error: send it, or cancel it if it was refunded. 2.14.2 does not know these questions: it can pay, refund or send again, also an order that was refunded in full, and it does not retry an order that never reached the provider.
2. **Wait until this query returns no rows.** 2.14.2 would send these messages with encrypted content or with `[hidden]` in the subject. If rows stay, stop the site and set `Status = 5` on exactly those rows.

    ```sql
    SELECT Id, DeliveryType, Topic, EntityId FROM merchelloOutboundDeliveries
    WHERE Status IN (0, 1, 4)
      AND (RequestBody LIKE 'dp::v1::%' OR EmailSubject <> REPLACE(EmailSubject, '[hidden]', ''))
    ```

3. **Leave the new migrations in place.** Undoing them cuts tax rates to two decimals on SQL Server.
4. **Use the gateway's dashboard** to capture or refund payments that WorldPay, TrueLayer or Stripe Pay by Bank took with the new version.
5. **Check by hand:** tax rates with more than two decimals before you save them, renewals with free delivery or a change that waits for approval, and who may use gift cards. That follows `Merchello.Discounts.Write` again.

If you upgrade again later, first look at the list of transactions at your tax provider. Sales from the time in between can be sent to it up to 180 days later.

---

## Step-by-Step Upgrade Checklist (`v1.0.x` → `v2.0.0`)

1. **Back up your Umbraco database** (SQLite or SQL Server).
2. **Verify Umbraco CMS `>= 17.4.0`** (`17.9+` recommended for `Umbraco.AI`).
3. **Update NuGet packages** to the latest `2.x` line (or `3.*` for Umbraco 18 — always pin `--version` so Umbraco 17/18 sites do not pull `4.x` / `net11.0`):
   ```bash
   # Umbraco 17 LTS (.NET 10) — replace 2.* with 3.* for Umbraco 18
   dotnet add package Umbraco.Community.Merchello --version 2.*
   # Optional companions (install matching 2.* or 3.* release):
   dotnet add package Umbraco.Community.Merchello.AI --version 2.*
   dotnet add package Umbraco.Community.Merchello.Automate --version 2.*
   dotnet add package Umbraco.Community.Merchello.Search --version 2.*
   dotnet add package Umbraco.Community.Merchello.uSync --version 2.*
   dotnet add package Umbraco.Community.Merchello.Deploy --version 2.*
   dotnet add package Umbraco.Community.Merchello.Testing --version 2.*  # Test project only
   ```
4. **Check 9 removed transitive packages:** `Umbraco.Community.Merchello.Core` no longer pulls `Microsoft.AspNetCore.Authentication.{Facebook,Google,MicrosoftAccount}`, `Microsoft.AspNetCore.Components.Web`, `Microsoft.AspNetCore.Diagnostics.EntityFrameworkCore`, `Microsoft.Extensions.Caching.{Hybrid,StackExchangeRedis}`, `Microsoft.Extensions.Localization`, or `Microsoft.Extensions.Http` transitively. Add direct `<PackageReference>`s if your host site uses them.
5. **Verify required security config before first boot:**
   - **Digital products:** `Merchello:DownloadTokenSecret` ≥ 32 chars (fails closed).
   - **Supplier Direct SFTP:** pin `HostFingerprint` (SHA-256/MD5) unless opting into `AllowUntrustedHostKey = true`.
   - **WorldPay / Braintree:** set WorldPay `webhookSecret`; map Braintree Merchant Account IDs per non-default currency.
   - **Unpaid checkout invoices:** `UnpaidInvoiceExpirationJob` (`UnpaidInvoiceExpirationHours = 24`; `0` disables) auto-pauses on v1→v2 detection until confirmed in Step 2 of the Upgrade Assistant.
   - **Containers / multi-node:** persist and share ASP.NET Core Data Protection keys (protects provider secrets, webhook credentials, FTP passwords, UCP signing keys, confirmation cookies).
6. **Boot the application:** `RunMerchMigration` automatically applies all pending EF Core migrations across **45** dual-provider parity migrations (SQLite & SQL Server) covering schema hardening, Store Mode, UCP sessions/idempotency, unified defaults, DataSync, multi-channel feeds, tax exemptions/capture/inventory ledger, customer privacy/GDPR, MCP server, Multi-Store, Markets/Price Lists/Localization, Subscriptions/Selling Plans, Bundles/Search, Gift Cards, Draft Orders, Custom Statuses, Document Templates, Reviews, Returns/RMA, Catalog Ops/Backorders, Smart Collections, Order Ops/Checkout Notes, Product SEO Redirects/History, Click & Collect Local Pickup, Order Attribution, Waitlist, M2M API Keys, Webhook Circuit Breakers, and Compliance Audit Trail. `EnsureMerchelloPermissionsHandler` automatically backfills the granular `Merchello.*` verbs onto existing `Merchello.Section` groups (`Merchello.GranularPermissionsSeeded.v1` to `.v3`; `.v2` adds the two review verbs, `.v3` gives the two gift card verbs to groups with `Merchello.Discounts.Write`).
7. **Complete the 4-step Backoffice Upgrade Assistant** as an Administrator.
8. **Review custom C# code & regenerated OpenAPI clients** against §1–§6 below (or run `.\scripts\upgrade-v1-to-v2.ps1`).

---

## Breaking Changes (`v1.0.1` → `v2.0.0`)

### 1. Backoffice & SignalR Authorization Policy

All backoffice controllers (`MerchelloApiControllerBase`) and `MerchelloPresenceHub` now enforce `MerchelloAuthorizationPolicies.SectionAccessMerchello` (`"Merchello.Section"`) instead of `AuthorizationPolicies.SectionAccessContent`.

- **Action required:** Under **Users → User Groups**, grant **Merchello** section access to any non-Administrator group accessing `/umbraco/api/v1/*` or editing presence (returns **`403 Forbidden`** otherwise). Built-in `Administrators` (`admin`) receives `Merchello.Section` automatically via `EnsureAdminSectionAccessHandler`.

### 2. Checkout Frontend Rewrite (Alpine.js Removed → Light-DOM Lit)

Single-page checkout was rewritten from Alpine.js + CDN import maps to self-hosted **Light-DOM Lit + TypeScript + DOMPurify** (zero CDN). Default views upgrade automatically. If you overrode `~/Views/Checkout/*` or wrote custom adapters:

- `_Layout.cshtml` loads `/App_Plugins/Merchello/js/checkout/checkout-app.js?v=@assetVersion` and `/App_Plugins/Merchello/css/checkout.css?v=@assetVersion` (Alpine.js, `index.js`, `payment.js`, `single-page-analytics.js` removed).
- `SinglePage.cshtml` embeds `#checkout-initial-data` JSON + `<merchello-checkout data-script-id="checkout-initial-data">` (slots: `data-checkout-slot="before-contact | after-delivery | after-shipping | after-payment | summary-footer"`). `Return.cshtml` uses `<merchello-payment-return>`, `ResetPassword.cshtml` uses `<merchello-password-reset>`.
- **Deleted partials:** `_AddressForm.cshtml`, `_ExpressCheckout.cshtml`. **Changed:** `_OrderSummary.cshtml` renders confirmation-only (`ViewData["Confirmation"] as OrderConfirmationDto`).
- **CSS variables:** Tailwind tokens require space-separated RGB triplets (`--color-primary-rgb`, `--color-accent-rgb`, `--color-error-rgb`) in `:root`.
- **View resolution:** Controllers resolve logical names (`"Checkout/SinglePage"`, etc.), so `~/Views/Checkout/` files auto-override embedded RCL views — delete stale overrides. `OrderTermsHtmlExtensions.RenderOrderTermsText` emits `data-terms-key="{key}"`.
- **Adapters & JS globals:** 22 legacy JS files (`index.js`, `payment.js`, `single-page-analytics.js`, `adapters/adapter-interface.js`, `stores/*`, `components/*`, `services/*`, `utils/*`) were removed; the **11** compiled IIFE adapter URLs (`adapters/{stripe,braintree,paypal,worldpay,shoppay,opayo}-*.js`) plus `analytics.js`, `confirmation.js`, and `post-purchase.js` stay at stable paths. Register custom adapters via `window.MerchelloPaymentAdapters` / `window.MerchelloExpressAdapters` (or `window.MerchelloCheckout.registerAdapter` / `registerExpressAdapter`). `window.MerchelloSinglePageAnalytics` was removed (`window.MerchelloCheckout.on(...)`); `window.MerchelloPayment` removed legacy orchestration helpers and `safeRedirect(url, options)` now takes `{ fallback?, allowExternal? }`. See [Checkout Asset Pipeline](../advanced/checkout-asset-pipeline.md).

### 3. Fail-Closed Security & Operational Hardening

- **Digital downloads:** `Merchello:DownloadTokenSecret` must be **≥ 32 characters** (`DownloadLinkFactory` throws `InvalidOperationException` otherwise).
- **Supplier Direct SFTP:** Empty `HostFingerprint` rejects connections unless `AllowUntrustedHostKey = true`.
- **Confirmation cookie & post-purchase:** `Merchello.ConfirmationToken` is Data Protection-signed and time-bound; `POST /api/merchello/checkout/post-purchase/{invoiceId}/add` requires authenticated member invoice ownership (`403` otherwise).
- **WorldPay & Braintree:** WorldPay webhooks fail closed without `webhookSecret`, failed or unavailable 3DS fails the payment, a missing currency fails the payment; Braintree rejects unmapped non-default currencies (`unsupported_currency`).
- **Secrets encryption & test-mode guard:** Provider credentials, webhook `Secret`/`AuthHeaderValue`/`Headers`, Supplier Direct FTP passwords, and UCP signing keys encrypt at rest via Data Protection (`dp::v1::`, legacy plaintext read transparently); GET APIs mask secrets as `"********"` (webhook `secret` shown once). `PaymentProviderManager` blocks saving mismatched live/test key prefixes against `IsTestMode` for **5 providers**: Stripe (`sk_live_`/`rk_live_`/`pk_live_` vs `*_test_`), Mollie (`live_` vs `test_`), Nets Easy (`live-*-key-` vs `test-*-key-`), Revolut (`sk_sandbox_` vs live `sk_`), and Amazon Pay (`LIVE-` vs `SANDBOX-`).
- **Outbound SSRF & redirects:** `Webhooks`, `UcpWebhooks`, `UcpAgentProfile`, and `ProductSyncService` set `AllowAutoRedirect = false` and block loopback, `.local`/`.internal`, and private/reserved IPs at connect time.
- **Email template precedence & isolation:** `/Views/Emails/{0}.cshtml` precedes `/App_Plugins/Merchello/Views/Emails/{0}.cshtml`; templates must stay inside `TemplateViewLocations` (`.cshtml`, no `..`) and render in an isolated `DefaultHttpContext`.
- **UCP (`v2026-08-25`):** Enforces agent ownership, 10m `Request-Id` replay protection, transactional signing + `Idempotency-Key` on `/api/v1/carts*`, strict origin/path matching on `Ucp:AllowedAgents`, remote-IP `"ucp"` rate limiting (`120/min`), and `Development`-only `/.well-known/ucp-test-agent/{agentId}`.
- **Single-owner Store Settings & rate limits:** Merchant settings live in `MerchelloStore` with unified defaults (`DisplayPricesIncTax = false`, `ShowStockLevels = false`, `LowStockThreshold = 5`, `OrderTerms.ShowCheckbox/CheckboxRequired = false`, `Ucp.Capabilities.Cart = false`, empty `StoreName`/`StoreAddress`); configured `appsettings.json` arrays replace defaults cleanly; `429` limits apply to sign-in, password reset, discount codes (was `400`), cart recovery, and upsell event batches (max 50).

### 4. Store Mode (`Simple` vs `Advanced`)

Fresh installs default to **Simple Mode** (+ 5-step Setup Wizard). Existing v1.x stores with products, warehouses, or suppliers stay in **`StoreMode.Advanced`** (`SetupCompleted = true`) automatically so **Warehouses**, **Suppliers**, and **Fulfilment Providers** stay visible. Switch anytime under **Merchello → Store Settings** ([Store Settings](../store-configuration/store-settings.md)).

### 5. OpenAPI Operation IDs & HTTP API Refinements

- `CustomOperationHandler` delegates to `UmbracoOperationId()` — regenerate OpenAPI clients.
- `ReportingApiController` returns `400` on invalid date ranges or ranges > 730 days; backoffice pagination clamps `pageSize` ≤ `200` (`page >= 1`); `OrdersApiController.CancelInvoice` and `UpsellsApiController` return `404` (was `400`); `PaymentWebhookController` / `FulfilmentWebhookController` return `500` on recording failure and strip `X-Merchello-Skip-Validation`; `PaymentsApiController.GetPaymentStatus` returns `BalanceStatus = "Cancelled" | "Refunded"`; `WebhookDispatcher` signs `FormUrlEncoded` over serialized form body and caps stored responses at 10,000 bytes.

### 6. C# Public API, Interfaces & Behavioral Changes

- **Changed member/record types:** `ProductRootDigitalExtensions.GetDownloadLinkExpiryDays()` → `int?` (was `int`); `WorldPayValue.Amount` → `long` (was `int`); `QuotedShippingCost` added optional parameters (`SelectionKey`, `BasketFingerprint`, `RatesIncludeTax`); `IPresenceTrackingService` updated (`RegisterConnection`, bool `Join`/`Leave`, `StalePresenceEntry` on `RemoveStale`); async/typed `ActionResult` signatures on `ReportingApiController`, `SettingsApiController.GetSettings`, `DiscountsApiController.GenerateCode`, `WellKnownController.GetOAuthMetadata`.
- **Modified interfaces (custom implementers/mocks):** `IShippingCostResolver.GetTotalShippingCost` & `IShippingOptionEligibilityService.GetEligibleOptions` added `string? postalCode = null`; `ICheckoutDtoMapper.MapOrderGroupsToDto` added `Dictionary<Guid, DateTime>? selectedDeliveryDates = null` + `MapAddressToDto(Address?)`; methods added to `IStatementService`, `IAbandonedCheckoutService`, `ISegmentCriteriaEvaluator`, `IDigitalProductService`, `IDiscountEngine`, `IDiscountRuleNameResolver`, `IDiscountService`, `IFulfilmentSubmissionService`, `IInventoryService`, `IProductSyncService`, `IProductFilterService`, `IMerchelloStoreSettingsService`, `ICurrencyService`, `IPostPurchaseUpsellService`, `IUpsellAnalyticsService`, `IUpsellEngine`, `ICheckoutPaymentsOrchestrationService` *(additions on `IPaymentProvider`, `ICheckoutMemberService`, `ICurrencyConversionService`, `IInvoiceService` provide default interface methods)*.
- **Concrete constructors changed:** `DefaultOrderGroupingStrategy`, `CheckoutService`, `CheckoutPaymentsOrchestrationService`, `CheckoutDtoMapper`, `ShipmentService`, `DigitalProductPaymentHandler`, `MerchelloCheckoutController`, `PostPurchaseUpsellController`, `PaymentLinksApiController`.
- **Notifications & registration:** `OrderGroupingModifyingNotification` / `OrderGroupingNotification` now publish centrally in `ShippingService` / `CheckoutService` (remove duplicate calls in custom `IOrderGroupingStrategy`); duplicate `AddMerchello()` calls are no-ops (pass all `pluginAssemblies` on the first call).
- **Behavioral updates:** `CheckoutSession.ShippingSameAsBilling` defaults `true`; confirmation views lock `ExchangeRate = 1m`; shipping quotes expire after 30m or selection/fingerprint change; `Warehouse.CanServeRegion` enforces `State > Country > Wildcard` with excludes beating includes; `ShipBobFulfilmentProvider` sends allowlisted order tags only (`WarehouseId`, `WarehouseName`, `GiftMessage`, `CustomerNotes`, `PurchaseOrderNumber`, `Priority`) in store currency.
- **Major dependency bumps:** `HtmlSanitizer` `11.x`, `Stripe.net` `53.2.x`, `FluentFTP` `55.x`, `SSH.NET` `2026.x`, `Microsoft.EntityFrameworkCore.*` `10.0.16`.

---

## Upgrading from Umbraco 17 (`v2.x`) to Umbraco 18 (`v3.x`)

1. Upgrade `Umbraco.Cms*` (and optional `uSync` / `Umbraco.AI` / `Umbraco.Automate`) to `18.x`.
2. Upgrade all Merchello packages from `2.x` to matching **`3.x`** releases (`dotnet add package Umbraco.Community.Merchello --version 3.*`, plus `--version 3.*` on any installed `.AI`, `.Automate`, `.Search`, `.uSync`, `.Deploy`, or `.Testing` companion packages).
3. **Database compatibility:** The EF Core schema and all 45 dual-provider migration IDs are identical between `2.x` and `3.x` — zero destructive data migration required.
4. **Umbraco 18 API changes for custom C#/TS code:**
   - Replace `IEfCoreScope<MerchelloDbContext>` with **`IEFCoreScope<MerchelloDbContext>`**.
   - Migrate any host `SwaggerGenOptions` to native `Microsoft.AspNetCore.OpenApi` (`OpenApiOptions`); `3.x` removes `CustomOperationHandler` and `MerchelloOperationSecurityFilter` ([OpenAPI Docs](../api/openapi-swagger.md)).
   - Replace removed `PublishedElement` with `MerchelloPublishedElement` / `MerchelloVariantPublishedProperty` (and implement Umbraco 18's 11 new `IPublishedElement` members if implementing directly).
   - Rename `ContentFinderByUrlNew` → **`ContentFinderByUrl`**.
   - Upgrade `@umbraco-cms/backoffice` to `^18.3.2` and include `totalBefore` / `totalAfter` on custom `UmbTargetPagedModel` tree data sources.

---

## Upgrading to Umbraco 19 (`v4.x`)

Merchello **`4.x`** targets **Umbraco 19 (`[19.0.0, 20.0.0)`)** and **`.NET 11` (`net11.0`)** with **100% EF Core migration parity** with `2.x` and `3.x`. You can upgrade directly from **`v1.x` → `4.x`**, **`2.x` → `4.x`**, or **`3.x` → `4.x`** (Umbraco 19 upgrades directly from Umbraco `16.4+`; coming from `v1.x` still launches the 4-step Backoffice Upgrade Assistant automatically on first boot).

!!! danger "Back up your database first — this upgrade is one-way"
    Umbraco 17 and 18 cannot open a database once Umbraco 19's migrations start. Always take a full database backup before upgrading.

### Upgrade Checklist

1. **Install `.NET 11` (`11.0.1+`)** SDK and hosting runtime, and retarget your web and class library projects to `<TargetFramework>net11.0</TargetFramework>`.
2. **Pre-upgrade cleanup (from Umbraco 17):** Empty the Umbraco **Media Recycle Bin** before starting the Umbraco 19 upgrade.
3. **Database timeout & SQL Server minimum:**
   - Set an explicit `Command Timeout=60` in your SQL Server connection string or configure `Umbraco:CMS:Global:DatabaseCommandTimeout` (Umbraco 19 no longer copies connect-timeout keywords to command timeout, falling back to 30 seconds).
   - Matching Umbraco 19 and EF Core 11 defaults (compatibility level `160`), **SQL Server 2022** is the recommended minimum SQL Server version for `4.x`.
4. **Keep `AllowEditInvariantFromNonDefault` through the first Umbraco 19 boot:** If your `appsettings.json` sets `Umbraco:CMS:Content:AllowEditInvariantFromNonDefault`, leave it in place for the **first** boot on Umbraco 19 so Umbraco's migration grants the new **Allow editing shared content** permission to the right user groups — then remove the obsolete key afterwards (along with removed `SanitizeTinyMce` / `MacroErrors` keys if present).
5. **Re-check hand-edited Base64 secrets:** `.NET 11` rejects non-canonical Base64 padding; verify manually edited keys such as `Umbraco:CMS:Imaging:HMACSecretKey`.
6. **Upgrade NuGet packages to `4.x` and Umbraco `19.x`:**
   ```bash
   dotnet add package Umbraco.Cms --version 19.*
   dotnet add package Umbraco.Community.Merchello --version 4.*
   # Optional companions (install matching 19.* and 4.* versions):
   dotnet add package Umbraco.AI --version 19.*
   dotnet add package Umbraco.Community.Merchello.AI --version 4.*
   dotnet add package Umbraco.Automate --version 19.*
   dotnet add package Umbraco.Community.Merchello.Automate --version 4.*
   dotnet add package Umbraco.Community.Merchello.Search --version 4.*
   dotnet add package uSync --version 19.*
   dotnet add package Umbraco.Community.Merchello.uSync --version 4.*
   dotnet add package Umbraco.Community.Merchello.Deploy --version 4.*
   dotnet add package Umbraco.Community.Merchello.Testing --version 4.*  # Test project only
   ```
7. **Boot, rebuild search indexes, and re-export uSync:**
   - Boot the upgraded site and verify Umbraco 19 + Merchello EF Core migrations complete cleanly.
   - Open **Settings → Search** and rebuild search indexes.
   - **uSync / Deploy artifacts:** Do **not** import pre-upgrade `uSync/v17/` or `uSync/v18/` Data Type files on Umbraco 19 (they revert Umbraco 19's split single/multi Data Types). uSync 19 does not auto-import `uSync/v18/`; run a fresh **Export** into **`uSync/v19/`** from the top-level **Synchronisation** section after upgrading. `Merchello.uSync`'s default folder moves to **`uSync/v19/Merchello`**.

### Breaking Changes for Host Sites & Extension Authors

- **Cookie-based Backoffice authentication (Umbraco 19):**
  - **C# authorization policies:** Add `Constants.Security.BackOfficeAuthenticationType` alongside `OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme` on custom backoffice policies so both browser cookie sessions and OpenAPI/Management API bearer tokens work. Keep `[ApiController]` on controllers.
  - **Frontend / TypeScript extensions:** Stop calling `authContext.getLatestToken()` / `token()` (deprecated in Umbraco 19) and remove SignalR `accessTokenFactory`. Send requests with `credentials: "include"` and check `authContext.isAuthorized` instead.
  - **CSRF / SameSite invariant:** Umbraco 19's cookie auth does not use an antiforgery token; never weaken `Umbraco:CMS:Security:AuthCookieSameSite` and never mutate state in a backoffice `GET` action.
- **`BlockEditorConverter.ConvertToElement`:** Updated to the 5-argument overload (`owningPropertyCulture: null`) in Umbraco 19.
- **Property editor UI splits & config shapes:** Single-select editors moved to dedicated UI aliases (`Umb.PropertyEditorUi.Dropdown.Single`, `Umb.PropertyEditorUi.MediaPicker.Single`), and numeric/picker bounds moved to `validationRange` / `validationLimit`.
- **Umbraco.AI 19 & Umbraco Automate 19:**
  - On **Umbraco.AI 19**, opt `Merchello Commerce` (`MerchelloKnowledgeSet`) into each Agent or Prompt that should include Merchello store guidance.
  - On **Umbraco Automate 19**, a picker's `min` count is no longer enforced as "required" by the editor alone — keep server-side validation for required action parameters.
- **`.NET 11` Runtime Async:** Like Umbraco 19 itself, Merchello `4.x` assemblies are compiled with `.NET 11` runtime async enabled (`runtime-async=on`). Host projects do **not** need to opt in. Stack traces passing through Merchello async methods omit synthetic `MoveNext` frames; keep your `.NET 11` runtime updated with servicing releases.
- **Known `4.x` platform-parity limitations:** Reusable Umbraco 19 **Library** blocks embedded inside product rich text degrade silently on the storefront in initial `4.x` releases, and Umbraco 19 Core Segments on Element Types are planned for a follow-up `4.x` release.

## Next Steps

- [Installation](./installation.md) | [Configuration Reference](./configuration-reference.md)
- [Store Settings](../store-configuration/store-settings.md) | [Umbraco.AI Integration](../ai/umbraco-ai.md)
