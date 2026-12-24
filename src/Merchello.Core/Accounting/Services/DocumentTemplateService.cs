using System.Text.RegularExpressions;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// Manages built-in and custom print/export document templates.
/// </summary>
public partial class DocumentTemplateService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    DocumentTemplateFactory documentTemplateFactory,
    IStoreContext? storeContext = null) : IDocumentTemplateService
{
    public const string InvoicePdfAlias = "invoice-pdf";
    public const string PackingSlipPdfAlias = "packing-slip-pdf";
    public const string PickListPdfAlias = "pick-list-pdf";
    public const string OrdersCsvAlias = "orders-csv";
    public const string OrdersXmlAlias = "orders-xml";
    public const string OrdersJsonAlias = "orders-json";

    private static readonly Guid BuiltInInvoicePdfId = Guid.Parse("71000001-0000-0000-0000-000000000001");
    private static readonly Guid BuiltInPackingSlipPdfId = Guid.Parse("71000001-0000-0000-0000-000000000002");
    private static readonly Guid BuiltInPickListPdfId = Guid.Parse("71000001-0000-0000-0000-000000000003");
    private static readonly Guid BuiltInOrdersCsvId = Guid.Parse("71000001-0000-0000-0000-000000000004");
    private static readonly Guid BuiltInOrdersXmlId = Guid.Parse("71000001-0000-0000-0000-000000000005");
    private static readonly Guid BuiltInOrdersJsonId = Guid.Parse("71000001-0000-0000-0000-000000000006");

    private const int MaxTemplateContentLength = 100_000;
    private const int MaxDocumentTitleLength = 120;
    private const int MaxCustomHeaderFooterLength = 1000;
    private const int MaxTaxRegistrationNumberLength = 100;
    private const int MaxBankDetailsLength = 1000;

    [GeneratedRegex("^[a-z0-9][a-z0-9\\-_]{0,99}$", RegexOptions.Compiled)]
    private static partial Regex AliasRegex();

    [GeneratedRegex("^#([0-9a-fA-F]{3}|[0-9a-fA-F]{6})$", RegexOptions.Compiled)]
    private static partial Regex HexColorRegex();

    /// <inheritdoc />
    public async Task<List<DocumentTemplate>> GetAllAsync(DocumentTemplateType? templateType = null, CancellationToken ct = default)
    {
        List<DocumentTemplate> dbTemplates;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            dbTemplates = await scope.ExecuteWithContextAsync(async db =>
            {
                var query = db.DocumentTemplates
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, t => t.StoreId);

                return await query
                    .OrderBy(t => t.SortOrder)
                    .ThenBy(t => t.Name)
                    .ToListAsync(ct);
            });
            scope.Complete();
        }

        if (storeContext is { IsAllStoresScope: true })
        {
            dbTemplates = dbTemplates
                .GroupBy(t => t.Alias, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderBy(t => t.StoreId == null ? 0 : 1).ThenBy(t => t.SortOrder).First())
                .ToList();
        }

        var dbAliases = dbTemplates
            .Select(t => t.Alias)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var combined = BuildBuiltInTemplates()
            .Where(t => !dbAliases.Contains(t.Alias))
            .Concat(dbTemplates);

        if (templateType.HasValue)
        {
            combined = combined.Where(t => t.TemplateType == templateType.Value);
        }

        return combined
            .OrderBy(t => t.SortOrder)
            .ThenBy(t => t.Name)
            .ToList();
    }

    /// <inheritdoc />
    public async Task<DocumentTemplate?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var persisted = await scope.ExecuteWithContextAsync(async db =>
                await db.DocumentTemplates
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, t => t.StoreId)
                    .FirstOrDefaultAsync(t => t.Id == id, ct));
            scope.Complete();
            if (persisted != null)
            {
                return persisted;
            }
        }

        return BuildBuiltInTemplates().FirstOrDefault(t => t.Id == id);
    }

    /// <inheritdoc />
    public async Task<DocumentTemplate?> GetByAliasAsync(string alias, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(alias))
        {
            return null;
        }

        var normalized = alias.Trim().ToLowerInvariant();
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var persisted = await scope.ExecuteWithContextAsync(async db =>
                await db.DocumentTemplates
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, t => t.StoreId)
                    .FirstOrDefaultAsync(t => t.Alias == normalized, ct));
            scope.Complete();
            if (persisted != null)
            {
                return persisted;
            }
        }

        return BuildBuiltInTemplates().FirstOrDefault(t =>
            string.Equals(t.Alias, normalized, StringComparison.OrdinalIgnoreCase));
    }

    /// <inheritdoc />
    public async Task<CrudResult<DocumentTemplate>> CreateAsync(
        CreateDocumentTemplateParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<DocumentTemplate>();
        if (!EnsureNotAllStoresScope(result))
        {
            return result;
        }

        var normalizedAlias = (parameters.Alias ?? string.Empty).Trim().ToLowerInvariant();

        if (!ValidateTemplate(
                normalizedAlias,
                parameters.Name,
                parameters.TemplateType,
                parameters.OutputFormat,
                parameters.ViewPath,
                parameters.TemplateContent,
                parameters.PdfSettings,
                result))
        {
            return result;
        }

        var entity = documentTemplateFactory.Create(
            normalizedAlias,
            parameters.Name,
            parameters.TemplateType,
            parameters.EntityType,
            parameters.OutputFormat,
            parameters.Description,
            parameters.ViewPath,
            parameters.TemplateContent,
            isDefault: parameters.IsDefault,
            isEnabled: parameters.IsEnabled,
            sortOrder: parameters.SortOrder,
            pdfSettings: NormalizePdfSettings(parameters.PdfSettings));

        entity.StoreId = storeContext?.GetStampStoreId();

        using var scope = efCoreScopeProvider.CreateScope();
        var created = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var exists = await db.DocumentTemplates.AnyAsync(t => t.Alias == entity.Alias && t.StoreId == entity.StoreId, ct);
            if (exists)
            {
                result.AddErrorMessage($"A document template with alias '{entity.Alias}' already exists.");
                return (DocumentTemplate?)null;
            }

            if (entity.IsDefault)
            {
                var siblingDefaults = await db.DocumentTemplates
                    .Where(t => t.TemplateType == entity.TemplateType && t.IsDefault && t.StoreId == entity.StoreId)
                    .ToListAsync(ct);
                foreach (var sibling in siblingDefaults)
                {
                    sibling.IsDefault = false;
                    sibling.DateUpdated = DateTime.UtcNow;
                }
            }

            db.DocumentTemplates.Add(entity);
            await db.SaveChangesAsync(ct);
            return entity;
        });
        scope.Complete();

        if (created != null)
        {
            result.ResultObject = created;
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<DocumentTemplate>> UpdateAsync(
        UpdateDocumentTemplateParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<DocumentTemplate>();
        if (!EnsureNotAllStoresScope(result))
        {
            return result;
        }

        var normalizedAlias = (parameters.Alias ?? string.Empty).Trim().ToLowerInvariant();

        var builtInTarget = BuildBuiltInTemplates().FirstOrDefault(t => t.Id == parameters.Id);
        var effectiveAlias = builtInTarget != null ? builtInTarget.Alias : normalizedAlias;
        var effectiveTemplateType = builtInTarget != null ? builtInTarget.TemplateType : parameters.TemplateType;
        var effectiveOutputFormat = builtInTarget != null ? builtInTarget.OutputFormat : parameters.OutputFormat;

        if (!ValidateTemplate(
                effectiveAlias,
                parameters.Name,
                effectiveTemplateType,
                effectiveOutputFormat,
                parameters.ViewPath,
                parameters.TemplateContent,
                parameters.PdfSettings,
                result))
        {
            return result;
        }

        var normalizedSettings = NormalizePdfSettings(parameters.PdfSettings);
        var stampStoreId = storeContext?.GetStampStoreId();

        using var scope = efCoreScopeProvider.CreateScope();
        var updated = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var entity = await db.DocumentTemplates
                .ApplyStoreScope(storeContext, t => t.StoreId)
                .FirstOrDefaultAsync(t => t.Id == parameters.Id, ct);

            // Customizing a built-in virtual template: check if a store override already exists by alias, or create one
            if (entity == null && builtInTarget != null)
            {
                entity = await db.DocumentTemplates
                    .ApplyStoreScope(storeContext, t => t.StoreId)
                    .FirstOrDefaultAsync(t => t.Alias == builtInTarget.Alias, ct);

                if (entity == null)
                {
                    if (parameters.IsDefault)
                    {
                        var siblingDefaults = await db.DocumentTemplates
                            .Where(t => t.TemplateType == effectiveTemplateType && t.IsDefault && t.StoreId == stampStoreId)
                            .ToListAsync(ct);
                        foreach (var sibling in siblingDefaults)
                        {
                            sibling.IsDefault = false;
                            sibling.DateUpdated = DateTime.UtcNow;
                        }
                    }

                    entity = documentTemplateFactory.Create(
                        builtInTarget.Alias,
                        parameters.Name,
                        builtInTarget.TemplateType,
                        builtInTarget.EntityType,
                        builtInTarget.OutputFormat,
                        parameters.Description,
                        parameters.ViewPath,
                        parameters.TemplateContent,
                        isDefault: parameters.IsDefault,
                        isEnabled: parameters.IsEnabled,
                        sortOrder: parameters.SortOrder,
                        pdfSettings: normalizedSettings);
                    entity.StoreId = stampStoreId;
                    db.DocumentTemplates.Add(entity);
                    await db.SaveChangesAsync(ct);
                    return entity;
                }
            }

            if (entity == null)
            {
                result.AddErrorMessage("Document template not found.");
                return (DocumentTemplate?)null;
            }

            // Lock alias, template type, entity type, and output format for persisted overrides of built-in templates
            var isBuiltInOverride = IsBuiltInAlias(entity.Alias);
            var targetAlias = isBuiltInOverride ? entity.Alias : effectiveAlias;
            var targetTemplateType = isBuiltInOverride ? entity.TemplateType : effectiveTemplateType;
            var targetOutputFormat = isBuiltInOverride ? entity.OutputFormat : effectiveOutputFormat;

            if (isBuiltInOverride && !ValidateTemplateFields(
                    targetTemplateType,
                    targetOutputFormat,
                    parameters.ViewPath,
                    parameters.TemplateContent,
                    parameters.PdfSettings,
                    msg => result.AddErrorMessage(msg)))
            {
                return (DocumentTemplate?)null;
            }

            var duplicate = await db.DocumentTemplates
                .AnyAsync(t => t.Alias == targetAlias && t.StoreId == entity.StoreId && t.Id != entity.Id, ct);
            if (duplicate)
            {
                result.AddErrorMessage($"A document template with alias '{targetAlias}' already exists.");
                return (DocumentTemplate?)null;
            }

            if (parameters.IsDefault && !entity.IsDefault)
            {
                var siblingDefaults = await db.DocumentTemplates
                    .Where(t => t.TemplateType == targetTemplateType && t.IsDefault && t.StoreId == entity.StoreId && t.Id != entity.Id)
                    .ToListAsync(ct);
                foreach (var sibling in siblingDefaults)
                {
                    sibling.IsDefault = false;
                    sibling.DateUpdated = DateTime.UtcNow;
                }
            }

            entity.Alias = targetAlias;
            entity.Name = parameters.Name.Trim();
            entity.Description = string.IsNullOrWhiteSpace(parameters.Description) ? null : parameters.Description.Trim();
            entity.TemplateType = targetTemplateType;
            entity.EntityType = isBuiltInOverride ? entity.EntityType : parameters.EntityType;
            entity.OutputFormat = targetOutputFormat;
            entity.ViewPath = string.IsNullOrWhiteSpace(parameters.ViewPath) ? null : parameters.ViewPath.Trim();
            entity.TemplateContent = string.IsNullOrWhiteSpace(parameters.TemplateContent) ? null : parameters.TemplateContent;
            entity.PdfSettings = normalizedSettings;
            entity.IsDefault = parameters.IsDefault;
            entity.IsEnabled = parameters.IsEnabled;
            entity.SortOrder = parameters.SortOrder;
            entity.DateUpdated = DateTime.UtcNow;

            await db.SaveChangesAsync(ct);
            return entity;
        });
        scope.Complete();

        if (updated != null)
        {
            result.ResultObject = updated;
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<bool>> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        var result = new CrudResult<bool>();
        if (!EnsureNotAllStoresScope(result))
        {
            return result;
        }

        if (BuildBuiltInTemplates().Any(t => t.Id == id))
        {
            result.AddErrorMessage("Built-in document templates cannot be deleted.");
            return result;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var deleted = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var entity = await db.DocumentTemplates
                .ApplyStoreScope(storeContext, t => t.StoreId)
                .FirstOrDefaultAsync(t => t.Id == id, ct);
            if (entity == null)
            {
                result.AddErrorMessage("Document template not found.");
                return false;
            }

            if (IsBuiltInId(entity.Id) || IsBuiltInAlias(entity.Alias))
            {
                result.AddErrorMessage("Built-in document templates cannot be deleted. Use Reset to Default instead.");
                return false;
            }

            db.DocumentTemplates.Remove(entity);
            await db.SaveChangesAsync(ct);
            return true;
        });
        scope.Complete();

        result.ResultObject = deleted;
        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<DocumentTemplate>> ResetBuiltInAsync(string alias, CancellationToken ct = default)
    {
        var result = new CrudResult<DocumentTemplate>();
        if (!EnsureNotAllStoresScope(result))
        {
            return result;
        }

        var normalized = (alias ?? string.Empty).Trim().ToLowerInvariant();
        var builtInDefault = BuildBuiltInTemplates().FirstOrDefault(t =>
            string.Equals(t.Alias, normalized, StringComparison.OrdinalIgnoreCase));

        if (builtInDefault == null)
        {
            result.AddErrorMessage($"'{alias}' is not a built-in document template.");
            return result;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var existing = await db.DocumentTemplates
                .ApplyStoreScope(storeContext, t => t.StoreId)
                .FirstOrDefaultAsync(t => t.Alias == builtInDefault.Alias, ct);
            if (existing != null)
            {
                db.DocumentTemplates.Remove(existing);
                await db.SaveChangesAsync(ct);
            }

            return true;
        });
        scope.Complete();

        result.ResultObject = builtInDefault;
        return result;
    }

    public static bool IsSafeTemplatePath(string? templatePath)
    {
        if (string.IsNullOrWhiteSpace(templatePath))
        {
            return true;
        }

        var trimmed = templatePath.Trim();
        if (trimmed.Contains('\0') ||
            trimmed.Contains(':') ||
            trimmed.Contains('\\') ||
            trimmed.Contains("//", StringComparison.Ordinal))
        {
            return false;
        }

        var segments = trimmed.TrimStart('~').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(s => s is "." or ".."))
        {
            return false;
        }

        if (!trimmed.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return trimmed.StartsWith("~/Views/Merchello/Print/", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("~/Views/Merchello/Export/", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("/Views/Merchello/Print/", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("/Views/Merchello/Export/", StringComparison.OrdinalIgnoreCase);
    }

    private bool EnsureNotAllStoresScope<T>(CrudResult<T> result)
    {
        if (storeContext is { IsAllStoresScope: true })
        {
            result.AddErrorMessage("Select a specific store to modify document templates.");
            return false;
        }

        return true;
    }

    public static bool ValidateTemplateFields(
        DocumentTemplateType templateType,
        DocumentOutputFormat outputFormat,
        string? templatePath,
        string? templateContent,
        DocumentTemplatePdfSettings? pdfSettings,
        Action<string> addError) =>
        ValidateTemplateFields(templateType, outputFormat, templatePath, templateContent, pdfSettings, (message, _) => addError(message));

    /// <summary>Also says which settings an error is about, by their names in a config file.</summary>
    internal static bool ValidateTemplateFields(
        DocumentTemplateType templateType,
        DocumentOutputFormat outputFormat,
        string? templatePath,
        string? templateContent,
        DocumentTemplatePdfSettings? pdfSettings,
        Action<string, string[]> addError)
    {
        var isValid = true;

        if (templateType == DocumentTemplateType.Print &&
            outputFormat is not (DocumentOutputFormat.Pdf or DocumentOutputFormat.Html))
        {
            addError("Print templates must use PDF or HTML output format.", ["templateType", "outputFormat"]);
            isValid = false;
        }
        else if (templateType == DocumentTemplateType.Export &&
                 outputFormat is not (DocumentOutputFormat.Csv or DocumentOutputFormat.Xml or DocumentOutputFormat.Json))
        {
            addError("Export templates must use CSV, XML, or JSON output format.", ["templateType", "outputFormat"]);
            isValid = false;
        }

        if (!IsSafeTemplatePath(templatePath))
        {
            addError("TemplatePath must be a .cshtml file under ~/Views/Merchello/Print/ or ~/Views/Merchello/Export/.", ["viewPath"]);
            isValid = false;
        }

        if (templateContent != null && templateContent.Length > MaxTemplateContentLength)
        {
            addError($"Template content must be {MaxTemplateContentLength:N0} characters or fewer.", ["templateContent"]);
            isValid = false;
        }

        if (templateType == DocumentTemplateType.Export &&
            outputFormat == DocumentOutputFormat.Csv &&
            !string.IsNullOrWhiteSpace(templateContent))
        {
            var validColumns = DocumentTemplateTokenCatalog.StandardCsvColumns
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var unknownColumns = templateContent
                .Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(col => !validColumns.Contains(col))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (unknownColumns.Count > 0)
            {
                addError($"Unknown CSV export column(s): {string.Join(", ", unknownColumns)}. Valid columns: {string.Join(", ", DocumentTemplateTokenCatalog.StandardCsvColumns)}.", ["templateContent", "templateType", "outputFormat"]);
                isValid = false;
            }
        }

        if (pdfSettings != null)
        {
            if (!Enum.IsDefined(pdfSettings.PaperSize))
            {
                addError("Invalid paper size.", ["pdfSettings.paperSize"]);
                isValid = false;
            }

            if (!string.IsNullOrWhiteSpace(pdfSettings.DocumentTitle) && pdfSettings.DocumentTitle.Trim().Length > MaxDocumentTitleLength)
            {
                addError($"Document title must be {MaxDocumentTitleLength} characters or fewer.", ["pdfSettings.documentTitle"]);
                isValid = false;
            }

            if (!string.IsNullOrWhiteSpace(pdfSettings.CustomHeaderText) && pdfSettings.CustomHeaderText.Trim().Length > MaxCustomHeaderFooterLength)
            {
                addError($"Custom header text must be {MaxCustomHeaderFooterLength} characters or fewer.", ["pdfSettings.customHeaderText"]);
                isValid = false;
            }

            if (!string.IsNullOrWhiteSpace(pdfSettings.TaxRegistrationNumber) && pdfSettings.TaxRegistrationNumber.Trim().Length > MaxTaxRegistrationNumberLength)
            {
                addError($"Tax registration number must be {MaxTaxRegistrationNumberLength} characters or fewer.", ["pdfSettings.taxRegistrationNumber"]);
                isValid = false;
            }

            if (!string.IsNullOrWhiteSpace(pdfSettings.BankDetails) && pdfSettings.BankDetails.Trim().Length > MaxBankDetailsLength)
            {
                addError($"Bank details must be {MaxBankDetailsLength} characters or fewer.", ["pdfSettings.bankDetails"]);
                isValid = false;
            }

            if (!string.IsNullOrWhiteSpace(pdfSettings.CustomFooterText) && pdfSettings.CustomFooterText.Trim().Length > MaxCustomHeaderFooterLength)
            {
                addError($"Custom footer text must be {MaxCustomHeaderFooterLength} characters or fewer.", ["pdfSettings.customFooterText"]);
                isValid = false;
            }

            if (!string.IsNullOrWhiteSpace(pdfSettings.AccentColorHex) && !HexColorRegex().IsMatch(pdfSettings.AccentColorHex.Trim()))
            {
                addError("Accent color must be a valid hex color (e.g., #1f2937).", ["pdfSettings.accentColorHex"]);
                isValid = false;
            }
        }

        return isValid;
    }

    private static bool ValidateTemplate(
        string normalizedAlias,
        string? name,
        DocumentTemplateType templateType,
        DocumentOutputFormat outputFormat,
        string? templatePath,
        string? templateContent,
        DocumentTemplatePdfSettings? pdfSettings,
        CrudResult<DocumentTemplate> result)
    {
        var isValid = true;
        if (string.IsNullOrWhiteSpace(normalizedAlias) || !AliasRegex().IsMatch(normalizedAlias))
        {
            result.AddErrorMessage("Alias is required and may only contain lowercase letters, numbers, hyphens, and underscores.");
            isValid = false;
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            result.AddErrorMessage("Name is required.");
            isValid = false;
        }

        if (!ValidateTemplateFields(
                templateType,
                outputFormat,
                templatePath,
                templateContent,
                pdfSettings,
                msg => result.AddErrorMessage(msg)))
        {
            isValid = false;
        }

        return isValid;
    }

    public static DocumentTemplatePdfSettings? NormalizePdfSettings(DocumentTemplatePdfSettings? settings)
    {
        if (settings == null)
        {
            return null;
        }

        return new DocumentTemplatePdfSettings
        {
            PaperSize = Enum.IsDefined(settings.PaperSize) ? settings.PaperSize : Shared.Services.Models.PdfPageSize.A4,
            ShowLogo = settings.ShowLogo,
            LogoMediaKey = settings.LogoMediaKey is { } key && key != Guid.Empty ? key : null,
            DocumentTitle = string.IsNullOrWhiteSpace(settings.DocumentTitle) ? null : settings.DocumentTitle.Trim(),
            CustomHeaderText = string.IsNullOrWhiteSpace(settings.CustomHeaderText) ? null : settings.CustomHeaderText.Trim(),
            TaxRegistrationNumber = string.IsNullOrWhiteSpace(settings.TaxRegistrationNumber) ? null : settings.TaxRegistrationNumber.Trim(),
            ShowTaxRegistrationNumber = settings.ShowTaxRegistrationNumber,
            ShowStatusStamp = settings.ShowStatusStamp,
            BankDetails = string.IsNullOrWhiteSpace(settings.BankDetails) ? null : settings.BankDetails.Trim(),
            CustomFooterText = string.IsNullOrWhiteSpace(settings.CustomFooterText) ? null : settings.CustomFooterText.Trim(),
            AccentColorHex = string.IsNullOrWhiteSpace(settings.AccentColorHex) ? null : settings.AccentColorHex.Trim(),
            ShowSkuColumn = settings.ShowSkuColumn,
            ShowQuantityColumn = settings.ShowQuantityColumn,
            ShowUnitPriceColumn = settings.ShowUnitPriceColumn,
            ShowLineTotalColumn = settings.ShowLineTotalColumn,
            ShowTaxColumn = settings.ShowTaxColumn,
            ShowAddresses = settings.ShowAddresses,
            ShowOrderMeta = settings.ShowOrderMeta,
            ShowTotals = settings.ShowTotals
        };
    }

    public static bool IsBuiltInId(Guid id) =>
        id == BuiltInInvoicePdfId ||
        id == BuiltInPackingSlipPdfId ||
        id == BuiltInPickListPdfId ||
        id == BuiltInOrdersCsvId ||
        id == BuiltInOrdersXmlId ||
        id == BuiltInOrdersJsonId;

    public static bool IsBuiltInAlias(string? alias) =>
        !string.IsNullOrWhiteSpace(alias) && (
            string.Equals(alias, InvoicePdfAlias, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(alias, PackingSlipPdfAlias, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(alias, PickListPdfAlias, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(alias, OrdersCsvAlias, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(alias, OrdersXmlAlias, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(alias, OrdersJsonAlias, StringComparison.OrdinalIgnoreCase));

    private List<DocumentTemplate> BuildBuiltInTemplates()
    {
        return
        [
            WithId(documentTemplateFactory.Create(
                InvoicePdfAlias,
                "Invoice (PDF)",
                DocumentTemplateType.Print,
                DocumentEntityType.Invoice,
                DocumentOutputFormat.Pdf,
                "Branded PDF invoice with line items, taxes, payment fees, and totals.",
                isDefault: true,
                isEnabled: true,
                sortOrder: 10), BuiltInInvoicePdfId),
            WithId(documentTemplateFactory.Create(
                PackingSlipPdfAlias,
                "Packing Slip (PDF)",
                DocumentTemplateType.Print,
                DocumentEntityType.Order,
                DocumentOutputFormat.Pdf,
                "Fulfillment packing slip with shipping address and SKU pick quantities (hides prices by default).",
                isDefault: false,
                isEnabled: true,
                sortOrder: 20), BuiltInPackingSlipPdfId),
            WithId(documentTemplateFactory.Create(
                PickListPdfAlias,
                "Warehouse Pick List (PDF)",
                DocumentTemplateType.Print,
                DocumentEntityType.Order,
                DocumentOutputFormat.Pdf,
                "Consolidated pick list grouped by warehouse and SKU across selected orders.",
                isDefault: false,
                isEnabled: true,
                sortOrder: 30), BuiltInPickListPdfId),
            WithId(documentTemplateFactory.Create(
                OrdersCsvAlias,
                "Orders CSV Export",
                DocumentTemplateType.Export,
                DocumentEntityType.Order,
                DocumentOutputFormat.Csv,
                "Standard CSV export of orders, customer details, totals, and payment status.",
                isDefault: true,
                isEnabled: true,
                sortOrder: 10), BuiltInOrdersCsvId),
            WithId(documentTemplateFactory.Create(
                OrdersXmlAlias,
                "Orders XML Export",
                DocumentTemplateType.Export,
                DocumentEntityType.Order,
                DocumentOutputFormat.Xml,
                "Structured XML export including orders, addresses, and line items.",
                isDefault: false,
                isEnabled: true,
                sortOrder: 20), BuiltInOrdersXmlId),
            WithId(documentTemplateFactory.Create(
                OrdersJsonAlias,
                "Orders JSON Export",
                DocumentTemplateType.Export,
                DocumentEntityType.Order,
                DocumentOutputFormat.Json,
                "Structured JSON export for ERP/accounting pipelines.",
                isDefault: false,
                isEnabled: true,
                sortOrder: 30), BuiltInOrdersJsonId)
        ];
    }

    private static DocumentTemplate WithId(DocumentTemplate template, Guid fixedId)
    {
        template.Id = fixedId;
        return template;
    }
}
