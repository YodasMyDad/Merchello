# Digital Products

Digital products sell downloadable files stored in the Umbraco Media Library (ebooks, software, audio, etc.) with HMAC-SHA256 signed links, expiry/download limits, and automatic order completion.

> **Invariant:** Store all digital settings in `ProductRoot.ExtendedData` via `Constants.ExtendedDataKeys` — never add model properties for them. Digital products require a customer account (no guest checkout) and cannot use variant options (`IsVariant = true`); use add-on options (`IsVariant = false`) with `PriceAdjustment`, `CostAdjustment`, and `SkuSuffix` instead.

Sources: [ProductRootDigitalExtensions.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/DigitalProducts/Extensions/ProductRootDigitalExtensions.cs), [IDigitalProductService.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/DigitalProducts/Services/Interfaces/IDigitalProductService.cs).

## Required Configuration

`DigitalProductService` validates two required settings in `appsettings.json` before creating or serving download links:

```json
{
  "Merchello": {
    "Store": {
      "WebsiteUrl": "https://shop.example.com"
    },
    "DownloadTokenSecret": "replace-with-at-least-32-random-characters",
    "DefaultDownloadLinkExpiryDays": 30,
    "DefaultMaxDownloadsPerLink": 0
  }
}
```

- **`Merchello:Store:WebsiteUrl`** — required base URL used to build `DownloadLink.DownloadUrl` at runtime (safe behind reverse proxies).
- **`Merchello:DownloadTokenSecret`** — required HMAC-SHA256 signing key (minimum 32 characters).
- **`DefaultDownloadLinkExpiryDays`** (`30`) / **`DefaultMaxDownloadsPerLink`** (`0` = unlimited) — store-level defaults.

## Configuring a Digital Product

Set `ProductRoot.IsDigitalProduct = true` (no warehouses or shipping required), then read/write settings through `ProductRootDigitalExtensions`:

```csharp
using Merchello.Core.DigitalProducts.Extensions;
using Merchello.Core.DigitalProducts.Models;

productRoot.SetDigitalDeliveryMethod(DigitalDeliveryMethod.InstantDownload); // or EmailDelivered
productRoot.SetDigitalFileIds(["media-guid-1", "media-guid-2"]);
productRoot.SetDownloadLinkExpiryDays(30); // 0 = never expires
productRoot.SetMaxDownloadsPerLink(5);     // 0 = unlimited

var method = productRoot.GetDigitalDeliveryMethod();
var fileIds = productRoot.GetDigitalFileIds();
var expiryDays = productRoot.GetDownloadLinkExpiryDays();
var maxDownloads = productRoot.GetMaxDownloadsPerLink();
var hasFiles = productRoot.HasDigitalFiles();
```

### Delivery Methods and `ExtendedData` Keys

- **`DigitalDeliveryMethod.InstantDownload` (`0`)** — links display on the order confirmation page and are emailed.
- **`DigitalDeliveryMethod.EmailDelivered` (`1`)** — links are delivered by email only (useful for license keys or controlled access).

| `Constants.ExtendedDataKeys` | Stored Value | Extension Default |
|------------------------------|--------------|-------------------|
| `DigitalDeliveryMethod` | `"InstantDownload"` or `"EmailDelivered"` | `InstantDownload` |
| `DigitalFileIds` | JSON array of Umbraco media GUID strings | `[]` |
| `DownloadLinkExpiryDays` | Integer string (`"0"` = never expires) | `30` |
| `MaxDownloadsPerLink` | Integer string (`"0"` = unlimited) | `0` |

## `IDigitalProductService`

Download links are persisted in the `merchelloDownloadLinks` table (`DownloadUrl` is computed at runtime).

| Method | Purpose |
|--------|---------|
| `CreateDownloadLinksAsync(parameters, ct)` | Idempotently creates links for all digital items on an invoice (returns existing links if already created) |
| `ValidateDownloadTokenAsync(parameters, ct)` | Verifies token format, HMAC-SHA256 signature, customer ownership, expiry, and download count |
| `RecordDownloadAsync(downloadLinkId, ct)` | Increments `DownloadCount` and sets `LastDownloadUtc` |
| `GetCustomerDownloadsAsync(parameters, ct)` | Returns a customer's links (`IncludeExpired` optional, ordered newest first) |
| `GetInvoiceDownloadsAsync(invoiceId, ct)` | Returns all links for an invoice (including expired, ordered by `FileName`) |
| `IsDigitalOnlyInvoiceAsync(invoiceId, ct)` | Returns `true` if the invoice has products and none are physical |
| `RegenerateDownloadLinksAsync(parameters, ct)` | Deletes old links (invalidating tokens), creates fresh links, and applies optional `NewExpiryDays` |

## Download Security and Endpoints

`DownloadsController` serves files and customer download lists under `/api/merchello/downloads` (see also [Downloads API](../api/downloads-api.md)):

| Method | Endpoint | Description |
|--------|----------|-------------|
| `GET` | `/api/merchello/downloads/{token}` | Streams the file (`[Authorize]`, `[EnableRateLimiting("downloads")]`) |
| `GET` | `/api/merchello/downloads/customer?includeExpired=false` | Lists downloads for the authenticated customer |
| `GET` | `/api/merchello/downloads/invoice/{invoiceId}` | Lists downloads for an invoice (verifies customer owns the invoice) |

Security layers enforced on download requests:

1. **Authentication & ownership:** `[Authorize]` resolves the logged-in member to a `Customer` and enforces `link.CustomerId == customer.Id`.
2. **HMAC-SHA256 tokens:** Tokens use `{linkId:N}-{urlSafeBase64Signature}` signed over `{link.Id}:{link.CustomerId}:{link.MediaId}` and compared with `CryptographicOperations.FixedTimeEquals`.
3. **Rate limiting:** Fixed-window `"downloads"` policy allows **30 requests/minute** (queue limit 5, oldest-first).
4. **Path traversal & limits:** Resolved file paths must stay inside `wwwroot`; expired links return `404` and exhausted limits return `403`.

Example `DownloadLinkDto` response item:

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

`DigitalProductPaymentHandler` (`[NotificationHandlerPriority(1500)]`) handles `PaymentCreatedNotification`. When `PaymentSuccess` is `true` and the invoice reaches `InvoicePaymentStatus.Paid`, it:

1. Calls `CreateDownloadLinksAsync()` for digital items.
2. Auto-completes all orders on the invoice (`OrderStatus.Completed`) when `IsDigitalOnlyInvoiceAsync()` is `true`.
3. Publishes `DigitalProductDeliveredNotification` (for email/webhook delivery) whenever the invoice contains digital products with files.

## Supported Content Types

`DownloadsController` maps media file extensions automatically:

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
