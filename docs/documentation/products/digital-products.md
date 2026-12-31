---
description: Sell downloadable files in Merchello with HMAC-SHA256 signed download links, expiry and download count limits, member authentication, and automatic order completion.
---

# Digital Products

Digital products sell downloadable Umbraco Media Library files (ebooks, installers, audio, license PDFs) with HMAC-SHA256 signed links, expiry/download limits, and automatic order completion on payment.

!!! warning "Digital product invariants"
    - Store all digital settings in `ProductRoot.ExtendedData` via `Constants.ExtendedDataKeys` (or `ProductRootDigitalExtensions`), never custom model properties.
    - **Customer account required** (guest checkout is blocked server-side).
    - **No variant options** (`IsVariant = true` rejected); use add-on options (`IsVariant = false`) with `PriceAdjustment`, `CostAdjustment`, and `SkuSuffix`.

Sources: [`ProductRootDigitalExtensions.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/DigitalProducts/Extensions/ProductRootDigitalExtensions.cs), [`IDigitalProductService.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/DigitalProducts/Services/Interfaces/IDigitalProductService.cs).

## Required Configuration

`StoreConfigurationHealthCheck` and startup diagnostics warn whenever digital products exist with a missing/short `DownloadTokenSecret`:

1. **Store Website URL (`Merchello → Configuration → Store Settings → General & Policies → Store & Currency`):** Base URL for `DownloadLink.DownloadUrl` (safe behind reverse proxies; read via `IMerchelloStoreSettingsService`).
2. **Signing secret & defaults (`appsettings.json` / env vars / Key Vault):**
   - `Merchello:DownloadTokenSecret`: required HMAC-SHA256 key (minimum **32 characters**).
   - `Merchello:DefaultDownloadLinkExpiryDays` (`30`) and `Merchello:DefaultMaxDownloadsPerLink` (`0` = unlimited): fallbacks applied by `DownloadLinkFactory`.

## Configuring a Digital Product

In the backoffice, toggle **Digital Product** during creation or in the **Details** tab (hides the **Stock** tab, skips warehouse requirements, restricts **Options** to add-ons, and exposes **Digital Delivery** for method, Umbraco Media files, per-product expiry days `0` = never, and max downloads `0` = unlimited).

In code, set `ProductRoot.IsDigitalProduct = true` and use `ProductRootDigitalExtensions`:

```csharp
productRoot.SetDigitalDeliveryMethod(DigitalDeliveryMethod.InstantDownload); // 0 = InstantDownload, 1 = EmailDelivered
productRoot.SetDigitalFileIds(["media-guid-1", "media-guid-2"]);
productRoot.SetDownloadLinkExpiryDays(30); // 0 = never expires
productRoot.SetMaxDownloadsPerLink(5);     // 0 = unlimited / use default
// Readers: GetDigitalDeliveryMethod(), GetDigitalFileIds(), GetDownloadLinkExpiryDays(), GetMaxDownloadsPerLink(), HasDigitalFiles()
```

- `DigitalDeliveryMethod.InstantDownload` (`0`): shown on confirmation page and in confirmation email.
- `DigitalDeliveryMethod.EmailDelivered` (`1`): sent by email only.

| `Constants.ExtendedDataKeys` | Stored Value | Extension Return & Default |
| --- | --- | --- |
| `DigitalDeliveryMethod` | `"InstantDownload"` / `"EmailDelivered"` | `DigitalDeliveryMethod` (`InstantDownload`) |
| `DigitalFileIds` | JSON array of media GUID strings | `List<string>` (`[]`) |
| `DownloadLinkExpiryDays` | Integer string (`"0"` = never) | `int?` (`null` → `DefaultDownloadLinkExpiryDays` = `30`) |
| `MaxDownloadsPerLink` | Integer string (`"0"` = unset/unlimited) | `int` (`0` → `DefaultMaxDownloadsPerLink` = `0`) |

## `IDigitalProductService` & Download Endpoints

Links persist in `merchelloDownloadLinks` (`DownloadUrl` computed dynamically from `WebsiteUrl`). Key `IDigitalProductService` methods: `CreateDownloadLinksAsync` (idempotent), `ValidateDownloadTokenAsync`, `RecordDownloadAsync` (increments `DownloadCount`, sets `LastDownloadUtc`), `GetCustomerDownloadsAsync` (`IncludeExpired` optional, newest first), `GetInvoiceDownloadsAsync` (includes expired, ordered by `FileName`), `IsDigitalOnlyInvoiceAsync`, `DeleteLinksOfRemovedLinesAsync`, `RegenerateDownloadLinksAsync` (deletes/invalidates old tokens, creates fresh links with optional `NewExpiryDays`; if the buyer ends up with fewer files than before, for example because you removed a file from the product, the result has a `Warning` message instead of a `Success` message).

`DownloadsController` (`merchello-storefront` OpenAPI; see [Storefront API](../api/storefront-api.md)):

