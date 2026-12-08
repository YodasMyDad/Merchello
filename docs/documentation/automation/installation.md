---
title: Installation & Database Setup
description: "Install Umbraco.Community.Merchello.Automate alongside Umbraco.Automate, configure SQLite or SQL Server persistence, and tune Merchello:Automate appsettings options."
---

# Installation & Database Setup

`Umbraco.Community.Merchello.Automate` ships in lockstep with Merchello's major release lines for Umbraco 17 LTS and Umbraco 18.

## Version Compatibility

| `Umbraco.Community.Merchello.Automate` | Umbraco CMS | `Umbraco.Automate.Core` |
| --- | --- | --- |
| **`2.x`** | `[17.4.0, 18.0.0)` | `[17.6.0, 18.0.0)` |
| **`3.x`** | `[18.0.0, 19.0.0)` | `[18.6.0, 19.0.0)` |

## 1. Install the NuGet Packages

Install both **`Umbraco.Automate`** (the runtime engine + Backoffice UI) and **`Umbraco.Community.Merchello.Automate`** (Merchello's 28 triggers, 25 actions, notification bridge, and RBAC middleware):

=== "Umbraco 17 LTS (Merchello 2.x)"

    ```bash
    dotnet add package Umbraco.Automate --version 17.*
    dotnet add package Umbraco.Community.Merchello.Automate --version 2.4.0
    ```

=== "Umbraco 18 (Merchello 3.x)"

    ```bash
    dotnet add package Umbraco.Automate --version 18.*
    dotnet add package Umbraco.Community.Merchello.Automate --version 3.4.0
    ```

!!! note "No `Program.cs` wiring required"
    `MerchelloAutomateComposer` automatically calls `builder.AddMerchelloAutomate()` during Umbraco startup (with an idempotency marker so repeated calls are safe). Umbraco Automate discovers all 28 triggers and 25 actions automatically via `IDiscoverable`.

## 2. Configure Umbraco Automate Persistence

Umbraco Automate persists automations, run history, step logs, and approvals in its own EF Core schema.

### Local Development (Shared SQLite)

Point Umbraco Automate at Umbraco's existing `umbracoDbDSN` connection string in `appsettings.Development.json`:

```json
{
  "Umbraco": {
    "Automate": {
      "UseNamedConnectionString": "umbracoDbDSN"
    }
  }
}
```

### Production (SQL Server Recommended)

For high-volume stores, use a dedicated SQL Server connection string (`umbracoAutomateDSN`) or shared SQL Server database so workflow run logs do not compete with SQLite single-writer locks:

```json
{
  "ConnectionStrings": {
    "umbracoDbDSN": "Server=...;Database=MyStore;...",
    "umbracoAutomateDSN": "Server=...;Database=MyStoreAutomate;..."
  },
  "Umbraco": {
    "Automate": {
      "UseNamedConnectionString": "umbracoAutomateDSN"
    }
  }
}
```

## 3. Configure `Merchello:Automate` Options

All options under `Merchello:Automate` have safe defaults and can be omitted unless you want to customize behavior or opt in to automated payment-gateway mutations:

```json
{
  "Merchello": {
    "Automate": {
      "Enabled": true,
      "AllowFinancialMutations": false,
      "MaxSearchResults": 50
    }
  }
}
```

| Setting | Type | Default | Description |
| --- | --- | --- | --- |
| `Enabled` | `bool` | `true` | Master kill-switch for bridging Merchello domain notifications into Umbraco Automate triggers. Set to `false` during bulk migrations or maintenance windows. |
| `AllowFinancialMutations` | `bool` | `false` | Host-level safety switch governing payment-gateway money-movement actions (`Capture Payment`, `Void Authorization`, and `Process Refund`). Must be explicitly set to `true` in `appsettings.json` to opt in. Even when `true`, Service Account RBAC verbs and store-currency refund caps are strictly enforced. |
| `MaxSearchResults` | `int` | `50` | Hard upper bound (clamped `1..100`) on items returned by list/search actions (`Search Invoices`, `Get Low Stock Products`) to protect Automate run payload sizes. |

## 4. First-Run Backoffice Setup

Once your site boots, confirm both **Merchello** and **Automation** sections appear in the Umbraco Backoffice top navigation:

1. **Create an Umbraco API User (Service Account)** in **Users** with a dedicated User Group granted `Merchello` section access and only the granular `Merchello.*` permissions your workflows need.
2. **Create an Automation Workspace** in **Automation → Workspaces** (for example, `Merchello Store`) and bind it to that Service Account.
3. Open an automation inside that workspace and verify the **Merchello** group appears in both the Trigger picker (28 triggers) and Action picker (25 actions).

## Next Steps

- [Workspaces, Security & Permissions](security-and-permissions.md)
- [Workflow Recipes & Cookbook](recipes.md)
