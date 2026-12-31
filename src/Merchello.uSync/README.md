# Umbraco.Community.Merchello.uSync

Companion uSync integration for **Merchello** on Umbraco 17 LTS (`2.x`, `[17.4.0, 18.0.0)`), Umbraco 18 (`3.x`, `[18.1.0, 19.0.0)`), and Umbraco 19 (`4.x`, `[19.0.0, 20.0.0)`).

## What It Syncs

Automatically exports and imports deterministic, **zero-PII, zero-secret** Merchello store configuration into `{FolderPath}/{storeKey}.json` and `{storeKey}.config` whenever uSync Export or Import runs:

| Merchello Line | Umbraco / uSync | Default `FolderPath` |
| --- | --- | --- |
| **`2.x`** | Umbraco 17 LTS (`uSync 17.x`) | `uSync/v17/Merchello` |
| **`3.x`** | Umbraco 18 (`uSync 18.x`) | `uSync/v18/Merchello` |
| **`4.x`** | Umbraco 19 (`uSync 19.x`) | `uSync/v19/Merchello` |

- Store display, tax, rounding, measurement, and invoice numbering settings
- Tax Groups and regional Tax Group Rates
- Markets (countries, currencies, rounding rules, tax-inclusive overrides)
- Custom Order Sub-Statuses
- Print & Export Document Templates
- Email Notification Templates
- Non-secret provider metadata (encrypted API keys and secrets are **never** exported)

## Installation & Configuration

```bash
# Umbraco 17 LTS (2.x) — use 3.* for Umbraco 18, or 4.* for Umbraco 19 (.NET 11)
dotnet add package Umbraco.Community.Merchello.uSync --version 2.*
```

Zero wiring required — `MerchelloUSyncComposer` auto-registers with Umbraco and uSync on startup. Optional `appsettings.json` overrides (default `FolderPath` matches the Umbraco major line: `uSync/v17/Merchello`, `uSync/v18/Merchello`, or `uSync/v19/Merchello`):

```json
{
  "Merchello": {
    "uSync": {
      "Enabled": true,
      "ImportAtStartup": false,
      "FolderPath": "uSync/v19/Merchello"
    }
  }
}
```

## Checks and Errors

- Each file is checked against the hash in its `.config` manifest. Other line endings, indentation or a byte order mark are fine, so files can move between Windows, Linux and macOS through Git. A changed value is refused.
- An import does not check Merchello permissions, because uSync often runs without a user. Give access to uSync and its files only to people who may change all store settings. Every import is in Merchello's audit trail with the source `uSync`.
- Every store file has its own row in uSync's result list (**Report** and **Import**). One refused file does not stop the others.
- At start-up, Merchello's files never overwrite store settings by themselves. uSync's `ImportAtStartup` includes them only when `Merchello:uSync:ImportAtStartup` is `true`. uSync's `ImportOnFirstBoot` includes them only when Merchello has not been set up or used on the site.
- **Merchello → Health Checks → uSync Store Configuration Files** and the Umbraco log show files that were refused, and files that differ but were not imported at start-up.
- Files of older releases still import.

Documentation: [Environment Config Sync (uSync & Deploy)](https://YodasMyDad.github.io/Merchello/extending/config-sync-and-devops/).
