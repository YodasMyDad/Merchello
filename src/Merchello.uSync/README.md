# Umbraco.Community.Merchello.uSync

Companion uSync integration for **Merchello** on Umbraco 17 LTS (`2.x`, `[17.4.0, 18.0.0)`), Umbraco 18 (`3.x`, `[18.0.0, 19.0.0)`), and Umbraco 19 (`4.x`, `[19.0.0, 20.0.0)`).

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
      "FolderPath": "uSync/v19/Merchello"
    }
  }
}
```

Documentation: [Environment Config Sync (uSync & Deploy)](https://YodasMyDad.github.io/Merchello/extending/config-sync-and-devops/).
