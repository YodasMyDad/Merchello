---
description: Sell downloadable files in Merchello with HMAC-SHA256 signed download links, expiry and download count limits, member authentication, and automatic order completion.
---

# Digital Products

Digital products sell downloadable files stored in the Umbraco Media Library (ebooks, software installers, audio, license PDFs, etc.) with HMAC-SHA256 signed links, configurable expiry and download limits, and automatic order completion upon payment.

!!! warning "Digital product invariants"
    - Store all digital settings in `ProductRoot.ExtendedData` via `Constants.ExtendedDataKeys` (or `ProductRootDigitalExtensions`), never add custom model properties for them.
    - Digital products **require a customer account** (guest checkout is blocked server-side).
    - Digital products **cannot use variant options** (`IsVariant = true`). Use add-on options (`IsVariant = false`) with `PriceAdjustment`, `CostAdjustment`, and `SkuSuffix` instead.

Sources: [ProductRootDigitalExtensions.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/DigitalProducts/Extensions/ProductRootDigitalExtensions.cs), [IDigitalProductService.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/DigitalProducts/Services/Interfaces/IDigitalProductService.cs).

## Required Configuration

`DigitalProductService` requires two settings before creating or serving download links (and `StoreConfigurationHealthCheck` + startup diagnostics flag a missing/short `DownloadTokenSecret` whenever digital products exist in your catalog):

1. **Store Website URL (`Merchello > Settings > Store`):** Required base URL used to build `DownloadLink.DownloadUrl` at runtime (safe behind reverse proxies; read from DB-backed `IMerchelloStoreSettingsService`).
2. **Download signing secret & defaults (`appsettings.json` / Environment Variables / Key Vault):**

```json
{
  "Merchello": {
    "DownloadTokenSecret": "replace-with-at-least-32-random-characters",
    "DefaultDownloadLinkExpiryDays": 30,
    "DefaultMaxDownloadsPerLink": 0
  }
}
```

- **`Merchello:DownloadTokenSecret`:** required HMAC-SHA256 signing key (minimum 32 characters). Store this in user secrets, environment variables, or Key Vault in production.
- **`DefaultDownloadLinkExpiryDays`** (`30`) and **`DefaultMaxDownloadsPerLink`** (`0` = unlimited): fallback defaults applied by `DownloadLinkFactory` whenever a product does not specify its own overrides.

## Configuring a Digital Product

### In the Backoffice

Enable the **Digital Product** toggle when creating a product (warehouse and stock requirements are skipped automatically) or in the product's **Details** tab. When enabled, Merchello displays a **Digital Delivery** section where you can choose the delivery method (`Instant Download` or `Email Delivered`), pick downloadable files from the Umbraco Media Library, and set per-product link expiry days (`0` = never expires) and max downloads per link (`0` = unlimited). Digital products automatically hide the **Stock** tab and limit options in the **Options** tab to add-ons.

### In Code

Set `ProductRoot.IsDigitalProduct = true` (no warehouses or shipping options are needed), then read and write settings through `ProductRootDigitalExtensions`:

```csharp
using Merchello.Core.DigitalProducts.Extensions;
using Merchello.Core.DigitalProducts.Models;

productRoot.SetDigitalDeliveryMethod(DigitalDeliveryMethod.InstantDownload); // or EmailDelivered
productRoot.SetDigitalFileIds(["media-guid-1", "media-guid-2"]);
productRoot.SetDownloadLinkExpiryDays(30); // 0 = never expires
productRoot.SetMaxDownloadsPerLink(5);     // 0 = unlimited

var method = productRoot.GetDigitalDeliveryMethod();
var fileIds = productRoot.GetDigitalFileIds();
int? expiryDays = productRoot.GetDownloadLinkExpiryDays(); // null = use store default (30)
int maxDownloads = productRoot.GetMaxDownloadsPerLink();   // 0 = unset (falls back to DefaultMaxDownloadsPerLink, default 0 = unlimited)
bool hasFiles = productRoot.HasDigitalFiles();
```

### Delivery Methods and `ExtendedData` Keys

- **`DigitalDeliveryMethod.InstantDownload` (`0`):** links appear immediately on the order confirmation page and are included in the confirmation email.
- **`DigitalDeliveryMethod.EmailDelivered` (`1`):** links are sent by email only (useful for controlled access or manual fulfillment workflows).

| `Constants.ExtendedDataKeys` | Stored Value | Extension Return Type & Default |
|------------------------------|--------------|---------------------------------|
| `DigitalDeliveryMethod` | `"InstantDownload"` or `"EmailDelivered"` | `DigitalDeliveryMethod`: `InstantDownload` |
| `DigitalFileIds` | JSON array of Umbraco media GUID strings | `List<string>`: `[]` |
| `DownloadLinkExpiryDays` | Integer string (`"0"` = never expires) | `int?`: `null` (falls back to `Merchello:DefaultDownloadLinkExpiryDays` = `30` at link creation) |
| `MaxDownloadsPerLink` | Integer string (`"0"` = unset / unlimited) | `int`: `0` (when unset, `DownloadLinkFactory` falls back to `Merchello:DefaultMaxDownloadsPerLink`, default `0` = unlimited) |

