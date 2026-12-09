# Umbraco.Community.Merchello.uSync

Companion uSync integration for **Merchello** on Umbraco 17 LTS (`2.x`, Umbraco `[17.4.0, 18.0.0)`) and Umbraco 18 (`3.x`, Umbraco `[18.0.0, 19.0.0)`).

## What It Syncs

Automatically exports and imports deterministic, **zero-PII, zero-secret** Merchello store configuration into `uSync/v17/Merchello/{storeKey}.json` and `{storeKey}.config` whenever uSync Export or Import runs:

- Store display, tax, rounding, measurement, and invoice numbering settings
- Tax Groups and regional Tax Group Rates
- Markets (countries, currencies, rounding rules, tax-inclusive overrides)
- Custom Order Sub-Statuses
- Print & Export Document Templates
- Email Notification Templates
- Non-secret provider metadata (encrypted API keys and secrets are **never** exported)

## Installation & Configuration

```bash
# Umbraco 17 LTS (2.x) — use --version 3.* for Umbraco 18
dotnet add package Umbraco.Community.Merchello.uSync --version 2.*
```

Zero wiring required — `MerchelloUSyncComposer` auto-registers with Umbraco and uSync on startup. Optional `appsettings.json` overrides (defaults shown):

```json
{
  "Merchello": {
    "uSync": {
      "Enabled": true,
      "FolderPath": "uSync/v17/Merchello"
    }
  }
}
```

Documentation: [Environment Config Sync (uSync & Deploy)](https://YodasMyDad.github.io/Merchello/extending/config-sync-and-devops/).
