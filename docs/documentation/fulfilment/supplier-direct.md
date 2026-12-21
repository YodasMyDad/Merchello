---
description: Transmit dropship orders directly to non-API suppliers via Email, FTP, or SFTP CSV upload with encrypted credentials and fail-closed SFTP host key verification.
---

# Supplier Direct Fulfilment

The built-in **Supplier Direct** provider (`key: "supplier-direct"`, [`SupplierDirectFulfilmentProvider.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/SupplierDirect/SupplierDirectFulfilmentProvider.cs)) transmits orders directly to dropship or non-API suppliers via **Email**, **FTP**, or **SFTP** (uploading a UTF-8 CSV file for FTP/SFTP). Enable or disable provider registration via `Merchello:Fulfilment:SupplierDirect:Enabled` (default: `true`).

!!! note "Requires Advanced Mode"
    **Merchello → Logistics → Suppliers** and **Merchello → Configuration & Developer → Providers → Fulfilment** are only available when your store is in **Advanced Mode** (they are hidden in Simple Mode). Switch to **Advanced Mode** under **Merchello → Configuration & Developer → Store Settings** before setting up Supplier Direct (see [Store Settings & Modes](../store-configuration/store-settings.md)).

## Capabilities

Supports **order submission** only (`SupportsOrderCancellation`, `SupportsWebhooks`, `SupportsPolling`, `SupportsProductSync`, `SupportsInventorySync` are all `false`). `CreatesShipmentOnSubmission` is `true`, so a `Preparing` shipment is automatically created upon submission.

There are **no provider-level delivery defaults**. Each supplier must have a configured Supplier Direct profile or submission fails fast with a `ConfigurationError`.

## Step-by-Step Setup

1. **Enable Advanced Mode** under **Merchello → Configuration & Developer → Store Settings**.
2. **Verify provider status** under **Merchello → Configuration & Developer → Providers → Fulfilment → Supplier Direct** (if using **Email** delivery, confirm you have an enabled email configuration for topic `fulfilment.supplier_order` under **Merchello → Configuration & Developer → Emails**).
3. **Configure each supplier** under **Merchello → Logistics → Suppliers → [Supplier]** (or via the Suppliers Admin API below):
   - Assign **Supplier Direct** as the supplier's default fulfilment provider (or assign it on a warehouse linked to that supplier).
   - Choose `Email`, `Ftp`, or `Sftp`, set the trigger policy (`OnPaid` or `ExplicitRelease`), and enter recipient or server details.
   - For **SFTP**, enter the server's verified **`HostFingerprint`** (required; see SFTP Security below).
4. **Test with a sandbox or manual order:** Pay a test order containing a product stocked at that supplier's warehouse (or call `/orders/{orderId}/fulfillment/release` if using `ExplicitRelease`) and verify the email or uploaded CSV file.

## Delivery Methods

| Method | Behavior & Defaults | Provider Reference |
| ------ | ------------------- | ------------------ |
| `Email` | Queues delivery for all enabled email configs on topic `fulfilment.supplier_order` (default subject `"New Order: {OrderNumber}"`; supports `{OrderNumber}` and `{SupplierName}` placeholders). Recipient priority: explicit `SupplierDirect:OrderEmail` > profile `recipientEmail` > `Supplier.ContactEmail`. Supports `ccAddresses` and sends a store copy. | `email:{deliveryId}` |
| `Ftp` | Uploads UTF-8 (with BOM) CSV file. Default port `21`, passive mode and TLS (FTPS) enabled, 30 s timeout, default path `/orders`. | `ftp:{remoteFilePath}` |
| `Sftp` | Uploads UTF-8 (with BOM) CSV over SSH (default port `22`, 30 s timeout). **Requires `HostFingerprint` (fail-closed)**; strongly recommended over FTP. | `sftp:{remoteFilePath}` |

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

### File Naming & Idempotency (FTP/SFTP)

Filenames are deterministic: `{OrderNumber}-{OrderId:N}.csv` (e.g., `sftp:/orders/incoming/ORD-0001-a1b2c3d4e5f6...csv`), sanitized by `CsvSanitizer` against path traversal and CSV formula injection. Overwrite is disabled by default. If the file already exists on the remote server during a retry, upload succeeds idempotently.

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
  "deliveryMethod": "Sftp",
  "emailSettings": {
    "recipientEmail": "orders@supplier.com",
    "ccAddresses": ["warehouse@supplier.com"]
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
    "columns": { "OrderNumber": "PO Number", "Sku": "Item Code", "Quantity": "Qty" },
    "staticColumns": { "AccountNumber": "MERCH-001" }
  }
}
```

## CSV Column Mapping

[`CsvColumnMapping`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/SupplierDirect/Csv/CsvColumnMapping.cs) defines:

- **`columns`:** Ordered map of internal field key → CSV header. Defaults to 14 columns: `OrderNumber`, `Sku`, `ProductName`, `Quantity`, `UnitPrice`, `RecipientName`, `Company`, `AddressOne`, `AddressTwo`, `TownCity`, `CountyState`, `PostalCode`, `CountryCode`, `Phone`. Additional built-in keys: `CustomerEmail`, `CustomerPhone`, `RequestedDeliveryDate`, `InternalNotes`, `ShippingServiceCode`, `Weight`, `Barcode`; any other key resolves from line-item then order `ExtendedData`.
- **`staticColumns`:** Fixed `Header: Value` pairs appended to every row.

## Error Handling & Retries

[`SupplierDirectErrorClassifier`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/SupplierDirect/SupplierDirectErrorClassifier.cs) maps failures to `ErrorClassification`:

- **Retryable:** `TransientNetwork`, `TransientAuth`, `Unknown`; automatically retried by `FulfilmentRetryJob`.
- **Non-retryable (fail fast → `OrderStatus.FulfilmentFailed`):** `ConfigurationError`, `PermissionError` (including missing `HostFingerprint` or missing supplier profile).

## Next Steps

- [Fulfilment System Overview](fulfilment-overview.md): provider resolution, retry schedule, and background jobs
- [ShipBob Integration](shipbob.md): REST 3PL fulfilment with webhook tracking
- [Warehouses & Suppliers](../store-configuration/warehouses.md): managing suppliers and linked warehouses
- [Email System](../email/email-overview.md): configuring the `fulfilment.supplier_order` email template
