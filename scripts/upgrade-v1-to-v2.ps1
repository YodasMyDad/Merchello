<#
.SYNOPSIS
    Pre-flight upgrade scanner and helper for migrating a Merchello v1.x project to v2.x (Umbraco 17 LTS).

.DESCRIPTION
    Scans a host Umbraco/Merchello project BEFORE running 'dotnet build' to catch compile-time and source-file
    breaking changes that a runtime backoffice wizard cannot see:
      1. .csproj / Directory.Packages.props (Umbraco >= 17.4.0, Merchello 1.x packages, removed transitive packages)
      2. C# API & interface signature breaks (custom providers, order grouping strategies, mocks, AddMerchello)
      3. Custom ~/Views/Checkout/* Razor overrides & custom checkout JS adapters (Alpine.js -> Light-DOM Lit)
      4. Custom ~/Views/Emails/* Razor overrides (isolated DefaultHttpContext)
      5. appsettings*.json merchant keys, DownloadTokenSecret, and production flags

    Once your project compiles and boots, Merchello's built-in Backoffice Upgrade Assistant automatically detects
    your v1 database migrations and walks you through 1-click fixes for user group permissions, settings import,
    secret encryption, SFTP fingerprints, WorldPay secrets, and legacy unpaid invoices.

.PARAMETER Path
    Root directory of your Umbraco/Merchello project or solution. Defaults to the current directory.

.PARAMETER TargetVersion
    Target Merchello 2.x NuGet version when using -ApplyFixes. Defaults to '2.*' (latest 2.x release).

.PARAMETER ApplyFixes
    Opt-in switch to apply safe, mechanical local source fixes (bumping Merchello 1.x package references to
    TargetVersion and adding missing --color-*-rgb CSS custom properties in overridden Views/Checkout/_Layout.cshtml).

.PARAMETER Json
    Output the full scan report as machine-readable JSON instead of formatted console output.

.EXAMPLE
    .\scripts\upgrade-v1-to-v2.ps1 -Path C:\Projects\MyStore

.EXAMPLE
    .\scripts\upgrade-v1-to-v2.ps1 -Path C:\Projects\MyStore -ApplyFixes -TargetVersion 2.*
#>
[CmdletBinding()]
param(
    [string]$Path = ".",
    [string]$TargetVersion = "2.*",
    [switch]$ApplyFixes,
    [switch]$Json
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$resolvedRoot = (Get-Item -LiteralPath (Resolve-Path -Path $Path).Path).FullName
$findings = New-Object System.Collections.Generic.List[object]
$appliedFixes = New-Object System.Collections.Generic.List[string]

function Add-Finding {
    param(
        [ValidateSet("Blocker", "Warning", "Info", "Pass")]
        [string]$Severity,
        [string]$Category,
        [string]$Code,
        [string]$Message,
        [string]$FilePath = "",
        [int]$Line = 0,
        [string]$Guidance = ""
    )

    $relPath = ""
    if (-not [string]::IsNullOrWhiteSpace($FilePath)) {
        if ($FilePath.StartsWith($resolvedRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
            $relPath = $FilePath.Substring($resolvedRoot.Length).TrimStart('\', '/').Replace('\', '/')
        } else {
            $relPath = $FilePath.Replace('\', '/')
        }
    }

    $findings.Add([PSCustomObject]@{
        Severity = $Severity
        Category = $Category
        Code     = $Code
        File     = $relPath
        Line     = $Line
        Message  = $Message
        Guidance = $Guidance
    })
}

function Get-SourceFiles {
    param(
        [string]$Root,
        [string[]]$IncludePatterns
    )

    $excludedPattern = '(\\|/)(bin|obj|node_modules|\.git|\.vs|wwwroot(\\|/)umbraco|wwwroot(\\|/)App_Plugins(\\|/)Merchello)(\\|/|$)'
    $results = New-Object System.Collections.Generic.List[System.IO.FileInfo]

    foreach ($pattern in $IncludePatterns) {
        $matched = @(Get-ChildItem -Path $Root -Recurse -File -Filter $pattern -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -notmatch $excludedPattern })
        foreach ($item in $matched) {
            $results.Add($item)
        }
    }

    return $results
}

function Convert-HexToRgbTriplet {
    param([string]$Hex)

    $clean = $Hex.Trim().TrimStart('#')
    if ($clean.Length -eq 3) {
        $clean = "$($clean[0])$($clean[0])$($clean[1])$($clean[1])$($clean[2])$($clean[2])"
    }

    if ($clean.Length -ne 6 -or $clean -notmatch '^[0-9a-fA-F]{6}$') {
        return $null
    }

    $r = [Convert]::ToInt32($clean.Substring(0, 2), 16)
    $g = [Convert]::ToInt32($clean.Substring(2, 2), 16)
    $b = [Convert]::ToInt32($clean.Substring(4, 2), 16)
    return "$r $g $b"
}

# ============================================================================
# 1. Project & Package Reference Scan (.csproj / Directory.Packages.props)
# ============================================================================
$projectFiles = @(Get-SourceFiles -Root $resolvedRoot -IncludePatterns @("*.csproj", "Directory.Packages.props"))
$allReferencedPackages = New-Object System.Collections.Generic.HashSet[string]([System.StringComparer]::OrdinalIgnoreCase)
$umbracoMajorDetected = 0
$merchelloV1Found = $false

foreach ($proj in $projectFiles) {
    $rawContent = Get-Content -Path $proj.FullName -Raw -ErrorAction SilentlyContinue
    if ([string]::IsNullOrWhiteSpace($rawContent)) { continue }

    $pkgMatches = [regex]::Matches($rawContent, '<(?:PackageReference|PackageVersion)\s+[^>]*Include="([^"]+)"[^>]*Version="([^"]+)"')
    $updatedContent = $rawContent
    $projChanged = $false

    foreach ($m in $pkgMatches) {
        $pkgName = $m.Groups[1].Value
        $pkgVersion = $m.Groups[2].Value
        [void]$allReferencedPackages.Add($pkgName)

        if ($pkgName -match '^Umbraco\.Cms(\.Web\.Website|\.Core)?$') {
            if ($pkgVersion -match '^(\d+)\.(\d+)') {
                $major = [int]$Matches[1]
                $minor = [int]$Matches[2]
                if ($major -gt $umbracoMajorDetected) { $umbracoMajorDetected = $major }

                if ($major -lt 17 -or ($major -eq 17 -and $minor -lt 4)) {
                    Add-Finding -Severity Blocker -Category "Packages" -Code "UMBRACO_MIN_VERSION" `
                        -FilePath $proj.FullName `
                        -Message "$pkgName is $pkgVersion, but Merchello 2.x requires Umbraco CMS >= 17.4.0 (17.8.2+ recommended)." `
                        -Guidance "Upgrade Umbraco.Cms to at least 17.4.0 before upgrading Merchello to 2.x."
                } elseif ($major -eq 18) {
                    Add-Finding -Severity Info -Category "Packages" -Code "UMBRACO_18_USE_V3" `
                        -FilePath $proj.FullName `
                        -Message "$pkgName is $pkgVersion (Umbraco 18). Use Merchello 3.x instead of 2.x for Umbraco 18." `
                        -Guidance "Install Umbraco.Community.Merchello 3.x matching Umbraco 18."
                } elseif ($major -ge 19) {
                    Add-Finding -Severity Info -Category "Packages" -Code "UMBRACO_19_USE_V4" `
                        -FilePath $proj.FullName `
                        -Message "$pkgName is $pkgVersion (Umbraco $major). Use Merchello 4.x instead of 2.x for Umbraco 19." `
                        -Guidance "Install Umbraco.Community.Merchello 4.x matching Umbraco 19."
                } else {
                    Add-Finding -Severity Pass -Category "Packages" -Code "UMBRACO_VERSION_OK" `
                        -FilePath $proj.FullName `
                        -Message "$pkgName $pkgVersion meets Merchello 2.x requirements (>= 17.4.0)."
                }
            }
        }

        if ($pkgName -match '^Umbraco\.Community\.Merchello(\.|$)' -and $pkgVersion -match '^1\.') {
            $merchelloV1Found = $true
            if ($ApplyFixes -and $umbracoMajorDetected -lt 18) {
                $oldTag = $m.Value
                $newTag = $oldTag -replace ('Version="' + [regex]::Escape($pkgVersion) + '"'), ('Version="' + $TargetVersion + '"')
                $updatedContent = $updatedContent.Replace($oldTag, $newTag)
                $projChanged = $true
                $appliedFixes.Add("Updated $pkgName from $pkgVersion to $TargetVersion in $($proj.Name)")
            } else {
                Add-Finding -Severity Info -Category "Packages" -Code "MERCHELLO_V1_PACKAGE" `
                    -FilePath $proj.FullName `
                    -Message "$pkgName is currently on v$pkgVersion." `
                    -Guidance "Run: dotnet add package $pkgName --version $TargetVersion (or re-run this script with -ApplyFixes)."
            }
        }
    }

    if ($projChanged) {
        Set-Content -Path $proj.FullName -Value $updatedContent -NoNewline -Encoding UTF8
    }
}

# Check for usage of removed transitive packages
$csFiles = @(Get-SourceFiles -Root $resolvedRoot -IncludePatterns @("*.cs"))
$removedTransitivePackages = @(
    @{ Package = "Microsoft.AspNetCore.Authentication.Facebook"; Pattern = '\bAddFacebook\s*\(|Microsoft\.AspNetCore\.Authentication\.Facebook' },
    @{ Package = "Microsoft.AspNetCore.Authentication.Google"; Pattern = '\bAddGoogle\s*\(|Microsoft\.AspNetCore\.Authentication\.Google' },
    @{ Package = "Microsoft.AspNetCore.Authentication.MicrosoftAccount"; Pattern = '\bAddMicrosoftAccount\s*\(|Microsoft\.AspNetCore\.Authentication\.MicrosoftAccount' },
    @{ Package = "Microsoft.AspNetCore.Components.Web"; Pattern = 'Microsoft\.AspNetCore\.Components\.Web' },
    @{ Package = "Microsoft.AspNetCore.Diagnostics.EntityFrameworkCore"; Pattern = 'AddDatabaseDeveloperPageExceptionFilter|Microsoft\.AspNetCore\.Diagnostics\.EntityFrameworkCore' },
    @{ Package = "Microsoft.Extensions.Caching.Hybrid"; Pattern = '\bHybridCache\b|AddHybridCache|Microsoft\.Extensions\.Caching\.Hybrid' },
    @{ Package = "Microsoft.Extensions.Caching.StackExchangeRedis"; Pattern = 'AddStackExchangeRedisCache|Microsoft\.Extensions\.Caching\.StackExchangeRedis' },
    @{ Package = "Microsoft.Extensions.Localization"; Pattern = 'Microsoft\.Extensions\.Localization' },
    @{ Package = "Microsoft.Extensions.Http"; Pattern = '\bAddHttpClient\s*[<(]' }
)

foreach ($entry in $removedTransitivePackages) {
    if ($allReferencedPackages.Contains($entry.Package)) { continue }

    foreach ($cs in $csFiles) {
        $text = Get-Content -Path $cs.FullName -Raw -ErrorAction SilentlyContinue
        if ([string]::IsNullOrWhiteSpace($text)) { continue }
        if ($text -match $entry.Pattern) {
            Add-Finding -Severity Warning -Category "Packages" -Code "REMOVED_TRANSITIVE_PACKAGE" `
                -FilePath $cs.FullName `
                -Message "Code references APIs from '$($entry.Package)', which Merchello.Core v2 no longer pulls in transitively." `
                -Guidance "Add a direct reference: dotnet add package $($entry.Package)"
            break
        }
    }
}

# ============================================================================
# 2. C# Public API & Breaking Change Scan (*.cs)
# ============================================================================
$csChecks = @(
    @{
        Code     = "CS_DOWNLOAD_EXPIRY_NULLABLE"
        Severity = "Warning"
        Pattern  = '\.GetDownloadLinkExpiryDays\s*\('
        Message  = "GetDownloadLinkExpiryDays() now returns 'int?' instead of 'int' in v2."
        Guidance = "Handle nullable int? (e.g., productRoot.GetDownloadLinkExpiryDays() ?? defaultDays)."
    },
    @{
        Code     = "CS_WORLDPAY_VALUE_AMOUNT"
        Severity = "Warning"
        Pattern  = '\bWorldPayValue\b'
        Message  = "WorldPayValue.Amount changed from 'int' to 'long' in v2."
        Guidance = "Update any casts or variable types expecting int from WorldPayValue.Amount to long."
    },
    @{
        Code     = "CS_QUOTED_SHIPPING_COST"
        Severity = "Warning"
        Pattern  = '\bQuotedShippingCost\b'
        Message  = "QuotedShippingCost positional record added optional properties (SelectionKey, BasketFingerprint, RatesIncludeTax)."
        Guidance = "Update any 2-element positional deconstructions of QuotedShippingCost."
    },
    @{
        Code     = "CS_PRESENCE_TRACKING"
        Severity = "Warning"
        Pattern  = '\bIPresenceTrackingService\b'
        Message  = "IPresenceTrackingService signatures changed in v2 (RegisterConnection, bool Join/Leave, StalePresenceEntry)."
        Guidance = "Update custom implementations or unit test mocks of IPresenceTrackingService."
    },
    @{
        Code     = "CS_SECTION_ACCESS_CONTENT"
        Severity = "Warning"
        Pattern  = 'SectionAccessContent'
        Message  = "v2 backoffice controllers require MerchelloAuthorizationPolicies.SectionAccessMerchello instead of SectionAccessContent."
        Guidance = "Replace AuthorizationPolicies.SectionAccessContent with MerchelloAuthorizationPolicies.SectionAccessMerchello (+ granular policy) on custom Merchello controllers."
    },
    @{
        Code     = "CS_MODIFIED_INTERFACE"
        Severity = "Info"
        Pattern  = '(class|Mock<)\s*[^\r\n]*\b(IShippingCostResolver|IShippingOptionEligibilityService|ICheckoutDtoMapper|IStatementService|IAbandonedCheckoutService|ISegmentCriteriaEvaluator|IDigitalProductService|IDiscountEngine|IDiscountService|IInventoryService|IProductSyncService|IProductFilterService|IMerchelloStoreSettingsService|IUpsellEngine)\b'
        Message  = "Detected custom implementation or mock of a Merchello interface that added new methods or optional parameters in v2."
        Guidance = "Verify your implementation/mock compiles against v2 interface signatures (see Upgrading Guide §6)."
    }
)

$addMerchelloCount = 0

foreach ($cs in $csFiles) {
    $lines = @(Get-Content -Path $cs.FullName -ErrorAction SilentlyContinue)
    if ($lines.Count -eq 0) { continue }

    $fullText = $lines -join "`n"

    # Check custom IOrderGroupingStrategy manually publishing OrderGrouping notifications
    if ($fullText -match ':\s*[^{]*\bIOrderGroupingStrategy\b' -and
        $fullText -match 'OrderGrouping(Modifying)?Notification') {
        Add-Finding -Severity Blocker -Category "CSharpApi" -Code "CS_DUPLICATE_GROUPING_NOTIFICATION" `
            -FilePath $cs.FullName `
            -Message "Custom IOrderGroupingStrategy manually publishes OrderGroupingModifyingNotification/OrderGroupingNotification." `
            -Guidance "v2 publishes order grouping notifications centrally in ShippingService and CheckoutService. Remove duplicate publishing inside your strategy."
    }

    for ($i = 0; $i -lt $lines.Count; $i++) {
        $line = $lines[$i]
        if ($line -match '\.AddMerchello\s*\(') {
            $addMerchelloCount++
        }

        foreach ($check in $csChecks) {
            if ($line -match $check.Pattern) {
                Add-Finding -Severity $check.Severity -Category "CSharpApi" -Code $check.Code `
                    -FilePath $cs.FullName -Line ($i + 1) `
                    -Message $check.Message -Guidance $check.Guidance
            }
        }
    }
}

if ($addMerchelloCount -gt 1) {
    Add-Finding -Severity Warning -Category "CSharpApi" -Code "CS_DUPLICATE_ADD_MERCHELLO" `
        -Message "Found $addMerchelloCount calls to .AddMerchello(). In v2, duplicate calls are ignored as a no-op." `
        -Guidance "Consolidate into a single builder.AddMerchello(pluginAssemblies) call passing all external plugin assemblies."
}

# ============================================================================
# 3. Custom Checkout Views & Scripts Scan (Views/Checkout/*, wwwroot/**/*.js)
# ============================================================================
$checkoutViewFiles = @(Get-SourceFiles -Root $resolvedRoot -IncludePatterns @("*.cshtml") |
    Where-Object { $_.FullName -match '(\\|/)Views(\\|/)Checkout(\\|/)' })

