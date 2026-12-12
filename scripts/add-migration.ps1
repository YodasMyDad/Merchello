# Add EF Core Migration Script
# Creates migrations for both SQLite and SQL Server providers.
# Enforces tri-branch migration parity: migrations MUST be scaffolded on v17/main (EF Core 10, Umbraco 17)
# and merged/cherry-picked to v18/main and v19/main (never scaffolded on v18/* or v19/*).
# The guard fails closed on the versions pinned in src/Directory.Packages.props, not on the branch name, so a
# detached HEAD or a feature branch cut from v18/main or v19/main is refused too. If the SQL Server migration
# fails after the SQLite one was created, the SQLite migration is removed again so the providers never diverge.

param(
    [string]$Name,
    [switch]$Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

# Major of a NuGet version or range ("10.0.16" -> 10, "[17.4.0, 18.0.0)" -> 17); $null when it is not a literal version.
function Get-VersionMajor {
    param([string]$Version)

    if ($Version -match '^\s*[\[\(]?\s*(\d+)\.') {
        return [int]$Matches[1]
    }

    return $null
}

# Reasons this checkout must not scaffold migrations; empty only when every pinned EF Core package is major 10
# and every Umbraco CMS version is major 17 (the v17/main line). Missing or non-literal versions are refused.
function Get-MigrationParityBlockers {
    param([Parameter(Mandatory = $true)][string]$PackagesPropsPath)

    if (-not (Test-Path -LiteralPath $PackagesPropsPath -PathType Leaf)) {
        return @("'$PackagesPropsPath' was not found, so the pinned EF Core and Umbraco versions cannot be verified.")
    }

    $props = New-Object System.Xml.XmlDocument
    $props.Load($PackagesPropsPath)

    $pins = @(
        @{
            Label = "EF Core (Microsoft.EntityFrameworkCore*)"
            RequiredMajor = 10
            Versions = @($props.SelectNodes("//*[local-name()='PackageVersion'][@Include='Microsoft.EntityFrameworkCore' or starts-with(@Include, 'Microsoft.EntityFrameworkCore.')]") | ForEach-Object { $_.GetAttribute("Version") })
        },
        @{
            Label = "Umbraco CMS (UmbracoCmsPackageVersion)"
            RequiredMajor = 17
            Versions = @($props.SelectNodes("//*[local-name()='UmbracoCmsPackageVersion']") | ForEach-Object { $_.InnerText })
        }
    )

    $blockers = @()
    foreach ($pin in $pins) {
        if ($pin.Versions.Count -eq 0) {
            $blockers += "No $($pin.Label) version is pinned in '$PackagesPropsPath'."
        }

        foreach ($version in $pin.Versions) {
            if ((Get-VersionMajor $version) -ne $pin.RequiredMajor) {
                $blockers += "$($pin.Label) is pinned to '$version'; migrations are only scaffolded where it is major $($pin.RequiredMajor)."
            }
        }
    }

    return @($blockers | Select-Object -Unique)
}

function Get-MigrationFileNames {
    param([Parameter(Mandatory = $true)][string]$Directory)

    if (-not (Test-Path -LiteralPath $Directory -PathType Container)) {
        return @()
    }

    return @(Get-ChildItem -LiteralPath $Directory -File | ForEach-Object { $_.Name })
}

# Navigate to repo root (parent of scripts folder)
$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot

try {
    $parityBlockers = @(Get-MigrationParityBlockers -PackagesPropsPath (Join-Path $repoRoot "src/Directory.Packages.props"))

    $currentBranch = (& git rev-parse --abbrev-ref HEAD 2>$null)
    if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($currentBranch)) {
        $branchName = $currentBranch.Trim()
        if ($branchName -like "v18/*" -or $branchName -like "v19/*") {
            $parityBlockers += "Branch '$branchName' is an Umbraco 18/19 release line."
        }
    }

    if ($parityBlockers.Count -gt 0) {
        if (-not $Force) {
            Write-Host "Refusing to scaffold EF Core migrations in this checkout:" -ForegroundColor Red
            $parityBlockers | ForEach-Object { Write-Host "  - $_" -ForegroundColor Red }
            Write-Host "Generate migrations on v17/main (EF Core 10, Umbraco 17) and cherry-pick/merge them to v18/main and v19/main for tri-branch parity. Pass -Force to override." -ForegroundColor Red
            exit 1
        }

        Write-Warning "-Force: ignoring the tri-branch migration parity guard: $($parityBlockers -join ' ')"
    }

    $migrationName = if ([string]::IsNullOrWhiteSpace($Name)) {
        Read-Host "Enter migration name"
    }
    else {
        $Name
    }

    if ([string]::IsNullOrWhiteSpace($migrationName)) {
        Write-Host "Migration name cannot be empty" -ForegroundColor Red
        exit 1
    }

    $sqliteMigrationsDirectory = Join-Path $repoRoot "src/Merchello.Core.Sqlite/Migrations"
    $sqliteFilesBefore = @(Get-MigrationFileNames -Directory $sqliteMigrationsDirectory)

    Write-Host "`nCreating SQLite migration..." -ForegroundColor Cyan
    & dotnet ef migrations add $migrationName --project src/Merchello.Core.Sqlite --startup-project src/Merchello.Core.Sqlite
    if ($LASTEXITCODE -ne 0) {
        Write-Host "SQLite migration creation failed with exit code $LASTEXITCODE." -ForegroundColor Red
        exit $LASTEXITCODE
    }

    Write-Host "`nCreating SQL Server migration..." -ForegroundColor Cyan
    & dotnet ef migrations add $migrationName --project src/Merchello.Core.SqlServer --startup-project src/Merchello.Core.SqlServer
    $sqlServerExitCode = $LASTEXITCODE
    if ($sqlServerExitCode -ne 0) {
        Write-Host "SQL Server migration creation failed with exit code $sqlServerExitCode. Removing the SQLite migration '$migrationName' so the providers do not diverge..." -ForegroundColor Red

        # Without --force, EF refuses to remove a migration that has been applied to the design-time database.
        & dotnet ef migrations remove --project src/Merchello.Core.Sqlite --startup-project src/Merchello.Core.Sqlite
        $removeExitCode = $LASTEXITCODE

        $sqliteFilesAfter = @(Get-MigrationFileNames -Directory $sqliteMigrationsDirectory)
        $sqliteFileChanges = @($sqliteFilesAfter | Where-Object { $sqliteFilesBefore -notcontains $_ }) +
            @($sqliteFilesBefore | Where-Object { $sqliteFilesAfter -notcontains $_ })

        if ($removeExitCode -ne 0 -or $sqliteFileChanges.Count -gt 0) {
            Write-Host "ROLLBACK FAILED (dotnet ef migrations remove exit code $removeExitCode). SQLite and SQL Server migrations have DIVERGED. Before retrying, restore src/Merchello.Core.Sqlite/Migrations to its state before this run (remove the '$migrationName' migration files and revert MerchelloDbContextModelSnapshot.cs). Changed files: $($sqliteFileChanges -join ', ')" -ForegroundColor Red
        }
        else {
            Write-Host "Removed the SQLite migration '$migrationName'. Fix the SQL Server error above, then run this script again." -ForegroundColor Yellow
        }

        exit $sqlServerExitCode
    }

    Write-Host "`nDone!" -ForegroundColor Green
}
finally {
    Pop-Location
}
