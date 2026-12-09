# Umbraco.Community.Merchello.Deploy

Umbraco Deploy / Cloud UDI artifact connector for **Merchello** on Umbraco 17 LTS (`2.x`, Umbraco `[17.4.0, 18.0.0)`) and Umbraco 18 (`3.x`, Umbraco `[18.0.0, 19.0.0)`).

## Features

- Registers native `umb://merchello-store-config/{guid}` UDI support via `UdiParser`.
- Serializes deterministic, SHA-256 content-hashed `MerchelloStoreConfigArtifact` envelopes containing zero customer PII and zero encrypted provider secrets.
- Supports dry-run diff previews (`ProcessDryRunAsync`), idempotent multi-store environment transfers (`ProcessAsync`), and full multi-store artifact package JSON export/import (`ExportPackageJsonAsync` / `ImportPackageJsonAsync`).

## Installation

```bash
# Umbraco 17 LTS (2.x) — use --version 3.* for Umbraco 18
dotnet add package Umbraco.Community.Merchello.Deploy --version 2.*
```

Documentation: [Environment Config Sync (uSync & Deploy)](https://YodasMyDad.github.io/Merchello/extending/config-sync-and-devops/).
