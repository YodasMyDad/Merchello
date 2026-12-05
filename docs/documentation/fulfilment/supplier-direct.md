# Supplier Direct Fulfilment

The built-in **Supplier Direct** provider (`key: "supplier-direct"`, [`SupplierDirectFulfilmentProvider.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/SupplierDirect/SupplierDirectFulfilmentProvider.cs)) transmits orders directly to dropship or non-API suppliers via **Email**, **FTP**, or **SFTP** (generating a CSV file for FTP/SFTP). Enable or disable registration via `Merchello:Fulfilment:SupplierDirect:Enabled` (default: `true`).

## Capabilities

Supports **order submission** only (`SupportsOrderCancellation`, `SupportsWebhooks`, `SupportsPolling`, `SupportsProductSync`, `SupportsInventorySync` are all `false`). `CreatesShipmentOnSubmission` is `true`, so a `Preparing` shipment is auto-created on submission.

There are **no provider-level delivery defaults** — each supplier must have a configured Supplier Direct profile or submission fails fast.

## Delivery Methods

| Method | Behavior & Defaults | Provider Reference |
| ------ | ------------------- | ------------------ |
| `Email` | Queues delivery for all enabled email configs on topic `fulfilment.supplier_order` (default subject `"New Order: {OrderNumber}"`; supports `{OrderNumber}` and `{SupplierName}` placeholders). Recipient priority: explicit `SupplierDirect:OrderEmail` > profile `recipientEmail` > `Supplier.ContactEmail`. Supports `ccAddresses` and sends store copy. | `email:{deliveryId}` |
| `Ftp` | Uploads UTF-8 (with BOM) CSV file. Default port `21`, passive mode and TLS enabled, 30 s timeout, default path `/orders`. | `ftp:{remoteFilePath}` |
| `Sftp` | Uploads UTF-8 (with BOM) CSV over SSH (default port `22`, 30 s timeout). Supports `hostFingerprint` verification; recommended over FTP. | `sftp:{remoteFilePath}` |

### File Naming & Idempotency (FTP/SFTP)

Filenames are deterministic: `{OrderNumber}-{OrderId:N}.csv` (e.g., `sftp:/orders/incoming/ORD-0001-a1b2c3d4e5f6...csv`), sanitized by `CsvSanitizer` against path traversal and CSV formula injection. Overwrite is disabled by default — if the file already exists on the remote server during a retry, upload succeeds idempotently.

## Trigger Policies

Configured per supplier via `SupplierDirectSubmissionTrigger`:

- **`OnPaid` (default):** Submits automatically when full payment is confirmed (`FulfilmentSubmissionSource.PaymentCreated`).
- **`ExplicitRelease` (Supplier Direct only):** Holds the order until staff explicitly release it after full payment via:

```text
POST /umbraco/api/v1/orders/{orderId}/fulfillment/release
```

## Supplier Profile Configuration

Configure per-supplier delivery settings via the Suppliers Admin API (`POST /umbraco/api/v1/suppliers` or `PUT /umbraco/api/v1/suppliers/{id}` using `supplierDirectProfile`). The controller maps `SupplierDirectProfileDto` to `SupplierDirectProfile` and stores it in `Supplier.ExtendedData["Fulfilment:SupplierDirect:Profile"]`:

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
    "hostFingerprint": "ssh-rsa 2048 xx:xx:xx..."
  },
  "csvSettings": {
    "columns": { "OrderNumber": "PO Number", "Sku": "Item Code", "Quantity": "Qty" },
    "staticColumns": { "AccountNumber": "MERCH-001" }
  }
}
```

## CSV Column Mapping

[`CsvColumnMapping`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/SupplierDirect/Csv/CsvColumnMapping.cs) defines:

- **`columns`** — Ordered map of internal field key → CSV header. Defaults to 14 columns: `OrderNumber`, `Sku`, `ProductName`, `Quantity`, `UnitPrice`, `RecipientName`, `Company`, `AddressOne`, `AddressTwo`, `TownCity`, `CountyState`, `PostalCode`, `CountryCode`, `Phone`. Additional built-in keys: `CustomerEmail`, `CustomerPhone`, `RequestedDeliveryDate`, `InternalNotes`, `ShippingServiceCode`, `Weight`, `Barcode`; any other key resolves from line-item then order `ExtendedData`.
- **`staticColumns`** — Fixed `Header: Value` pairs appended to every row.

## Error Handling & Secret Redaction

[`SupplierDirectErrorClassifier`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/SupplierDirect/SupplierDirectErrorClassifier.cs) maps failures to `ErrorClassification`:

- **Retryable:** `TransientNetwork`, `TransientAuth`, `Unknown` — retried by `FulfilmentRetryJob`.
- **Non-retryable (fail fast → `OrderStatus.FulfilmentFailed`):** `ConfigurationError`, `PermissionError`.

All error messages pass through `SupplierDirectSecretRedactor` so passwords, tokens, and credentials are never written to logs or error responses.

## Related Topics

- [Fulfilment System Overview](fulfilment-overview.md)
- [ShipBob Integration](shipbob.md)
- [Email System](../email/email-overview.md)