| Method | Endpoint | Description |
| --- | --- | --- |
| `GET` | `/api/merchello/downloads/{token}` | Streams file (explicit member auth returning JSON `401`; a browser gets a page of the shop with the same status code and a link to `/account` to sign in, `[EnableRateLimiting("downloads")]`) |
| `GET` | `/api/merchello/downloads/customer?includeExpired=false` | Authenticated customer's downloads |
| `GET` | `/api/merchello/downloads/invoice/{invoiceId}` | Invoice downloads (verifies ownership; `GET /api/merchello/checkout/confirmation/{invoiceId}` also includes `downloads`) |

**Security layers:**

1. **Auth & ownership:** Resolves logged-in member via `IMemberManager.GetCurrentMemberAsync()` (JSON `401 Unauthorized` instead of `[Authorize]` HTML redirect) and enforces `link.CustomerId == customer.Id`.
2. **HMAC-SHA256 tokens:** `{linkId:N}-{urlSafeBase64Signature}` signed over `{link.Id}:{link.CustomerId}:{link.MediaId}` and verified with `CryptographicOperations.FixedTimeEquals`.
3. **Rate limiting:** `"downloads"` fixed-window policy (**30 requests/minute**, queue limit `5`, oldest-first).
4. **Containment, limits & subscription revocation:** Files are read from the media storage of your Umbraco site (local disk, Azure Blob Storage or Amazon S3) and paths must stay inside the media folder. A file that is missing (`404`) or cannot be read just now (`503`) does not use up a download; expired links return `404`, while exhausted download limits and revoked subscription download links (when a digital subscription enters `Cancelled`, `Ended`, `Paused`, or `Unpaid`) return `403 Forbidden`.

`DownloadLinkDto` fields: `id`, `fileName`, `downloadUrl`, `expiresUtc`, `productName`, `maxDownloads`, `downloadCount`, `remainingDownloads`, `lastDownloadUtc`, `isExpired`, `isDownloadLimitReached`.

## Automatic Order Completion & Content Types

`DigitalProductPaymentHandler` (`[NotificationHandlerPriority(1500)]`) handles `PaymentCreatedNotification`. When `PaymentSuccess == true` and invoice reaches `InvoicePaymentStatus.Paid`, it calls `CreateDownloadLinksAsync()`, auto-completes all orders (`OrderStatus.Completed`) when `IsDigitalOnlyInvoiceAsync()` is `true`, and publishes `DigitalProductDeliveredNotification` (for email/webhook delivery) whenever digital files exist.

An item without a product, such as one that staff typed into a draft order, counts as something to send. The order then stays open for you, unless the item is marked as not physical (`IsPhysicalProduct = false`). An add-on follows the product it belongs to.

When staff [edit a paid order](../orders/invoice-editing.md), its downloads follow: the links of removed lines stop working, and a new digital item gets its links and the delivery email. If the order costs more after the edit, the new links come when the rest is paid. An edit never completes the order.

A digital product that is a component of a [bundle](bundles.md#digital-parts) is delivered in the same way. The bundle's own order is not completed, because its other parts still have to be sent.

An order that is `OnHold` is not completed and gets no links. Both happen when the hold ends, if the invoice is paid. Links that already exist are blocked while the order is held, except during a [post-purchase offer window](../upsells/upsells-overview.md): `GET /api/merchello/downloads/{token}` returns `400` with an `error` message saying the order is being reviewed. A blocked attempt does not count as a download, and the same link works again when the hold ends. The time on hold does not count towards the expiry: when the hold ends, the expiry date moves by the time the link was blocked. A link that had already expired before the hold stays expired. Reissue it with the **Regenerate Download Links** automation action or `RegenerateDownloadLinksAsync`. Files that were never delivered are not reissued during the hold: their links are created and emailed when it ends. If an invoice has several held orders, each one sends its own email when you release it.

The same happens when a [DataSync](product-import-export.md) import ends the hold. Only a file from the store that the order was imported from can do that.

`DownloadsController` maps extensions automatically: `.pdf` (`application/pdf`), `.zip` (`application/zip`), `.mp3` (`audio/mpeg`), `.mp4` (`video/mp4`), `.jpg`/`.jpeg` (`image/jpeg`), `.png` (`image/png`), `.gif` (`image/gif`), `.epub` (`application/epub+zip`), `.mobi` (`application/x-mobipocket-ebook`), `.doc`/`.docx` (`application/msword` / `application/vnd.openxmlformats-officedocument.wordprocessingml.document`), `.xls`/`.xlsx` (`application/vnd.ms-excel` / `application/vnd.openxmlformats-officedocument.spreadsheetml.sheet`), fallback `application/octet-stream`.

## Related Guides

- [Products Overview](./products-overview.md) · [Storefront API](../api/storefront-api.md) · [Checkout Flow](../checkout/checkout-flow.md) *(member sign-in enforcement for digital products)*
