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

    [GeneratedRegex("^[a-z0-9][a-z0-9\\-_]{0,99}$", RegexOptions.Compiled)]
    private static partial Regex AliasRegex();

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
        var normalizedAlias = (parameters.Alias ?? string.Empty).Trim().ToLowerInvariant();

        if (!ValidateTemplate(normalizedAlias, parameters.Name, parameters.ViewPath, result))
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
            sortOrder: parameters.SortOrder);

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
        var normalizedAlias = (parameters.Alias ?? string.Empty).Trim().ToLowerInvariant();

        if (!ValidateTemplate(normalizedAlias, parameters.Name, parameters.ViewPath, result))
        {
            return result;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var updated = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var entity = await db.DocumentTemplates
                .ApplyStoreScope(storeContext, t => t.StoreId)
                .FirstOrDefaultAsync(t => t.Id == parameters.Id, ct);
            if (entity == null)
            {
                result.AddErrorMessage("Document template not found.");
                return (DocumentTemplate?)null;
            }

            var duplicate = await db.DocumentTemplates
                .AnyAsync(t => t.Alias == normalizedAlias && t.StoreId == entity.StoreId && t.Id != parameters.Id, ct);
            if (duplicate)
            {
                result.AddErrorMessage($"A document template with alias '{normalizedAlias}' already exists.");
                return (DocumentTemplate?)null;
            }

            if (parameters.IsDefault && !entity.IsDefault)
            {
                var siblingDefaults = await db.DocumentTemplates
                    .Where(t => t.TemplateType == parameters.TemplateType && t.IsDefault && t.StoreId == entity.StoreId && t.Id != parameters.Id)
                    .ToListAsync(ct);
                foreach (var sibling in siblingDefaults)
                {
                    sibling.IsDefault = false;
                    sibling.DateUpdated = DateTime.UtcNow;
                }
            }

            entity.Alias = normalizedAlias;
            entity.Name = parameters.Name.Trim();
            entity.Description = string.IsNullOrWhiteSpace(parameters.Description) ? null : parameters.Description.Trim();
            entity.TemplateType = parameters.TemplateType;
            entity.EntityType = parameters.EntityType;
            entity.OutputFormat = parameters.OutputFormat;
            entity.ViewPath = string.IsNullOrWhiteSpace(parameters.ViewPath) ? null : parameters.ViewPath.Trim();
            entity.TemplateContent = string.IsNullOrWhiteSpace(parameters.TemplateContent) ? null : parameters.TemplateContent;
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

            if (IsBuiltInId(entity.Id))
            {
                result.AddErrorMessage("Built-in document templates cannot be deleted.");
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

    private static bool ValidateTemplate(
        string normalizedAlias,
        string? name,
        string? templatePath,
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

        if (!IsSafeTemplatePath(templatePath))
        {
            result.AddErrorMessage("TemplatePath must be a .cshtml file under ~/Views/Merchello/Print/ or ~/Views/Merchello/Export/.");
            isValid = false;
        }

        return isValid;
    }

    public static bool IsBuiltInId(Guid id) =>
        id == BuiltInInvoicePdfId ||
        id == BuiltInPackingSlipPdfId ||
        id == BuiltInPickListPdfId ||
        id == BuiltInOrdersCsvId ||
        id == BuiltInOrdersXmlId ||
        id == BuiltInOrdersJsonId;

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
