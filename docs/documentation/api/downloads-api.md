---
description: Authenticated Downloads API endpoints for serving HMAC-SHA256 signed digital product downloads to Umbraco members.
---

# Downloads API Reference

Secure file download endpoints for purchased [digital products](../products/digital-products.md) using HMAC-SHA256 signed download tokens.

**Base URL:** `/api/merchello/downloads`  
**Authentication:** All endpoints enforce Umbraco member authentication explicitly and return **`401 Unauthorized` JSON** (`{ "error": "Please sign in to access your downloads." }`) rather than an HTML login redirect, making them directly usable by headless SPAs. Customers can only access their own downloads. All endpoints are included in the `merchello-storefront` OpenAPI document.

---

## How Downloads Work

On payment, Merchello generates customer-bound download links using `ProductRoot.ExtendedData` settings (`DownloadLinkExpiryDays` and `MaxDownloadsPerLink`), falling back to `Merchello:DefaultDownloadLinkExpiryDays` (`30`) and `Merchello:DefaultMaxDownloadsPerLink` (`0` = unlimited) whenever per-product settings are unset:

1. Customer opens their account or order confirmation page.
2. Frontend fetches links via `GET /customer` or `GET /invoice/{invoiceId}`.
3. Clicking a link requests `GET /{token}`.
4. Merchello verifies authentication, HMAC signature, customer ownership, expiry, download limit, and `wwwroot` path containment, then records the download and streams the file.

---

## Endpoints

### GET `/{token}`

Stream a purchased file using its HMAC-signed token (`token`: string).

**Rate limiting:** Protected by the `"downloads"` fixed-window policy (**30 requests/minute**, queue limit **5**, oldest-first; see [Rate Limiting](../advanced/rate-limiting.md)).

**Response (`200`):** Streams the file with `Content-Disposition` filename and MIME type:

| Extension | Content-Type |
| --- | --- |
| `.pdf` | `application/pdf` |
| `.zip` | `application/zip` |
| `.mp3` | `audio/mpeg` |
| `.mp4` | `video/mp4` |
| `.jpg`, `.jpeg` | `image/jpeg` |
| `.png` | `image/png` |
| `.gif` | `image/gif` |
| `.doc` | `application/msword` |
| `.docx` | `application/vnd.openxmlformats-officedocument.wordprocessingml.document` |
| `.xls` | `application/vnd.ms-excel` |
| `.xlsx` | `application/vnd.openxmlformats-officedocument.spreadsheetml.sheet` |
| `.epub` | `application/epub+zip` |
| `.mobi` | `application/x-mobipocket-ebook` |
| Other | `application/octet-stream` |

**Error responses:**

| Status | Reason |
| --- | --- |
| `401` | Member not authenticated or has no linked customer record |
| `403` | Download limit reached (`{ "error": "Download limit reached" }`), or resolved file path escapes `wwwroot` |
| `404` | Invalid signature, token owned by another customer, expired link, or media/file missing on disk |
| `400` | Other token validation failure |

### GET `/customer`

List all download links for the authenticated customer.

| Query parameter | Type | Default | Description |
| --- | --- | --- | --- |
| `includeExpired` | bool | `false` | Include expired links (useful for full download history) |

**Response (`200`; `DownloadLinkDto[]`):**

```json
[
  {
    "id": "3fa85f64-5717-4562-b3fc-2c963f66afa6",
    "fileName": "ebook-guide.pdf",
    "downloadUrl": "/api/merchello/downloads/abc123token...",
    "expiresUtc": "2026-04-28T00:00:00Z",
    "productName": "",
    "maxDownloads": 5,
    "downloadCount": 2,
    "remainingDownloads": 3,
    "lastDownloadUtc": "2026-03-28T14:30:00Z",
    "isExpired": false,
    "isDownloadLimitReached": false
  }
]
```

`expiresUtc`, `maxDownloads`, `remainingDownloads`, and `lastDownloadUtc` are `null` when unlimited or not yet downloaded. Returns `401` if unauthenticated or `404` if no customer record is linked to the member.

### GET `/invoice/{invoiceId}`

List download links for a specific invoice (`invoiceId`: Guid). Returns `DownloadLinkDto[]`.

**Error responses:** `401` (unauthenticated), `403` (invoice belongs to another customer), `404` (customer or invoice not found).

---

## Frontend Example

```javascript
const res = await fetch('/api/merchello/downloads/customer', { credentials: 'include' });
const downloads = await res.json();

for (const d of downloads) {
  if (d.isExpired) renderExpired(d);
  else if (d.isDownloadLimitReached) renderLimitReached(d);
  else renderDownloadLink(d.downloadUrl, d.fileName, d.downloadCount, d.maxDownloads);
}
```

> **Warning:** Digital products require a customer account; guest checkout is not supported. Require sign-in or account creation whenever the basket contains digital items.
