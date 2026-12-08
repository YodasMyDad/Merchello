# Umbraco.Community.Merchello.Deploy

Umbraco Deploy / Cloud UDI artifact connector for **Merchello** on Umbraco v17+.

## Features

- Registers native `umb://merchello-store-config/{guid}` UDI support via `UdiParser`.
- Serializes deterministic, SHA-256 content-hashed `MerchelloStoreConfigArtifact` envelopes containing zero customer PII and zero encrypted provider secrets.
- Supports dry-run diff previews (`ProcessDryRunAsync`), idempotent multi-store environment transfers (`ProcessAsync`), and full multi-store artifact package JSON export/import (`ExportPackageJsonAsync` / `ImportPackageJsonAsync`).

## Installation

```bash
dotnet add package Umbraco.Community.Merchello.Deploy
```
