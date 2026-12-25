#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Generates docs/documentation/llms.txt and docs/documentation/llms-full.txt from mkdocs.yml.
.DESCRIPTION
    Works identically on Windows PowerShell 5.1 and PowerShell 7+ (Linux/macOS/GitHub Actions).
    Verifies every markdown page listed in mkdocs.yml exists and produces canonical site URLs
    with zero broken links.
#>
[CmdletBinding()]
param(
    [string]$RepoRoot
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

# Not a default value of the parameter: Windows PowerShell 5.1 does not know $PSScriptRoot there when run with -File.
if (-not $RepoRoot) {
    $RepoRoot = Split-Path -Parent $PSScriptRoot
}

$mkdocsPath = Join-Path $RepoRoot "mkdocs.yml"
$docsDir = Join-Path $RepoRoot (Join-Path "docs" "documentation")

if (-not (Test-Path $mkdocsPath)) {
    throw "mkdocs.yml not found at '$mkdocsPath'."
}
if (-not (Test-Path $docsDir)) {
    throw "Documentation directory not found at '$docsDir'."
}

$mkdocsLines = Get-Content -Path $mkdocsPath -Encoding UTF8

# Extract basic metadata from mkdocs.yml
$siteName = "Merchello Documentation"
$siteDescription = "Enterprise ecommerce for Umbraco 17 LTS (v2), Umbraco 18 (v3), and Umbraco 19 (v4)."
$siteUrl = "https://YodasMyDad.github.io/Merchello/"
$repoUrl = "https://github.com/YodasMyDad/Merchello"

foreach ($line in $mkdocsLines) {
    if ($line -match '^site_name:\s*(.+?)\s*$') { $siteName = $Matches[1].Trim('"', "'") }
    elseif ($line -match '^site_description:\s*(.+?)\s*$') { $siteDescription = $Matches[1].Trim('"', "'") }
    elseif ($line -match '^site_url:\s*(.+?)\s*$') { $siteUrl = $Matches[1].Trim('"', "'") }
    elseif ($line -match '^repo_url:\s*(.+?)\s*$') { $repoUrl = $Matches[1].Trim('"', "'") }
}

if (-not $siteUrl.EndsWith("/")) {
    $siteUrl += "/"
}

# Parse nav: entries from mkdocs.yml preserving sections and page order
$inNav = $false
$currentTopSection = "Documentation"
$currentSubSection = $null
$navEntries = New-Object System.Collections.Generic.List[object]

foreach ($rawLine in $mkdocsLines) {
    if ($rawLine -match '^nav:\s*$') {
        $inNav = $true
        continue
    }
    if (-not $inNav) { continue }
    if ($rawLine -match '^\S' -and -not ($rawLine -match '^\s*#')) {
        break
    }
    if ([string]::IsNullOrWhiteSpace($rawLine) -or $rawLine -match '^\s*#') {
        continue
    }

    if ($rawLine -match '^(\s*)-\s+(.+?):\s*(.*?)\s*$') {
        $indent = $Matches[1].Length
        $label = $Matches[2].Trim('"', "'")
        $target = $Matches[3].Trim('"', "'")

        if ([string]::IsNullOrWhiteSpace($target)) {
            if ($indent -le 2) {
                $currentTopSection = $label
                $currentSubSection = $null
            } else {
                $currentSubSection = $label
            }
        } elseif ($target.EndsWith(".md", [System.StringComparison]::OrdinalIgnoreCase)) {
            $sectionHeading = if ($currentSubSection) { "$currentTopSection - $currentSubSection" } else { $currentTopSection }
            $navEntries.Add([PSCustomObject]@{
                Section = $sectionHeading
                Title   = $label
                RelPath = $target.Replace('\', '/')
            })
        }
    }
}

if ($navEntries.Count -eq 0) {
    throw "No markdown nav entries were parsed from mkdocs.yml."
}

function Get-DocMetadata {
    param([string]$FilePath)

    $content = [System.IO.File]::ReadAllText($FilePath, [System.Text.Encoding]::UTF8)
    $description = ""
    $body = $content

    if ($content -match '(?s)^---\r?\n(.*?)\r?\n---\r?\n(.*)$') {
        $frontMatter = $Matches[1]
        $body = $Matches[2]
        if ($frontMatter -match '(?m)^description:\s*(.+?)\s*$') {
            $description = $Matches[1].Trim('"', "'")
        }
    }

    if ([string]::IsNullOrWhiteSpace($description)) {
        foreach ($bLine in ($body -split "\r?\n")) {
            $trimmed = $bLine.Trim()
            if ([string]::IsNullOrWhiteSpace($trimmed)) { continue }
            if ($trimmed.StartsWith("#") -or $trimmed.StartsWith("<") -or $trimmed.StartsWith("!") -or $trimmed.StartsWith("---")) { continue }
            $description = ($trimmed -replace '\[([^\]]+)\]\([^\)]+\)', '$1')
            if ($description.Length -gt 180) {
                $description = $description.Substring(0, 177) + "..."
            }
            break
        }
    }

    # Optimize body for LLM consumption (strip presentation HTML, screenshots, and trailing Related/Next links)
    $llmBody = $body.Trim()
    $llmBody = [regex]::Replace($llmBody, '(?s)<figure\b[^>]*>.*?</figure>', '')
    $llmBody = [regex]::Replace($llmBody, '(?m)^\s*<div\b[^>]*>\s*$|^\s*</div>\s*$', '')
    $llmBody = [regex]::Replace($llmBody, '(?m)^\s*!\[[^\]]*\]\([^\)]+\)\s*$', '')
    $llmBody = [regex]::Replace($llmBody, '(?s)\r?\n##\s+(?:Related Guides|Next Steps|Related Documentation|See Also)\b.*$', '')
    $llmBody = [regex]::Replace($llmBody, '(\r?\n){3,}', "`n`n").Trim()

    return [PSCustomObject]@{
        Description = $description
        Body        = $llmBody
    }
}

function Convert-RelPathToCanonicalUrl {
    param([string]$BaseUrl, [string]$RelPath)

    $normalized = $RelPath.Replace('\', '/').TrimStart('/')
    if ($normalized -ieq "index.md") {
        return $BaseUrl
    }
    if ($normalized.EndsWith("/index.md", [System.StringComparison]::OrdinalIgnoreCase)) {
        $slug = $normalized.Substring(0, $normalized.Length - "index.md".Length)
        return "$BaseUrl$slug"
    }
    $withoutExt = $normalized.Substring(0, $normalized.Length - 3)
    return "$BaseUrl$withoutExt/"
}

# Validate every nav entry exists on disk and collect metadata
$missingFiles = New-Object System.Collections.Generic.List[string]
$resolvedDocs = New-Object System.Collections.Generic.List[object]

foreach ($entry in $navEntries) {
    $segments = $entry.RelPath -split '/'
    $fullPath = $docsDir
    foreach ($seg in $segments) {
        $fullPath = Join-Path $fullPath $seg
    }

    if (-not (Test-Path $fullPath)) {
        $missingFiles.Add($entry.RelPath)
        continue
    }

    $meta = Get-DocMetadata -FilePath $fullPath
    $canonicalUrl = Convert-RelPathToCanonicalUrl -BaseUrl $siteUrl -RelPath $entry.RelPath

    $resolvedDocs.Add([PSCustomObject]@{
        Section     = $entry.Section
        Title       = $entry.Title
        RelPath     = $entry.RelPath
        FullPath    = $fullPath
        Url         = $canonicalUrl
        Description = $meta.Description
        Body        = $meta.Body
    })
}

if ($missingFiles.Count -gt 0) {
    throw "Broken documentation links in mkdocs.yml: $($missingFiles -join ', ')"
}

# 1. Build docs/documentation/llms.txt (curated llmstxt.org format)
$llmsLines = New-Object System.Collections.Generic.List[string]
$llmsLines.Add("# $siteName")
$llmsLines.Add("")
$llmsLines.Add("> $siteDescription")
$llmsLines.Add("")
$llmsLines.Add('Merchello ships in lockstep major versions: **2.x** for Umbraco 17 LTS (`[17.4.0, 18.0.0)`, `.NET 10`), **3.x** for Umbraco 18 (`[18.0.0, 19.0.0)`, `.NET 10`), and **4.x** for Umbraco 19 (`[19.0.0, 20.0.0)`, `.NET 11`). All three lines share Umbraco''s SQLite or SQL Server database with identical EF Core migrations and include a built-in OAuth 2.1 Streamable HTTP MCP server at `/merchello/mcp`.')
$llmsLines.Add("")
$llmsLines.Add("## Machine-Readable Bundles & Agent Skill")
$llmsLines.Add("")
$llmsLines.Add("- [Full Key Documentation Bundle (llms-full.txt)](${siteUrl}llms-full.txt): Single-fetch concatenation of installation, store configuration, storefront views, basket/checkout, providers, RBAC, APIs, Umbraco.AI, and MCP guides.")
$llmsLines.Add("- [Merchello Developer Agent Skill (SKILL.md)](${repoUrl}/blob/main/skills/merchello-umbraco-setup/SKILL.md): Installable playbook for Claude Code, Cursor, Antigravity, VS Code Copilot, and Codex.")
$llmsLines.Add("")

$lastSection = ""
foreach ($doc in $resolvedDocs) {
    if ($doc.Section -ne $lastSection) {
        if ($lastSection -ne "") {
            $llmsLines.Add("")
        }
        $llmsLines.Add("## $($doc.Section)")
        $llmsLines.Add("")
        $lastSection = $doc.Section
    }

    if ([string]::IsNullOrWhiteSpace($doc.Description)) {
        $llmsLines.Add("- [$($doc.Title)]($($doc.Url))")
    } else {
        $llmsLines.Add("- [$($doc.Title)]($($doc.Url)): $($doc.Description)")
    }
}
$llmsLines.Add("")

# 2. Build docs/documentation/llms-full.txt (curated key guides concatenated, presentation HTML stripped)
$curatedPaths = @(
    "getting-started/installation.md",
    "getting-started/ways-to-build.md",
    "getting-started/project-structure.md",
    "getting-started/build-your-store.md",
    "getting-started/configuration-reference.md",
    "getting-started/headless-spa-guide.md",
    "getting-started/migrating-from-umbraco-commerce.md",
    "getting-started/go-live-checklist.md",
    "getting-started/upgrading.md",
    "widgets/index.md",
    "widgets/web-components.md",
    "widgets/razor-widgets.md",
    "store-configuration/store-settings.md",
    "store-configuration/permissions-and-rbac.md",
    "store-configuration/audit-trail.md",
    "storefront/drop-in-widgets.md",
    "storefront/storefront-context.md",
    "storefront/price-display.md",
    "products/products-overview.md",
    "products/variants-and-options.md",
    "products/bundles.md",
    "products/subscriptions.md",
    "products/gift-cards.md",
    "products/product-reviews.md",
    "products/product-search.md",
    "products/product-seo.md",
    "products/collections-and-categories.md",
    "products/product-views.md",
    "products/product-import-export.md",
    "global-commerce/multi-store.md",
    "global-commerce/multi-store-storefront.md",
    "global-commerce/markets-and-price-lists.md",
    "global-commerce/multi-language.md",
    "shopping/basket-service.md",
    "checkout/checkout-flow.md",
    "checkout/checkout-steps.md",
    "orders/returns-and-rma.md",
    "orders/draft-orders-and-quotes.md",
    "orders/custom-statuses-and-documents.md",
    "discounts/discounts-overview.md",
    "product-feeds/product-feeds-overview.md",
    "payments/payment-system-overview.md",
    "payments/payment-providers.md",
    "shipping/shipping-overview.md",
    "shipping/flat-rate-shipping.md",
    "tax/tax-overview.md",
    "ai/mcp-server.md",
    "ai/developer-setup-with-ai.md",
    "ai/umbraco-ai.md",
    "automation/index.md",
    "extending/extension-manager.md",
    "extending/discount-rules-and-adapters.md",
    "extending/creating-search-providers.md",
    "extending/creating-review-providers.md",
    "extending/creating-import-source-adapters.md",
    "notifications/notification-system.md",
    "extending/config-sync-and-devops.md",
    "extending/automated-testing.md",
    "extending/ui-extension-manifests.md",
    "extending/creating-payment-providers.md",
    "api/storefront-api.md",
    "api/checkout-api.md",
    "api/admin-api.md",
    "health-checks/health-checks.md",
    "background-jobs/background-jobs.md"
)

$docsByPath = @{}
foreach ($doc in $resolvedDocs) {
    $docsByPath[$doc.RelPath] = $doc
}

$fullLines = New-Object System.Collections.Generic.List[string]
$fullLines.Add("# $siteName - Full Key Guides (llms-full.txt)")
$fullLines.Add("")
$fullLines.Add("> $siteDescription")
$fullLines.Add("> Canonical index: ${siteUrl}llms.txt")
$fullLines.Add("")

$includedCount = 0
foreach ($rel in $curatedPaths) {
    if (-not $docsByPath.ContainsKey($rel)) {
        throw "Curated llms-full.txt guide '$rel' was not found in mkdocs.yml nav."
    }
    $doc = $docsByPath[$rel]
    $fullLines.Add("================================================================================")
    $fullLines.Add("TITLE: $($doc.Title)")
    $fullLines.Add("SECTION: $($doc.Section)")
    $fullLines.Add("URL: $($doc.Url)")
    $fullLines.Add("SOURCE: docs/documentation/$($doc.RelPath)")
    $fullLines.Add("================================================================================")
    $fullLines.Add("")
    $fullLines.Add($doc.Body)
    $fullLines.Add("")
    $includedCount++
}

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$llmsOutPath = Join-Path $docsDir "llms.txt"
$llmsFullOutPath = Join-Path $docsDir "llms-full.txt"

[System.IO.File]::WriteAllText($llmsOutPath, ($llmsLines -join "`n"), $utf8NoBom)
[System.IO.File]::WriteAllText($llmsFullOutPath, ($fullLines -join "`n"), $utf8NoBom)

Write-Output "Generated $llmsOutPath ($($resolvedDocs.Count) indexed pages)"
Write-Output "Generated $llmsFullOutPath ($includedCount curated full guides)"