if ($checkoutViewFiles.Count -eq 0) {
    Add-Finding -Severity Pass -Category "CheckoutViews" -Code "CHECKOUT_DEFAULT_VIEWS" `
        -Message "No custom Views/Checkout overrides detected. Built-in checkout will upgrade to Light-DOM Lit automatically."
} else {
    foreach ($view in $checkoutViewFiles) {
        $name = $view.Name
        if ($name -in @("_AddressForm.cshtml", "_ExpressCheckout.cshtml")) {
            Add-Finding -Severity Blocker -Category "CheckoutViews" -Code "CHECKOUT_DELETED_PARTIAL" `
                -FilePath $view.FullName `
                -Message "$name was removed in v2 (address and express checkout render inside <merchello-checkout>)." `
                -Guidance "Delete this obsolete partial override."
            continue
        }

        $content = Get-Content -Path $view.FullName -Raw -ErrorAction SilentlyContinue
        if ([string]::IsNullOrWhiteSpace($content)) { continue }

        if ($name -ieq "_Layout.cshtml" -and
            $content -match '--color-primary\s*:' -and
            $content -notmatch '--color-primary-rgb\s*:') {
            if ($ApplyFixes) {
                $patched = $content
                $injections = New-Object System.Collections.Generic.List[string]
                foreach ($token in @("primary", "accent", "error")) {
                    $hexMatch = [regex]::Match($content, "--color-$token\s*:\s*(#[0-9a-fA-F]{3,6})\s*;")
                    if ($hexMatch.Success) {
                        $rgb = Convert-HexToRgbTriplet -Hex $hexMatch.Groups[1].Value
                        if ($null -ne $rgb) {
                            $injections.Add("            --color-$token-rgb: $rgb;")
                        }
                    }
                }
                if ($injections.Count -gt 0) {
                    $rgbBlock = "`n" + ($injections -join "`n")
                    $patched = [regex]::Replace($patched, '(--color-primary\s*:\s*[^;]+;)', "`$1$rgbBlock", 1)
                    Set-Content -Path $view.FullName -Value $patched -NoNewline -Encoding UTF8
                    $appliedFixes.Add("Added --color-*-rgb CSS custom properties to $($view.Name)")
                } else {
                    Add-Finding -Severity Blocker -Category "CheckoutViews" -Code "CHECKOUT_MISSING_RGB_VARS" `
                        -FilePath $view.FullName `
                        -Message "Custom _Layout.cshtml defines --color-primary without space-separated --color-primary-rgb / --color-accent-rgb / --color-error-rgb." `
                        -Guidance "Define --color-primary-rgb, --color-accent-rgb, and --color-error-rgb (e.g. '15 23 42') inside :root."
                }
            } else {
                Add-Finding -Severity Blocker -Category "CheckoutViews" -Code "CHECKOUT_MISSING_RGB_VARS" `
                    -FilePath $view.FullName `
                    -Message "Custom _Layout.cshtml defines --color-primary without space-separated --color-primary-rgb / --color-accent-rgb / --color-error-rgb." `
                    -Guidance "Define --color-primary-rgb, --color-accent-rgb, and --color-error-rgb inside :root (or re-run with -ApplyFixes for hex values)."
            }
        }

        $viewLines = @($content -split "`r?`n")
        for ($i = 0; $i -lt $viewLines.Count; $i++) {
            $vl = $viewLines[$i]
            if ($vl -match '\b(x-data|x-show|x-model|x-for|x-text|alpinejs)\b') {
                Add-Finding -Severity Blocker -Category "CheckoutViews" -Code "CHECKOUT_ALPINE_DIRECTIVE" `
                    -FilePath $view.FullName -Line ($i + 1) `
                    -Message "Alpine.js syntax detected in custom checkout view." `
                    -Guidance "Migrate to <merchello-checkout data-script-id=`"checkout-initial-data`"> and Razor data-checkout-slot extension points."
                break
            }
            if ($vl -match '/js/checkout/(index|payment|single-page-analytics)\.js|adapters/adapter-interface\.js') {
                Add-Finding -Severity Blocker -Category "CheckoutViews" -Code "CHECKOUT_REMOVED_SCRIPT" `
                    -FilePath $view.FullName -Line ($i + 1) `
                    -Message "References removed v1 checkout script." `
                    -Guidance "Load /App_Plugins/Merchello/js/checkout/checkout-app.js instead."
                break
            }
        }
    }
}

$jsFiles = @(Get-SourceFiles -Root $resolvedRoot -IncludePatterns @("*.js") |
    Where-Object { $_.FullName -match '(\\|/)wwwroot(\\|/)' })

foreach ($js in $jsFiles) {
    if ($js.Length -gt 524288) { continue }
    $jsLines = @(Get-Content -Path $js.FullName -ErrorAction SilentlyContinue)
    if ($jsLines.Count -eq 0) { continue }
    for ($i = 0; $i -lt $jsLines.Count; $i++) {
        $jl = $jsLines[$i]
        if ($jl -match 'adapter-interface\.js|Alpine\.store\s*\(\s*[''"]checkout[''"]\s*\)|MerchelloSinglePageAnalytics|MerchelloPayment\.(getPaymentMethods|groupMethodsByProvider|initiatePayment|clearAllPaymentContainers|handleRedirectFlow|handleAdapterFlow|handleDirectFormFlow)') {
            Add-Finding -Severity Blocker -Category "CheckoutJS" -Code "CHECKOUT_LEGACY_JS_API" `
                -FilePath $js.FullName -Line ($i + 1) `
                -Message "Custom script references removed v1 checkout JS global/module." `
                -Guidance "Register custom adapters on window.MerchelloPaymentAdapters and subscribe via window.MerchelloCheckout.on(...)."
            break
        }
    }
}