## `IDigitalProductService`

Download links are persisted in the `merchelloDownloadLinks` table (`DownloadUrl` is computed dynamically from `WebsiteUrl`).

| Method | Purpose |
|--------|---------|
| `CreateDownloadLinksAsync(parameters, ct)` | Idempotently creates links for all digital items on an invoice (returns existing links if already created) |
| `ValidateDownloadTokenAsync(parameters, ct)` | Verifies token format, HMAC-SHA256 signature, customer ownership, expiry, and download count |
| `RecordDownloadAsync(downloadLinkId, ct)` | Increments `DownloadCount` and updates `LastDownloadUtc` |
| `GetCustomerDownloadsAsync(parameters, ct)` | Returns a customer's links (`IncludeExpired` optional, ordered newest first) |
| `GetInvoiceDownloadsAsync(invoiceId, ct)` | Returns all links for an invoice (including expired, ordered by `FileName`) |
| `IsDigitalOnlyInvoiceAsync(invoiceId, ct)` | Returns `true` if the invoice has products and none are physical |
| `RegenerateDownloadLinksAsync(parameters, ct)` | Deletes old links (invalidating tokens), creates fresh links, and applies optional `NewExpiryDays` |

## Download Security and Endpoints

`DownloadsController` serves files and customer download lists under `/api/merchello/downloads` (included in the `merchello-storefront` OpenAPI spec; see [Downloads API](../api/downloads-api.md)):

| Method | Endpoint | Description |
|--------|----------|-------------|
| `GET` | `/api/merchello/downloads/{token}` | Streams the file (explicit member auth returning JSON `401`, `[EnableRateLimiting("downloads")]`) |
| `GET` | `/api/merchello/downloads/customer?includeExpired=false` | Lists downloads for the authenticated customer |
| `GET` | `/api/merchello/downloads/invoice/{invoiceId}` | Lists downloads for an invoice (verifies customer owns the invoice; confirmation responses from `GET /api/merchello/checkout/confirmation/{invoiceId}` also include `downloads`) |

Security layers enforced on every download request:

1. **Authentication & ownership:** `DownloadsController` resolves the logged-in Umbraco member explicitly via `IMemberManager.GetCurrentMemberAsync()` (returning JSON `401 Unauthorized` rather than an `[Authorize]` HTML login redirect, so SPAs handle unauthenticated downloads cleanly), maps the member to a `Customer`, and enforces `link.CustomerId == customer.Id`.
2. **HMAC-SHA256 tokens:** Tokens use `{linkId:N}-{urlSafeBase64Signature}` signed over `{link.Id}:{link.CustomerId}:{link.MediaId}` and verified with `CryptographicOperations.FixedTimeEquals`.
3. **Rate limiting:** Fixed-window `"downloads"` policy allows **30 requests/minute** (queue limit 5, oldest-first).
4. **Path traversal & limits:** Resolved file paths must stay inside `wwwroot`; expired links return `404` and exhausted limits return `403`.

Example `DownloadLinkDto` item:

```json
{
  "id": "guid",
  "fileName": "ebook.pdf",
  "downloadUrl": "https://shop.example.com/api/merchello/downloads/{token}",
  "expiresUtc": "2026-04-27T00:00:00Z",
  "productName": "",
  "maxDownloads": 5,
  "downloadCount": 2,
  "remainingDownloads": 3,
  "lastDownloadUtc": "2026-03-28T10:30:00Z",
  "isExpired": false,
  "isDownloadLimitReached": false
}
```

## Automatic Order Completion

`DigitalProductPaymentHandler` (`[NotificationHandlerPriority(1500)]`) listens for `PaymentCreatedNotification`. When `PaymentSuccess` is `true` and the invoice reaches `InvoicePaymentStatus.Paid`, it:

1. Calls `CreateDownloadLinksAsync()` for all digital items on the invoice.
2. Auto-completes all orders on the invoice (`OrderStatus.Completed`) when `IsDigitalOnlyInvoiceAsync()` is `true`.
3. Publishes `DigitalProductDeliveredNotification` (for email and webhook delivery) whenever the invoice includes digital products with files.

## Supported Content Types

`DownloadsController` maps common file extensions automatically:

| Extension | Content Type |
|-----------|--------------|
| `.pdf` | `application/pdf` |
| `.zip` | `application/zip` |
| `.mp3` / `.mp4` | `audio/mpeg` / `video/mp4` |
| `.jpg`, `.jpeg` / `.png` / `.gif` | `image/jpeg` / `image/png` / `image/gif` |
| `.epub` / `.mobi` | `application/epub+zip` / `application/x-mobipocket-ebook` |
| `.doc` / `.docx` | `application/msword` / `application/vnd.openxmlformats-officedocument.wordprocessingml.document` |
| `.xls` / `.xlsx` | `application/vnd.ms-excel` / `application/vnd.openxmlformats-officedocument.spreadsheetml.sheet` |
| Other | `application/octet-stream` |

## Related Guides

- [Products Overview](./products-overview.md): `ProductRoot` and add-on options
- [Downloads API](../api/downloads-api.md): download endpoint schemas
- [Checkout Authentication](../checkout/checkout-authentication.md): how member sign-in is enforced for digital products
