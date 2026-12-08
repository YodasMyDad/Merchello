# Umbraco.Community.Merchello.uSync

Companion uSync integration for **Merchello** on Umbraco v17+.

## What It Syncs

Automatically exports and imports deterministic, **zero-PII, zero-secret** Merchello store configuration into `uSync/v17/Merchello/{storeKey}.json` and `{storeKey}.config` whenever uSync Export or Import runs:

- Store display, tax, rounding, measurement, and invoice numbering settings
- Tax Groups and regional Tax Group Rates
- Markets (countries, currencies, rounding rules, tax-inclusive overrides)
- Custom Order Sub-Statuses
- Print & Export Document Templates
- Email Notification Templates
- Non-secret provider metadata (encrypted API keys and secrets are **never** exported)

## Installation

```bash
dotnet add package Umbraco.Community.Merchello.uSync
```

Zero wiring required — `MerchelloUSyncComposer` auto-registers with Umbraco and uSync on startup.
