# Contributing Guidelines

Contributions to Merchello are welcome! Read [AGENTS.md](../AGENTS.md) and `docs/internal/` before making architectural changes.

## Local Test Site

`src/Merchello.Site` is a working Umbraco + Merchello test store configured for unattended install. Check `src/Merchello.Site/appsettings.json` (`Umbraco:CMS:Unattended`) for local login credentials.

## Build & Test Commands

```powershell
# 1. Build frontend bundles (required before packing NuGet or testing backoffice/checkout UI)
Push-Location src/Merchello/Client; npm ci; npm run build; Pop-Location
Push-Location src/Merchello.ActionExamples/Client; npm ci; npm run build; Pop-Location

# 2. Restore, build, and test .NET solution
dotnet restore src/Merchello.sln
dotnet build src/Merchello.sln --no-restore
dotnet test src/Merchello.Tests/Merchello.Tests.csproj --no-build

# 3. Frontend unit tests (optional when touching Client/)
Push-Location src/Merchello/Client; npm run test:run; Pop-Location
```

## Documentation & Architecture

- **Architecture & coding invariants:** [AGENTS.md](../AGENTS.md) and `docs/internal/` (domain model, EF Core dual-provider migrations, backoffice UI rules, subsystem deep dives).
- **EF Core migrations:** Always generate dual-provider SQLite + SQL Server migrations via `.\scripts\add-migration.ps1` (never manually).
- **Public docs:** `docs/documentation/` (validated with `mkdocs build --strict`).