# ============================================================================
# 4. Custom Email Views Scan (Views/Emails/*)
# ============================================================================
$emailViewFiles = @(Get-SourceFiles -Root $resolvedRoot -IncludePatterns @("*.cshtml") |
    Where-Object { $_.FullName -match '(\\|/)Views(\\|/)Emails(\\|/)' })

foreach ($ev in $emailViewFiles) {
    $evLines = @(Get-Content -Path $ev.FullName -ErrorAction SilentlyContinue)
    if ($evLines.Count -eq 0) { continue }
    for ($i = 0; $i -lt $evLines.Count; $i++) {
        if ($evLines[$i] -match '\b(Context|HttpContext)\.Request\b|\bTempData\b') {
            Add-Finding -Severity Warning -Category "EmailViews" -Code "EMAIL_ISOLATED_CONTEXT" `
                -FilePath $ev.FullName -Line ($i + 1) `
                -Message "Custom email template references active request state (Context.Request / TempData)." `
                -Guidance "v2 renders emails in an isolated DefaultHttpContext. Use Store.WebsiteUrl from the email view model instead."
            break
        }
    }
}

# ============================================================================
# 5. appsettings*.json Scan
# ============================================================================
$appSettingsFiles = @(Get-SourceFiles -Root $resolvedRoot -IncludePatterns @("appsettings*.json"))
$merchantKeys = @(
    "StoreCurrencyCode", "DefaultShippingCountry", "DisplayPricesIncTax",
    "ShowStockLevels", "LowStockThreshold", "InvoiceNumberPrefix", "Store"
)

foreach ($cfg in $appSettingsFiles) {
    $raw = Get-Content -Path $cfg.FullName -Raw -ErrorAction SilentlyContinue
    if ([string]::IsNullOrWhiteSpace($raw)) { continue }

    try {
        $parsed = $raw | ConvertFrom-Json -ErrorAction Stop
    } catch {
        continue
    }

    if ($null -eq $parsed -or $null -eq $parsed.PSObject.Properties["Merchello"]) { continue }
    $merch = $parsed.Merchello

    $foundMerchant = New-Object System.Collections.Generic.List[string]
    foreach ($mk in $merchantKeys) {
        if ($null -ne $merch.PSObject.Properties[$mk]) {
            $foundMerchant.Add("Merchello:$mk")
        }
    }

    if ($foundMerchant.Count -gt 0) {
        Add-Finding -Severity Info -Category "Config" -Code "APPSETTINGS_MERCHANT_KEYS" `
            -FilePath $cfg.FullName `
            -Message "Found v1 merchant settings in $($cfg.Name): $($foundMerchant -join ', ')." `
            -Guidance "After booting v2, open the Backoffice Upgrade Assistant (Step 2) to import these into Merchello > Settings with 1 click, then remove them from appsettings.json."
    }

    if ($null -ne $merch.PSObject.Properties["DownloadTokenSecret"]) {
        $secretVal = [string]$merch.DownloadTokenSecret
        if (-not [string]::IsNullOrWhiteSpace($secretVal) -and $secretVal.Length -lt 32) {
            Add-Finding -Severity Blocker -Category "Config" -Code "DOWNLOAD_SECRET_TOO_SHORT" `
                -FilePath $cfg.FullName `
                -Message "Merchello:DownloadTokenSecret is shorter than 32 characters ($($secretVal.Length) chars). v2 fails closed." `
                -Guidance "Replace with a >= 32 character random secret via environment variables, Key Vault, or dotnet user-secrets."
        }
    }

    if ($cfg.Name -notmatch 'Development' -and
        $null -ne $merch.PSObject.Properties["InstallSeedData"] -and
        $merch.InstallSeedData -eq $true) {
        Add-Finding -Severity Warning -Category "Config" -Code "SEED_DATA_NON_DEV" `
            -FilePath $cfg.FullName `
            -Message "Merchello:InstallSeedData is true in $($cfg.Name)." `
            -Guidance "Set InstallSeedData to false for staging and production environments."
    }
}

# ============================================================================
# Output Summary
# ============================================================================
$blockers = @($findings | Where-Object { $_.Severity -eq "Blocker" })
$warnings = @($findings | Where-Object { $_.Severity -eq "Warning" })
$infos    = @($findings | Where-Object { $_.Severity -eq "Info" })
$passes   = @($findings | Where-Object { $_.Severity -eq "Pass" })

if ($Json) {
    [PSCustomObject]@{
        ScannedPath  = $resolvedRoot
        TargetVersion = $TargetVersion
        Summary      = [PSCustomObject]@{
            Blockers = $blockers.Count
            Warnings = $warnings.Count
            Info     = $infos.Count
            Passed   = $passes.Count
        }
        AppliedFixes = $appliedFixes
        Findings     = $findings
    } | ConvertTo-Json -Depth 6
    exit $(if ($blockers.Count -gt 0) { 2 } else { 0 })
}

Write-Host ""
Write-Host "==================================================================" -ForegroundColor Cyan
Write-Host "  Merchello v1 -> v2 Pre-Flight Upgrade Scanner" -ForegroundColor Cyan
Write-Host "==================================================================" -ForegroundColor Cyan
Write-Host "Target directory : $resolvedRoot"
Write-Host "Blockers         : $($blockers.Count)" -ForegroundColor $(if ($blockers.Count -gt 0) { "Red" } else { "Green" })
Write-Host "Warnings         : $($warnings.Count)" -ForegroundColor $(if ($warnings.Count -gt 0) { "Yellow" } else { "Green" })
Write-Host "Info / Checks    : $($infos.Count) info, $($passes.Count) passed" -ForegroundColor Gray
Write-Host ""

if ($appliedFixes.Count -gt 0) {
    Write-Host "Applied Safe Fixes:" -ForegroundColor Green
    foreach ($fix in $appliedFixes) {
        Write-Host "  [FIXED] $fix" -ForegroundColor Green
    }
    Write-Host ""
}

foreach ($f in ($findings | Sort-Object { switch ($_.Severity) { "Blocker" { 0 } "Warning" { 1 } "Info" { 2 } default { 3 } } })) {
    $color = switch ($f.Severity) {
        "Blocker" { "Red" }
        "Warning" { "Yellow" }
        "Pass"    { "Green" }
        default   { "Cyan" }
    }
    $loc = if (-not [string]::IsNullOrWhiteSpace($f.File)) {
        if ($f.Line -gt 0) { " ($($f.File):$($f.Line))" } else { " ($($f.File))" }
    } else { "" }

    Write-Host "[$($f.Severity.ToUpperInvariant())] [$($f.Category)] $($f.Message)$loc" -ForegroundColor $color
    if (-not [string]::IsNullOrWhiteSpace($f.Guidance)) {
        Write-Host "    -> $($f.Guidance)" -ForegroundColor DarkGray
    }
}

Write-Host ""
Write-Host "Next step: Back up your database, run 'dotnet build' + 'dotnet run', and open the" -ForegroundColor White
Write-Host "Merchello section in Umbraco Backoffice. The interactive Upgrade Assistant will" -ForegroundColor White
Write-Host "automatically detect your v1 database and walk you through remaining 1-click fixes." -ForegroundColor White
Write-Host ""

if ($blockers.Count -gt 0) {
    exit 2
}
exit 0
