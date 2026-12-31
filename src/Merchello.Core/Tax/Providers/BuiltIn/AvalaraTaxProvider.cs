using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Avalara.AvaTax.RestClient;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Tax.Providers.BuiltIn;

/// <summary>
/// Tax provider that uses the Avalara AvaTax REST v2 API for real-time tax calculation
/// and optional transaction lifecycle management (commit, void, refund).
/// </summary>
public class AvalaraTaxProvider(
    ILogger<AvalaraTaxProvider>? logger = null,
    IHttpClientFactory? httpClientFactory = null) : TaxProviderBase, ITaxTransactionLifecycleProvider, IDisposable
{
    private const string HttpClientName = "Avalara";
    private const string DefaultTaxCode = "P0000000";
    private const string DefaultShippingTaxCode = "FR020100";
    private const string NonTaxableTaxCode = "NT";
    private const string TransactionResponseIncludes = "Lines,Details";
    private const string AuthoritativeAdjustmentDescription = "Merchello authoritative tax calculation or adjustment";

    // Official Avalara AvaTax REST v2 field length limits
    private const int MaxCodeLength = 50;
    private const int MaxCustomerCodeLength = 50;
    private const int MaxItemCodeLength = 50;
    private const int MaxEmailLength = 50;
    private const int MaxDescriptionLength = 2048;
    private const int MaxReferenceCodeLength = 1024;
    private const int MaxTaxIdLength = 25;

    private static readonly string AppVersion =
        typeof(AvalaraTaxProvider).Assembly.GetName().Version?.ToString(3) ?? "2.0.0";

    private static readonly HashSet<string> NorthAmericaExemptionCountries = new(StringComparer.OrdinalIgnoreCase)
    {
        "US",
        "CA"
    };

    private static readonly HashSet<string> InternationalVatPrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "AT", "BE", "BG", "CY", "CZ", "DE", "DK", "EE", "EL", "ES",
        "EU", "FI", "FR", "GB", "GR", "HR", "HU", "IE", "IT", "LT",
        "LU", "LV", "MT", "NL", "NO", "PL", "PT", "RO", "SE", "SI",
        "SK", "XI", "CH", "AU", "NZ", "SG", "JP", "ZA", "IN"
    };

    private readonly ILogger<AvalaraTaxProvider>? _logger = logger;
    private readonly IHttpClientFactory? _httpClientFactory = httpClientFactory;
    private readonly Lock _httpClientLock = new();

    private HttpClient? _fallbackHttpClient;
    private volatile AvalaraConfig? _config;
    private volatile string? _configurationError;
    private int _disposed;

    public override TaxProviderMetadata Metadata => new(
        Alias: "avalara",
        DisplayName: "Avalara AvaTax",
        Icon: "icon-cloud",
        Description: "Automatic real-time sales tax and VAT calculation via the Avalara AvaTax REST v2 API",
        SupportsRealTimeCalculation: true,
        RequiresApiCredentials: true,
        SetupInstructions: """
            ## Avalara AvaTax Setup Instructions

            1. Obtain your numeric **Account ID** and **License Key** from the Avalara Admin Console (`Settings → License and API Keys`).
            2. Enter your **Company Code** (for example `DEFAULT`) and select **Sandbox** for testing or **Production** for live calculations.
            3. Optionally map Merchello **Tax Groups** to Avalara tax codes (`taxcode.avatax.avalara.com`) and configure your **Shipping Tax Code** (default `FR020100`).
            4. Enable **Auto-Commit & Lifecycle Sync** if you use Avalara Managed Returns and want Merchello to commit paid invoices, void cancellations, and record refunds automatically.
            5. Click **Test Provider** to verify your credentials and confirm the configured company code is active.
            """,
        IconSvg: ProviderBrandLogoCatalog.Avalara
    )
    {
        SupportsMixedTaxInclusion = true
    };

    public override ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(
        CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>(
        [
            new ProviderConfigurationField
            {
                Key = "accountId",
                Label = "Account ID",
                Description = "Your Avalara Account ID (found in your Avalara Admin Console)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = true,
                Placeholder = "2000000000"
            },
            new ProviderConfigurationField
            {
                Key = "licenseKey",
                Label = "License Key",
                Description = "Your Avalara License Key (API key for authentication)",
                FieldType = ConfigurationFieldType.Password,
                IsRequired = true,
                IsSensitive = true
            },
            new ProviderConfigurationField
            {
                Key = "companyCode",
                Label = "Company Code",
                Description = "The company code configured in your Avalara account (e.g., DEFAULT)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = true,
                DefaultValue = "DEFAULT",
                Placeholder = "DEFAULT"
            },
            new ProviderConfigurationField
            {
                Key = "environment",
                Label = "Environment",
                Description = "Use Sandbox for testing, Production for live transactions",
                FieldType = ConfigurationFieldType.Select,
                IsRequired = true,
                DefaultValue = "sandbox",
                Options =
                [
                    new SelectOption { Value = "sandbox", Label = "Sandbox (Testing)" },
                    new SelectOption { Value = "production", Label = "Production (Live)" }
                ]
            },
            new ProviderConfigurationField
            {
                Key = "enableLogging",
                Label = "Enable API Logging",
                Description = "Log API diagnostics at Debug level (not recommended for production)",
                FieldType = ConfigurationFieldType.Checkbox,
                IsRequired = false,
                DefaultValue = "false"
            },
            new ProviderConfigurationField
            {
                Key = "taxGroupMappings",
                Label = "Tax Group Mappings",
                Description = "Map your tax groups to Avalara tax codes. Find codes at taxcode.avatax.avalara.com",
                FieldType = ConfigurationFieldType.TaxGroupMapping,
                IsRequired = false
            },
            new ProviderConfigurationField
            {
                Key = "shippingTaxCode",
                Label = "Shipping Tax Code",
                Description = "Avalara tax code for shipping/freight (default: FR020100)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                DefaultValue = DefaultShippingTaxCode,
                Placeholder = DefaultShippingTaxCode
            },
            new ProviderConfigurationField
            {
                Key = "commitTransactions",
                Label = "Auto-Commit & Lifecycle Sync",
                Description = "Automatically commit SalesInvoice transactions when paid, void cancelled invoices, and record ReturnInvoices on refunds (recommended for Avalara Managed Returns)",
                FieldType = ConfigurationFieldType.Checkbox,
                IsRequired = false,
                DefaultValue = "false"
            }
        ]);
    }

    public override async ValueTask ConfigureAsync(
        TaxProviderConfiguration? configuration,
        CancellationToken cancellationToken = default)
    {
        await base.ConfigureAsync(configuration, cancellationToken);

        if (configuration == null)
        {
            _configurationError = null;
            _config = null;
            return;
        }

        var accountIdRaw = NullIfWhiteSpace(configuration.GetValue("accountId"));
        var licenseKey = NullIfWhiteSpace(configuration.GetValue("licenseKey"));
        var companyCode = NullIfWhiteSpace(configuration.GetValue("companyCode"));
        var environment = NullIfWhiteSpace(configuration.GetValue("environment")) ?? "sandbox";
        var enableLogging = bool.TryParse(configuration.GetValue("enableLogging"), out var parsedLogging) && parsedLogging;
        var commitTransactions = bool.TryParse(configuration.GetValue("commitTransactions"), out var parsedCommit) && parsedCommit;
        var shippingTaxCode = NullIfWhiteSpace(configuration.GetValue("shippingTaxCode")) ?? DefaultShippingTaxCode;
        var taxGroupMappings = ParseTaxGroupMappings(configuration.GetValue("taxGroupMappings"));

        if (string.IsNullOrWhiteSpace(accountIdRaw) ||
            string.IsNullOrWhiteSpace(licenseKey) ||
            string.IsNullOrWhiteSpace(companyCode))
        {
            _configurationError = "Avalara credentials are incomplete. Account ID, License Key, and Company Code are required.";
            _config = null;
            _logger?.LogWarning("Avalara tax provider configuration is incomplete and will remain inactive until valid credentials are saved.");
            return;
        }

        if (!int.TryParse(accountIdRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var accountId) ||
            accountId <= 0)
        {
            _configurationError = "Avalara accountId must be a positive numeric value when using AccountId/LicenseKey authentication.";
            _config = null;
            _logger?.LogWarning("Avalara tax provider configuration has an invalid accountId.");
            return;
        }

        var avaTaxEnvironment = environment.Equals("production", StringComparison.OrdinalIgnoreCase)
            ? AvaTaxEnvironment.Production
            : AvaTaxEnvironment.Sandbox;

        _configurationError = null;
        _config = new AvalaraConfig(
            AccountId: accountId,
            LicenseKey: licenseKey,
            CompanyCode: companyCode,
            Environment: avaTaxEnvironment,
            EnableLogging: enableLogging,
            CommitTransactions: commitTransactions,
            ShippingTaxCode: shippingTaxCode,
            TaxGroupMappings: taxGroupMappings);
    }

    public override async Task<TaxProviderValidationResult> ValidateConfigurationAsync(
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        if (config == null)
        {
            return TaxProviderValidationResult.Invalid(
                _configurationError ?? "Provider not configured. Please enter your Avalara credentials.");
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var client = CreateAvaTaxClient(config);
            var pingResult = await client.PingAsync().WaitAsync(cancellationToken);

            if (pingResult.authenticated != true)
            {
                return TaxProviderValidationResult.Invalid(
                    "Authentication failed. Please check your Account ID and License Key.");
            }

            // Verify that the configured companyCode actually exists and is active in Avalara.
            var escapedCompanyCode = EscapeODataString(config.CompanyCode);
            var companies = await client.QueryCompaniesAsync(
                include: null,
                filter: $"companyCode eq '{escapedCompanyCode}'",
                top: 1,
                skip: null,
                orderBy: null).WaitAsync(cancellationToken);

            var company = companies?.value?.FirstOrDefault(c =>
                string.Equals(c.companyCode, config.CompanyCode, StringComparison.OrdinalIgnoreCase));

            if (company == null)
            {
                return TaxProviderValidationResult.Invalid(
                    $"Authenticated with Avalara, but company code '{config.CompanyCode}' was not found. Please check your Company Code in the Avalara Admin Console.");
            }

            if (company.isActive == false)
            {
                return TaxProviderValidationResult.Invalid(
                    $"Avalara company '{config.CompanyCode}' ({company.name ?? "unnamed"}) is inactive. Activate the company in Avalara before enabling live tax calculation.");
            }

            var details = new Dictionary<string, string>
            {
                ["version"] = pingResult.version ?? "Unknown",
                ["authenticated"] = "true",
                ["environment"] = config.Environment == AvaTaxEnvironment.Production ? "Production" : "Sandbox",
                ["companyCode"] = company.companyCode ?? config.CompanyCode,
                ["companyName"] = company.name ?? "Unknown",
                ["defaultCountry"] = company.defaultCountry ?? "Not set",
                ["commitTransactions"] = config.CommitTransactions ? "Enabled" : "Disabled"
            };

            if (company.isTest == true && config.Environment == AvaTaxEnvironment.Production)
            {
                details["warning"] = "Configured company is marked as a test company in Avalara Production.";
            }

            return TaxProviderValidationResult.Valid(details);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (AvaTaxError ex)
        {
            var errorMessage = ex.error?.error?.message ?? "Unknown Avalara error";
            return TaxProviderValidationResult.Invalid($"Avalara API error: {errorMessage}");
        }
        catch (Exception ex)
        {
            return TaxProviderValidationResult.Invalid($"Connection failed: {ex.Message}");
        }
    }

    public override async Task<TaxCalculationResult> CalculateOrderTaxAsync(
        TaxCalculationRequest request,
        CancellationToken cancellationToken = default)
    {
        // Tax-exempt without a certificate: no call. With an exemption number/VAT ID the sale is submitted for compliance audit,
        // and the estimate asks too: it must fail when the sale would, before the shopper is charged.
        if (request.IsTaxExempt && string.IsNullOrWhiteSpace(request.TaxExemptionNumber))
        {
            return TaxCalculationResult.ZeroTax(request.LineItems);
        }

        var config = _config;
        if (config == null)
        {
            return TaxCalculationResult.Failed(
                _configurationError ?? "Avalara provider not configured. Please configure your Avalara credentials.");
        }

        if (string.IsNullOrWhiteSpace(request.ShippingAddress?.CountryCode))
        {
            return TaxCalculationResult.Failed("Shipping address with country code is required for tax calculation.");
        }

        if (request.LineItems.Count == 0 && request.ShippingAmount <= 0m)
        {
            return TaxCalculationResult.ZeroTax([]);
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            var normalizedReferenceNumber = NullIfWhiteSpace(request.ReferenceNumber);
            var normalizedDestinationCountry = request.ShippingAddress.CountryCode.Trim().ToUpperInvariant();
            var normalizedCurrency = NormalizeCurrencyCode(request.CurrencyCode);

            var addresses = new AddressesModel
            {
                shipTo = MapAddress(request.ShippingAddress)
            };

            if (!string.IsNullOrWhiteSpace(request.OriginAddress?.CountryCode))
            {
                addresses.shipFrom = MapAddress(request.OriginAddress);
            }

            var transaction = new CreateTransactionModel
            {
                type = request.IsEstimate ? DocumentType.SalesOrder : DocumentType.SalesInvoice,
                companyCode = config.CompanyCode,
                customerCode = Truncate(
                    request.CustomerId?.ToString() ?? NullIfWhiteSpace(request.CustomerEmail) ?? "GUEST",
                    MaxCustomerCodeLength) ?? "GUEST",
                email = Truncate(NullIfWhiteSpace(request.CustomerEmail), MaxEmailLength),
                date = request.TransactionDate ?? DateTime.UtcNow,
                currencyCode = normalizedCurrency,
                referenceCode = Truncate(normalizedReferenceNumber, MaxReferenceCodeLength),
                addresses = addresses,
                lines = []
            };

            // Set deterministic transaction code (max 50 chars) for idempotent authoritative retries/adjustments.
            if (!string.IsNullOrWhiteSpace(normalizedReferenceNumber))
            {
                transaction.code = FormatDocumentCode(normalizedReferenceNumber);
            }

            ApplyTaxExemptionOrBusinessId(transaction, request.TaxExemptionNumber, request.IsTaxExempt, normalizedDestinationCountry);

            for (var i = 0; i < request.LineItems.Count; i++)
            {
                var item = request.LineItems[i];
                if (item.Quantity <= 0)
                {
                    continue;
                }

                var explicitTaxCode = NullIfWhiteSpace(item.TaxCode);
                var mappedTaxCode = ResolveMappedTaxCode(config, item.TaxGroupId) ?? explicitTaxCode ?? DefaultTaxCode;
                var taxCode = item.IsTaxable ? mappedTaxCode : NonTaxableTaxCode;

                transaction.lines.Add(new LineItemModel
                {
                    number = (i + 1).ToString(CultureInfo.InvariantCulture),
                    itemCode = Truncate(NullIfWhiteSpace(item.Sku), MaxItemCodeLength),
                    description = Truncate(NullIfWhiteSpace(item.Name), MaxDescriptionLength),
                    quantity = item.Quantity,
                    amount = item.Amount * item.Quantity,
                    taxCode = taxCode,
                    taxIncluded = item.PricesIncludeTax ?? request.PricesIncludeTax
                });
            }

            if (request.ShippingAmount > 0m)
            {
                transaction.lines.Add(new LineItemModel
                {
                    number = "SHIPPING",
                    itemCode = "SHIPPING",
                    description = "Shipping & Handling",
                    quantity = 1,
                    amount = request.ShippingAmount,
                    taxCode = config.ShippingTaxCode,
                    taxIncluded = request.ShippingPricesIncludeTax
                });
            }

            if (transaction.lines.Count == 0)
            {
                return TaxCalculationResult.ZeroTax(request.LineItems);
            }

            // For authoritative flows, prefer CreateOrAdjust with a deterministic code and explicit AdjustmentReason.Other
            // so both initial creation and subsequent invoice edits succeed cleanly under AvaTax REST v2 rules.
            var useCreateOrAdjust = !request.IsEstimate && !string.IsNullOrWhiteSpace(transaction.code);

            if (config.EnableLogging)
            {
                _logger?.LogDebug(
                    "Sending Avalara {DocumentType} transaction for {LineCount} line(s) in {CurrencyCode} to {CountryCode} (CreateOrAdjust={UseCreateOrAdjust}, HasShipFrom={HasShipFrom}).",
                    transaction.type,
                    transaction.lines.Count,
                    normalizedCurrency,
                    normalizedDestinationCountry,
                    useCreateOrAdjust,
                    addresses.shipFrom != null);
            }

            var client = CreateAvaTaxClient(config);
            var apiTask = useCreateOrAdjust
                ? client.CreateOrAdjustTransactionAsync(
                    TransactionResponseIncludes,
                    new CreateOrAdjustTransactionModel
                    {
                        adjustmentReason = AdjustmentReason.Other,
                        adjustmentDescription = AuthoritativeAdjustmentDescription,
                        createTransactionModel = transaction
                    })
                : client.CreateTransactionAsync(TransactionResponseIncludes, transaction);

            var result = await apiTask.WaitAsync(cancellationToken);

            if (result.status == DocumentStatus.Saved ||
                result.status == DocumentStatus.Posted ||
                result.status == DocumentStatus.Committed ||
                result.status == DocumentStatus.Adjusted ||
                result.status == DocumentStatus.PendingApproval ||
                result.status == DocumentStatus.Temporary)
            {
                if (config.EnableLogging)
                {
                    _logger?.LogDebug(
                        "Avalara transaction {TransactionCode} completed with status {Status} and totalTax {TotalTax}.",
                        result.code,
                        result.status,
                        result.totalTax);
                }

                return MapTransactionResult(request, result, config.EnableLogging);
            }

            return TaxCalculationResult.Failed($"Avalara returned unexpected status: {result.status}");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (AvaTaxError ex)
        {
            var errorMessage = ex.error?.error?.message ?? "Unknown Avalara error";
            var errorCode = ex.error?.error?.code?.ToString() ?? "Unknown";
            return TaxCalculationResult.Failed($"Avalara error ({errorCode}): {errorMessage}");
        }
        catch (Exception ex)
        {
            return TaxCalculationResult.Failed($"Tax calculation failed: {ex.Message}");
        }
    }

    /// <inheritdoc />
    public async Task<TaxTransactionLifecycleResult> CommitTransactionAsync(
        TaxTransactionCommitRequest request,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        if (config == null || !config.CommitTransactions)
        {
            return TaxTransactionLifecycleResult.NotApplicable();
        }

        if (request.IsTaxCollectedWithoutProvider)
        {
            return await RecordCollectedSaleAsync(config, request, cancellationToken);
        }

        var rawTransactionId = NullIfWhiteSpace(request.TransactionId);
        if (string.IsNullOrWhiteSpace(rawTransactionId))
        {
            return TaxTransactionLifecycleResult.NotApplicable();
        }

        var transactionCode = FormatDocumentCode(rawTransactionId);
        if (string.IsNullOrWhiteSpace(transactionCode))
        {
            return TaxTransactionLifecycleResult.NotApplicable();
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var client = CreateAvaTaxClient(config);
            var committed = await client.CommitTransactionAsync(
                companyCode: config.CompanyCode,
                transactionCode: transactionCode,
                documentType: DocumentType.SalesInvoice,
                include: null,
                model: new CommitTransactionModel { commit = true }).WaitAsync(cancellationToken);

            return TaxTransactionLifecycleResult.Succeeded(committed?.code ?? transactionCode);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (AvaTaxError ex)
        {
            var errorCode = ex.error?.error?.code?.ToString() ?? string.Empty;
            var message = ex.error?.error?.message ?? "Unknown Avalara commit error";
            if (message.Contains("already committed", StringComparison.OrdinalIgnoreCase))
            {
                return TaxTransactionLifecycleResult.Succeeded(transactionCode);
            }

            return ToLifecycleFailure(ex, $"Avalara commit failed ({errorCode}): {message}");
        }
        catch (Exception ex)
        {
            return TaxTransactionLifecycleResult.Failed($"Avalara commit failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Creates and commits the document of a sale that Avalara did not calculate. The tax that was collected is recorded with
    /// a tax amount override, and Avalara still returns what it works out itself. The code belongs to the invoice, so a
    /// repeat replaces the document.
    /// </summary>
    private async Task<TaxTransactionLifecycleResult> RecordCollectedSaleAsync(
        AvalaraConfig config,
        TaxTransactionCommitRequest request,
        CancellationToken cancellationToken)
    {
        // As at the checkout: without a certificate an exempt sale is not sent to Avalara
        if (request.IsTaxExempt && string.IsNullOrWhiteSpace(request.TaxExemptionNumber))
        {
            return TaxTransactionLifecycleResult.NotApplicable();
        }

        var taxAddress = request.TaxAddress ?? request.ShippingAddress;
        if (string.IsNullOrWhiteSpace(taxAddress.CountryCode))
        {
            return TaxTransactionLifecycleResult.Refused("Shipping address with country code is required to record a sale at Avalara.");
        }

        var sale = CollectedSale.From(request);
        var country = taxAddress.CountryCode.Trim().ToUpperInvariant();
        var transactionCode = FormatDocumentCode(request.InvoiceNumber);
        var transaction = new CreateTransactionModel
        {
            type = DocumentType.SalesInvoice,
            code = transactionCode,
            commit = true,
            companyCode = config.CompanyCode,
            customerCode = Truncate(
                request.CustomerId?.ToString() ?? NullIfWhiteSpace(request.CustomerEmail) ?? "GUEST",
                MaxCustomerCodeLength) ?? "GUEST",
            email = Truncate(NullIfWhiteSpace(request.CustomerEmail), MaxEmailLength),
            date = request.TransactionDateUtc,
            currencyCode = NormalizeCurrencyCode(request.CurrencyCode),
            referenceCode = Truncate(request.InvoiceNumber, MaxReferenceCodeLength),
            addresses = new AddressesModel { shipTo = MapAddress(taxAddress) },
            lines = sale.Lines.Select((line, index) => new LineItemModel
            {
                number = (index + 1).ToString(CultureInfo.InvariantCulture),
                itemCode = Truncate(NullIfWhiteSpace(line.Sku), MaxItemCodeLength),
                description = Truncate(NullIfWhiteSpace(line.Name), MaxDescriptionLength),
                quantity = line.Quantity,
                amount = line.NetAmount,
                taxCode = line.IsTaxable
                    ? ResolveMappedTaxCode(config, line.TaxGroupId) ?? NullIfWhiteSpace(line.TaxCode) ?? DefaultTaxCode
                    : NonTaxableTaxCode,
                taxIncluded = false,
                taxOverride = CreateOverride(line.Tax)
            }).ToList()
        };
        if (!string.IsNullOrWhiteSpace(request.OriginAddress?.CountryCode))
        {
            transaction.addresses.shipFrom = MapAddress(request.OriginAddress);
        }

        if (sale.Shipping > 0m)
        {
            transaction.lines.Add(new LineItemModel
            {
                number = "SHIPPING",
                itemCode = "SHIPPING",
                description = "Shipping & Handling",
                quantity = 1,
                amount = sale.Shipping,
                taxCode = config.ShippingTaxCode,
                taxIncluded = false,
                taxOverride = CreateOverride(sale.ShippingTax)
            });
        }

        ApplyTaxExemptionOrBusinessId(transaction, request.TaxExemptionNumber, request.IsTaxExempt, country);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var recorded = await CreateAvaTaxClient(config).CreateOrAdjustTransactionAsync(
                TransactionResponseIncludes,
                new CreateOrAdjustTransactionModel
                {
                    adjustmentReason = AdjustmentReason.Other,
                    adjustmentDescription = AuthoritativeAdjustmentDescription,
                    createTransactionModel = transaction
                }).WaitAsync(cancellationToken);

            // Avalara cannot override every tax. What it recorded is then the difference that staff have to know.
            var recordedTax = recorded.totalTax;
            return TaxTransactionLifecycleResult.Succeeded(
                recorded.code ?? transactionCode,
                recordedTax.HasValue && recordedTax != request.TotalTax ? recordedTax : recorded.totalTaxCalculated ?? recordedTax);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (AvaTaxError ex)
        {
            return ToLifecycleFailure(
                ex,
                $"Avalara did not record the sale ({ex.error?.error?.code?.ToString() ?? "Unknown"}): {ex.error?.error?.message ?? "Unknown Avalara error"}");
        }
        catch (Exception ex)
        {
            return TaxTransactionLifecycleResult.Failed($"Avalara did not record the sale: {ex.Message}");
        }

        // An exemption certificate gives no tax by itself
        TaxOverrideModel? CreateOverride(decimal tax) => request.IsTaxExempt
            ? null
            : new TaxOverrideModel
            {
                type = TaxOverrideType.TaxAmount,
                taxAmount = tax,
                reason = "Tax collected by the shop"
            };
    }

    /// <inheritdoc />
    public async Task<TaxTransactionLifecycleResult> VoidTransactionAsync(
        TaxTransactionVoidRequest request,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        if (config == null || !config.CommitTransactions)
        {
            return TaxTransactionLifecycleResult.NotApplicable();
        }

        var rawTransactionId = NullIfWhiteSpace(request.TransactionId);
        if (string.IsNullOrWhiteSpace(rawTransactionId))
        {
            return TaxTransactionLifecycleResult.NotApplicable();
        }

        var transactionCode = FormatDocumentCode(rawTransactionId);
        if (string.IsNullOrWhiteSpace(transactionCode))
        {
            return TaxTransactionLifecycleResult.NotApplicable();
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var client = CreateAvaTaxClient(config);
            var voided = await client.VoidTransactionAsync(
                companyCode: config.CompanyCode,
                transactionCode: transactionCode,
                documentType: DocumentType.SalesInvoice,
                include: null,
                model: new VoidTransactionModel { code = VoidReasonCode.DocVoided }).WaitAsync(cancellationToken);

            return TaxTransactionLifecycleResult.Succeeded(voided?.code ?? transactionCode);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (AvaTaxError ex)
        {
            var errorCode = ex.error?.error?.code?.ToString() ?? string.Empty;
            var message = ex.error?.error?.message ?? "Unknown Avalara void error";
            if (string.Equals(errorCode, "EntityNotFoundError", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("already voided", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("cancelled", StringComparison.OrdinalIgnoreCase))
            {
                return TaxTransactionLifecycleResult.Succeeded(transactionCode);
            }

            return ToLifecycleFailure(ex, $"Avalara void failed ({errorCode}): {message}");
        }
        catch (Exception ex)
        {
            return TaxTransactionLifecycleResult.Failed($"Avalara void failed: {ex.Message}");
        }
    }

    /// <inheritdoc />
    public async Task<TaxTransactionLifecycleResult> RefundTransactionAsync(
        TaxTransactionRefundRequest request,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        if (config == null || !config.CommitTransactions)
        {
            return TaxTransactionLifecycleResult.NotApplicable();
        }

        var originalCode = FormatDocumentCode(NullIfWhiteSpace(request.OriginalTransactionId) ?? request.InvoiceNumber);
        var refundCode = FormatDocumentCode(request.RefundReference);
        if (string.IsNullOrWhiteSpace(originalCode) || string.IsNullOrWhiteSpace(refundCode) || request.RefundAmount <= 0m)
        {
            return TaxTransactionLifecycleResult.NotApplicable();
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var client = CreateAvaTaxClient(config);

            var effectiveBaseTotal = request.ProviderCoveredTotal is > 0m
                ? request.ProviderCoveredTotal.Value
                : request.OriginalInvoiceTotal;
            var isFull = request.IsFullRefund ||
                         (!request.HasPriorRefunds && effectiveBaseTotal > 0m && request.RefundAmount >= effectiveBaseTotal);

            var refundModel = new RefundTransactionModel
            {
                refundTransactionCode = refundCode,
                refundDate = request.RefundDateUtc,
                referenceCode = Truncate(NullIfWhiteSpace(request.Reason) ?? request.RefundReference, MaxReferenceCodeLength),
                refundType = isFull ? RefundType.Full : RefundType.Percentage
            };

            if (!isFull)
            {
                if (effectiveBaseTotal <= 0m)
                {
                    return TaxTransactionLifecycleResult.Refused(
                        "Cannot compute Avalara partial refund percentage without a positive OriginalInvoiceTotal.");
                }

                var percentage = Math.Clamp(
                    Math.Round((request.RefundAmount / effectiveBaseTotal) * 100m, 4, MidpointRounding.AwayFromZero),
                    0.0001m,
                    100m);
                refundModel.refundPercentage = percentage;
            }

            var refunded = await client.RefundTransactionAsync(
                companyCode: config.CompanyCode,
                transactionCode: originalCode,
                include: null,
                documentType: DocumentType.SalesInvoice,
                useTaxDateOverride: null,
                model: refundModel).WaitAsync(cancellationToken);

            return TaxTransactionLifecycleResult.Succeeded(refunded?.code ?? refundCode);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (AvaTaxError ex)
        {
            var errorCode = ex.error?.error?.code?.ToString() ?? string.Empty;
            var message = ex.error?.error?.message ?? "Unknown Avalara refund error";

            // The code belongs to one refund payment, so an earlier attempt has recorded it
            if (string.Equals(errorCode, "DuplicateEntry", StringComparison.OrdinalIgnoreCase))
            {
                return TaxTransactionLifecycleResult.Succeeded(refundCode);
            }
            return ToLifecycleFailure(ex, $"Avalara refund failed ({errorCode}): {message}");
        }
        catch (Exception ex)
        {
            return TaxTransactionLifecycleResult.Failed($"Avalara refund failed: {ex.Message}");
        }
    }

    private static TaxTransactionLifecycleResult ToLifecycleFailure(AvaTaxError ex, string errorMessage) =>
        TaxProviderHttpStatus.IsRefusal(ex.statusCode)
            ? TaxTransactionLifecycleResult.Refused(errorMessage)
            : TaxTransactionLifecycleResult.Failed(errorMessage);

    private AvaTaxClient CreateAvaTaxClient(AvalaraConfig config)
    {
        var httpClient = GetHttpClient();
        return new AvaTaxClient(
                httpClient,
                appName: "Merchello",
                appVersion: AppVersion,
                machineName: Environment.MachineName,
                environment: config.Environment,
                userConfiguration: null)
            .WithSecurity(config.AccountId, config.LicenseKey);
    }

    private HttpClient GetHttpClient()
    {
        if (_httpClientFactory != null)
        {
            return _httpClientFactory.CreateClient(HttpClientName);
        }

        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        lock (_httpClientLock)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            _fallbackHttpClient ??= new HttpClient(new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                UseProxy = false,
                Proxy = null,
                AllowAutoRedirect = false
            })
            {
                Timeout = TimeSpan.FromSeconds(30)
            };

            return _fallbackHttpClient;
        }
    }

    private static void ApplyTaxExemptionOrBusinessId(
        CreateTransactionModel transaction,
        string? taxExemptionNumber,
        bool isTaxExempt,
        string destinationCountry)
    {
        var rawTaxId = NullIfWhiteSpace(taxExemptionNumber);
        if (rawTaxId == null)
        {
            return;
        }

        var sanitized = Truncate(rawTaxId, MaxTaxIdLength);
        if (string.IsNullOrWhiteSpace(sanitized))
        {
            return;
        }

        var isNorthAmerica = NorthAmericaExemptionCountries.Contains(destinationCountry);
        var looksLikeVatId = LooksLikeInternationalVatId(sanitized);

        if (looksLikeVatId)
        {
            // International/EU VAT & GST reverse-charge requires businessIdentificationNo in AvaTax REST v2.
            transaction.businessIdentificationNo = sanitized;
            if (isTaxExempt)
            {
                // Also set exemptionNo whenever Merchello marks the transaction tax-exempt so Avalara
                // records $0 tax matching Merchello's charge even on domestic GB/DE or non-EU B2B sales.
                transaction.exemptionNo = sanitized;
            }
        }
        else if (!isNorthAmerica && !isTaxExempt)
        {
            // Non-exempt B2B counterparty tax identifier outside North America.
            transaction.businessIdentificationNo = sanitized;
        }
        else
        {
            // US/CA sales tax exemption certificate or non-VAT explicit exemption certificate.
            transaction.exemptionNo = sanitized;
        }
    }

    private static bool LooksLikeInternationalVatId(string value)
    {
        var compact = value.Replace(" ", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace(".", string.Empty, StringComparison.Ordinal);

        if (compact.Length < 6 || !char.IsLetter(compact[0]) || !char.IsLetter(compact[1]))
        {
            return false;
        }

        var prefix = compact[..2];
        return InternationalVatPrefixes.Contains(prefix) && compact[2..].Any(char.IsDigit);
    }

    private static AddressLocationInfo MapAddress(Locality.Models.Address address)
    {
        return new AddressLocationInfo
        {
            line1 = NullIfWhiteSpace(address.AddressOne),
            line2 = NullIfWhiteSpace(address.AddressTwo),
            city = NullIfWhiteSpace(address.TownCity),
            region = NullIfWhiteSpace(address.CountyState?.RegionCode)?.ToUpperInvariant(),
            postalCode = NullIfWhiteSpace(address.PostalCode),
            country = NullIfWhiteSpace(address.CountryCode)?.ToUpperInvariant()
        };
    }

    private TaxCalculationResult MapTransactionResult(
        TaxCalculationRequest request,
        TransactionModel transaction,
        bool enableLogging)
    {
        var linesByNumber = new Dictionary<string, TransactionLineModel>(StringComparer.OrdinalIgnoreCase);
        if (transaction.lines != null)
        {
            foreach (var line in transaction.lines)
            {
                if (!string.IsNullOrWhiteSpace(line.lineNumber))
                {
                    linesByNumber[line.lineNumber] = line;
                }
            }
        }

        var lineResults = new List<LineTaxResult>(request.LineItems.Count);
        decimal shippingTax = 0m;

        for (var i = 0; i < request.LineItems.Count; i++)
        {
            var item = request.LineItems[i];
            var lineNumberStr = (i + 1).ToString(CultureInfo.InvariantCulture);
            linesByNumber.TryGetValue(lineNumberStr, out var avalaraLine);

            decimal taxRate = 0m;
            decimal taxAmount = 0m;
            string? jurisdiction = null;
            Dictionary<string, string>? extendedData = null;

            if (avalaraLine != null)
            {
                taxAmount = avalaraLine.tax ?? 0m;
                taxRate = CalculateEffectiveLineTaxRate(avalaraLine, taxAmount);
                jurisdiction = ResolvePrimaryJurisdiction(avalaraLine);

                if (!string.IsNullOrWhiteSpace(avalaraLine.taxCode))
                {
                    extendedData = new Dictionary<string, string>
                    {
                        ["taxCode"] = avalaraLine.taxCode
                    };
                }
            }

            lineResults.Add(new LineTaxResult
            {
                LineItemId = item.LineItemId,
                Sku = item.Sku,
                TaxRate = Math.Round(taxRate, 4),
                TaxAmount = taxAmount,
                IsTaxable = item.IsTaxable,
                TaxJurisdiction = jurisdiction,
                ExtendedData = extendedData
            });
        }

        if (request.ShippingAmount > 0m && linesByNumber.TryGetValue("SHIPPING", out var shippingLine))
        {
            shippingTax = shippingLine.tax ?? 0m;
        }

        var lineAndShippingSum = lineResults.Sum(r => r.TaxAmount) + shippingTax;
        var authoritativeTotalTax = transaction.totalTax ?? lineAndShippingSum;

        if (enableLogging && transaction.totalTax.HasValue && transaction.totalTax.Value != lineAndShippingSum)
        {
            _logger?.LogDebug(
                "Avalara transaction {TransactionCode} totalTax ({AuthoritativeTotalTax}) differed from line+shipping sum ({LineSum}); reconciling to transaction.totalTax.",
                transaction.code,
                transaction.totalTax.Value,
                lineAndShippingSum);
        }

        return TaxCalculationResult.Successful(
            totalTax: authoritativeTotalTax,
            lineResults: lineResults,
            shippingTax: shippingTax,
            transactionId: transaction.code,
            isEstimated: false);
    }

    private static decimal CalculateEffectiveLineTaxRate(TransactionLineModel avalaraLine, decimal taxAmount)
    {
        if (taxAmount <= 0m)
        {
            return 0m;
        }

        if (avalaraLine.details is { Count: > 0 })
        {
            var detailRateSum = 0m;
            var hasPositiveRate = false;
            foreach (var detail in avalaraLine.details)
            {
                if ((detail.tax ?? 0m) > 0m && detail.rate is > 0m)
                {
                    detailRateSum += detail.rate.Value * 100m;
                    hasPositiveRate = true;
                }
            }

            if (hasPositiveRate)
            {
                return detailRateSum;
            }
        }

        if (avalaraLine.taxableAmount is > 0m)
        {
            return (taxAmount / avalaraLine.taxableAmount.Value) * 100m;
        }

        return 0m;
    }

    private static string? ResolvePrimaryJurisdiction(TransactionLineModel avalaraLine)
    {
        if (avalaraLine.details is not { Count: > 0 })
        {
            return null;
        }

        var primaryDetail = avalaraLine.details.FirstOrDefault(d => (d.tax ?? 0m) > 0m && !string.IsNullOrWhiteSpace(d.country))
            ?? avalaraLine.details.FirstOrDefault(d => !string.IsNullOrWhiteSpace(d.country));

        if (primaryDetail == null)
        {
            return null;
        }

        return !string.IsNullOrWhiteSpace(primaryDetail.region)
            ? $"{primaryDetail.country}-{primaryDetail.region}"
            : primaryDetail.country;
    }

    internal static string? FormatDocumentCode(string? reference)
    {
        var trimmed = NullIfWhiteSpace(reference);
        if (trimmed == null)
        {
            return null;
        }

        if (trimmed.Length <= MaxCodeLength)
        {
            return trimmed;
        }

        // Preserve uniqueness deterministically within Avalara's 50-character document code limit.
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(trimmed)))[..8];
        return $"{trimmed[..(MaxCodeLength - 9)]}-{hash}";
    }

    private static string EscapeODataString(string value)
        => value.Replace("'", "''", StringComparison.Ordinal);

    private static string? Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }

    private static string NormalizeCurrencyCode(string? currencyCode)
        => string.IsNullOrWhiteSpace(currencyCode) ? "USD" : currencyCode.Trim().ToUpperInvariant();

    private static string? NullIfWhiteSpace(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? ResolveMappedTaxCode(AvalaraConfig config, Guid? taxGroupId)
    {
        if (!taxGroupId.HasValue || config.TaxGroupMappings.Count == 0)
        {
            return null;
        }

        return config.TaxGroupMappings.GetValueOrDefault(taxGroupId.Value.ToString());
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _config = null;

        lock (_httpClientLock)
        {
            _fallbackHttpClient?.Dispose();
            _fallbackHttpClient = null;
        }

        GC.SuppressFinalize(this);
    }

    private sealed record AvalaraConfig(
        int AccountId,
        string LicenseKey,
        string CompanyCode,
        AvaTaxEnvironment Environment,
        bool EnableLogging,
        bool CommitTransactions,
        string ShippingTaxCode,
        IReadOnlyDictionary<string, string> TaxGroupMappings);
}
