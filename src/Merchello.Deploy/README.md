# Umbraco.Community.Merchello.Deploy

Umbraco Deploy / Cloud UDI artifact connector for **Merchello** on Umbraco 17 LTS (`2.x`, `[17.4.0, 18.0.0)`), Umbraco 18 (`3.x`, `[18.0.0, 19.0.0)`), and Umbraco 19 (`4.x`, `[19.0.0, 20.0.0)`).

## Features

- Registers native `umb://merchello-store-config/{guid}` UDI support via `UdiParser`.
- Serializes deterministic, SHA-256 content-hashed `MerchelloStoreConfigArtifact` envelopes containing zero customer PII and zero encrypted provider secrets.
- Supports dry-run diff previews (`ProcessDryRunAsync`), idempotent multi-store environment transfers (`ProcessAsync`), and full multi-store artifact package JSON export/import (`ExportPackageJsonAsync` / `ImportPackageJsonAsync`).
- The same configuration gives the same hash on every server. A package import processes every artifact, then throws `MerchelloDeployImportException` when one or more failed.
- An import does not check Merchello permissions, because a deployment often runs without a user. Let only people deploy who may change all store settings. Every import is in Merchello's audit trail with the source `Deploy`.
- Packages of 2.14.2 and older still import. **Update the target site before the source site:** version 2.14.2 and older refuse packages of newer versions.

## Installation

```bash
# Umbraco 17 LTS (2.x) — use 3.* for Umbraco 18, or 4.* for Umbraco 19 (.NET 11)
dotnet add package Umbraco.Community.Merchello.Deploy --version 2.*
```

Documentation: [Environment Config Sync (uSync & Deploy)](https://YodasMyDad.github.io/Merchello/extending/config-sync-and-devops/).
