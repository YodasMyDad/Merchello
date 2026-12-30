---
description: Transmit dropship orders directly to non-API suppliers via Email, FTP, or SFTP CSV upload with encrypted credentials and fail-closed SFTP host key verification.
---

# Supplier Direct Fulfilment

The built-in **Supplier Direct** provider (`key: "supplier-direct"`, [`SupplierDirectFulfilmentProvider.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/SupplierDirect/SupplierDirectFulfilmentProvider.cs)) transmits orders directly to dropship or non-API suppliers via **Email** (with optional CSV attachment and empty plain-text body mode for automated email-to-CSV parsers), **FTP**, or **SFTP** (uploading a UTF-8 CSV file). Enable or disable provider registration via `Merchello:Fulfilment:SupplierDirect:Enabled` (default: `true`).

!!! note "Requires Advanced Mode"
    **Merchello → Logistics → Suppliers** and **Merchello → Configuration → Providers → Fulfilment** are only available when your store is in **Advanced Mode** (they are hidden in Simple Mode). Switch to **Advanced Mode** under **Merchello → Configuration → Store Settings** before setting up Supplier Direct (see [Store Settings & Modes](../store-configuration/store-settings.md)).

## Capabilities

Supports **order submission** only (`SupportsOrderCancellation`, `SupportsWebhooks`, `SupportsPolling`, `SupportsProductSync`, `SupportsInventorySync` are all `false`). `CreatesShipmentOnSubmission` is `true`, so a `Preparing` shipment is automatically created upon submission.

There are **no provider-level delivery defaults**. Each supplier must have a configured Supplier Direct profile or submission fails fast with a `ConfigurationError`.

## Step-by-Step Setup

1. **Enable Advanced Mode** under **Merchello → Configuration → Store Settings**.
2. **Verify provider status** under **Merchello → Configuration → Providers → Fulfilment → Supplier Direct** (if using **Email** delivery, confirm you have an enabled email configuration for topic `fulfilment.supplier_order` under **Merchello → Configuration → Emails**).
3. **Configure each supplier** under **Merchello → Logistics → Suppliers → [Supplier]** (or via the Suppliers Admin API below):
   - Assign **Supplier Direct** as the supplier's default fulfilment provider (or assign it on a warehouse linked to that supplier).
   - Choose `Email`, `Ftp`, or `Sftp`, set the trigger policy (`OnPaid` or `ExplicitRelease`), and enter recipient or server details.
   - For **SFTP**, enter the server's verified **`HostFingerprint`** (required; see SFTP Security below).
4. **Test with a sandbox or manual order:** Pay a test order containing a product stocked at that supplier's warehouse (or call `/orders/{orderId}/fulfillment/release` if using `ExplicitRelease`) and verify the email or uploaded CSV file.

## Delivery Methods

| Method | Behavior & Defaults | Provider Reference |
| ------ | ------------------- | ------------------ |
| `Email` | Queues delivery for all enabled email configs on topic `fulfilment.supplier_order` (default subject `"New Order: {OrderNumber}"`; supports `{OrderNumber}`, `{SupplierName}`, `{OrderId}`, `{Date}`, and `{Date:<format>}` placeholders via `subjectTemplate`). Recipient priority: explicit `SupplierDirect:OrderEmail` > profile `recipientEmail` > `Supplier.ContactEmail`. Supports `ccAddresses`, optional order CSV attachment (`attachCsv`) using the supplier's `csvSettings` with fail-fast retry if attachment storage fails, optional minimal plain-text body mode (`useEmptyBody`, skips MJML HTML rendering for automated CSV parsers), and sends a store copy. | `email:{deliveryId}` |
| `Ftp` | Uploads UTF-8 CSV file (BOM, field quoting, formula sanitization, and filename template configurable via `csvSettings`). Default port `21`, passive mode and TLS (FTPS) enabled, 30 s timeout, default path `/orders`. | `ftp:{remoteFilePath}` |
| `Sftp` | Uploads UTF-8 CSV file over SSH (default port `22`, 30 s timeout for each step; same `csvSettings` formatting options). **Requires `HostFingerprint` (fail-closed)**; strongly recommended over FTP. | `sftp:{remoteFilePath}` |

### FTP Security (`PASVEX` & Host Pinning)

- **Passive data-channel pinning (`FtpDataConnectionType.PASVEX`):** In passive mode (enabled by default), Merchello uses `FtpDataConnectionType.PASVEX`, which ignores server-supplied `PASV` IP addresses and opens data channels strictly against the control host—preventing malicious FTP servers from pivoting data sockets to cloud metadata endpoints or internal IPs.
- **DNS-rebinding & SSRF protection (`PinnedAsyncFtpClient`):** Before connecting, `FtpClientFactory` resolves and validates the configured host against public-IP rules via `UrlSecurityValidator.TryResolveAndValidatePublicHostAsync()` and passes the resolved IP into `PinnedAsyncFtpClient` (and `SftpClientWrapper`). Both control and data sockets connect directly to that pinned IP address rather than re-resolving DNS mid-session.

### SFTP Host Key Verification & Password Security

!!! warning "SFTP `HostFingerprint` is required (fail-closed)"
    For man-in-the-middle (MITM) protection, Merchello **rejects SFTP connections when `HostFingerprint` is blank or mismatched** unless `AllowUntrustedHostKey = true` is explicitly set in connection settings (insecure; disabled by default).

    - **Accepted formats:** OpenSSH `SHA256:<base64>` (recommended), `MD5:<hex>`, or legacy colon-hex MD5.
    - **Finding a server's fingerprint:** If a connection test fails because `HostFingerprint` is missing or changed, the error and log output include the server's observed `SHA256:...` fingerprint. Verify it out-of-band with your supplier before saving it.

- **Passwords encrypted at rest:** When saved on a supplier, FTP/SFTP passwords are automatically encrypted at rest using ASP.NET Core Data Protection (`IProviderSettingsProtector`) and decrypted only at upload time.
- **Secret redaction:** All error messages pass through `SupplierDirectSecretRedactor` so passwords, tokens, and credentials are never written to logs or API error responses.

### File Naming & Idempotency (Email CSV, FTP, SFTP)

By default, filenames are deterministic: `{OrderNumber}-{OrderId:N}.csv` (e.g., `sftp:/orders/incoming/ORD-0001-a1b2c3d4e5f6...csv`). You can override this per supplier with `csvSettings.fileNameTemplate` (e.g., `Belts_{OrderNumber}.csv` or `Orders_{Date:yyyy-MM-dd}_{OrderNumber}.csv`) supporting `{OrderNumber}`, `{OrderId}`, `{Date}`, and `{Date:<format>}` (formatted using `CultureInfo.InvariantCulture` against `OrderDateUtc`). All resolved filenames are sanitized by `CsvSanitizer` against path traversal and guaranteed to end with `.csv`. For FTP/SFTP:

- The file is uploaded under a temporary name (`.{fileName}.{hash}.part`) and gets its real name when it is complete, so a supplier's import never reads half a file. If the server does not allow that, the file is uploaded directly. Let your supplier's import ignore names that start with a dot or end with `.part`.
- An existing file counts as delivered only when its contents are the same. Merchello never overwrites another file: when the name is taken, for example because a template has only the date, the order gets the name `{fileName}-{OrderId:N}.csv`.
- Put `{OrderNumber}` or `{OrderId}` in the template. With a name that several orders share, two servers that upload at the same moment can still get in each other's way on FTP.

A server that stops answering is given up after 30 seconds, and a whole delivery after two minutes. If a connection breaks or times out and it is not clear whether the order arrived, the order waits as `FulfilmentFailed` with an explanation. Staff see a warning before they release or retry it. An order email that is already queued is not queued a second time.

## Trigger Policies

Configured per supplier via `SupplierDirectSubmissionTrigger`:

- **`OnPaid` (default):** Submits automatically when full payment is confirmed (`FulfilmentSubmissionSource.PaymentCreated`).
- **`ExplicitRelease` (Supplier Direct only):** Holds the order until staff explicitly release it after full payment via:

```text
POST /umbraco/api/v1/orders/{orderId}/fulfillment/release
```

## Supplier Profile Configuration

Configure per-supplier delivery settings in the backoffice (**Merchello → Logistics → Suppliers → [Supplier]**) or via the Suppliers Admin API (`POST /umbraco/api/v1/suppliers` or `PUT /umbraco/api/v1/suppliers/{id}` using `supplierDirectProfile`). The controller maps `SupplierDirectProfileDto` to `SupplierDirectProfile` and stores it in `Supplier.ExtendedData["Fulfilment:SupplierDirect:Profile"]`:

```json
{
  "submissionTrigger": "OnPaid",
  "deliveryMethod": "Email",
  "emailSettings": {
    "recipientEmail": "orders@supplier.com",
    "ccAddresses": ["warehouse@supplier.com"],
    "subjectTemplate": "Belts Order {Date:yyyy-MM-dd}",
    "attachCsv": true,
    "useEmptyBody": true
  },
  "ftpSettings": {
    "host": "sftp.supplier.com",
    "port": 22,
    "username": "merchello",
    "password": "***",
    "remotePath": "/orders/incoming",
    "useSftp": true,
    "hostFingerprint": "SHA256:AbCdEfGhIjKlMnOpQrStUvWxYz0123456789+/abcde"
  },
  "csvSettings": {
    "fileNameTemplate": "Belts_{OrderNumber}.csv",
    "quoteAllFields": true,
    "includeUtf8Bom": false,
    "sanitizeFormulas": false,
    "columns": {
      "OrderNumber": "PO Number",
      "OrderDate": "Order Date",
      "Sku": "Item Code",
      "Quantity": "Qty",
      "CountyStateName": "County/State",
      "CountryName": "Country"
    },
    "staticColumns": { "AccountNumber": "MERCH-001" }
  }
}
```

## CSV Column Mapping & Formatting

[`CsvColumnMapping`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/SupplierDirect/Csv/CsvColumnMapping.cs) defines per-supplier CSV generation options (used for **Email with CSV attachment**, **FTP**, and **SFTP**):

- **`columns`:** Ordered map of internal field key → CSV header. Defaults to 14 columns: `OrderNumber`, `Sku`, `ProductName`, `Quantity`, `UnitPrice`, `RecipientName`, `Company`, `AddressOne`, `AddressTwo`, `TownCity`, `CountyState`, `PostalCode`, `CountryCode`, `Phone`. Additional built-in keys: `OrderDate` (`yyyy-MM-dd`), `CustomerEmail`, `CustomerPhone`, `RequestedDeliveryDate`, `InternalNotes`, `CustomerNote`, `DeliveryInstructions`, `IsGift`, `GiftMessage`, `ShippingServiceCode`, `CurrencyCode`, `StoreCurrencyCode`, `UnitPriceInStoreCurrency`, `Weight`, `Barcode`, `CountyStateName` (full county/state name with fallback to `CountyState`), and `CountryName` (full country name with fallback to `CountryCode`); any other key resolves from line-item then order `ExtendedData`.
- **`staticColumns`:** Fixed `Header: Value` pairs appended to every row.
- **`fileNameTemplate`:** Optional filename template (defaults to `{OrderNumber}-{OrderId:N}.csv`). Supports `{OrderNumber}`, `{OrderId}`, `{Date}`, and `{Date:<format>}`.
- **`quoteAllFields`** (default `false`): Wraps every header and cell value (including empty cells as `""`) in double quotes, doubling embedded quotes.
- **`includeUtf8Bom`** (default `true`): Prepends a UTF-8 BOM (`0xEF 0xBB 0xBF`) for Excel compatibility; disable if a downstream parser rejects leading BOM bytes.
- **`sanitizeFormulas`** (default `true`): Prefixes leading `=`, `+`, `-`, `@`, tab, CR, or LF characters with `'` to prevent spreadsheet formula injection. Disable only for automated machine parsers (such as EasyCSV or 3PL email parsers) that require raw leading `+` on international phone numbers (e.g. `+44...`).

## Error Handling & Retries

[`SupplierDirectErrorClassifier`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/SupplierDirect/SupplierDirectErrorClassifier.cs) maps failures to `ErrorClassification`:

- **Retryable:** `TransientNetwork`, `TransientAuth`, `Unknown`; automatically retried by `FulfilmentRetryJob`.
- **Non-retryable (fail fast → `OrderStatus.FulfilmentFailed`):** `ConfigurationError`, `PermissionError` (including missing `HostFingerprint` or missing supplier profile).

## Next Steps

- [Fulfilment System Overview](fulfilment-overview.md): provider resolution, retry schedule, and background jobs
- [ShipBob Integration](shipbob.md): REST 3PL fulfilment with webhook tracking
- [Warehouses & Suppliers](../store-configuration/warehouses.md): managing suppliers and linked warehouses
- [Email System](../email/email-overview.md): configuring the `fulfilment.supplier_order` email template
