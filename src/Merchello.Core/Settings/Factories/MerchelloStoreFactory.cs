using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Email.Models;
using Merchello.Core.Returns.Factories;
using Merchello.Core.Returns.Models;
using Merchello.Core.Settings.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Settings.Factories;

/// <summary>
/// Owns creation of MerchelloStore, MerchelloStoreDomain, MerchelloStoreProduct, and MerchelloStoreWarehouse entities.
/// </summary>
public class MerchelloStoreFactory
{
    public MerchelloStore CreateStore(
        string storeKey,
        string displayName,
        string storeCurrencyCode,
        string? defaultShippingCountry,
        StoreMode storeMode = StoreMode.Simple,
        bool isDefault = false,
        int sortOrder = 0,
        MerchelloStore? cloneSource = null)
    {
        var now = DateTime.UtcNow;
        var normalizedKey = NormalizeStoreKey(storeKey);
        var resolvedName = string.IsNullOrWhiteSpace(displayName) ? normalizedKey : displayName.Trim();

        var store = new MerchelloStore
        {
            Id = GuidExtensions.NewSequentialGuid,
            StoreKey = normalizedKey,
            DisplayName = resolvedName,
            StoreName = resolvedName,
            IsDefault = isDefault,
            IsActive = true,
            SortOrder = sortOrder,
            StoreMode = storeMode,
            StoreCurrencyCode = string.IsNullOrWhiteSpace(storeCurrencyCode)
                ? "USD"
                : storeCurrencyCode.Trim().ToUpperInvariant(),
            DefaultShippingCountry = string.IsNullOrWhiteSpace(defaultShippingCountry)
                ? null
                : defaultShippingCountry.Trim().ToUpperInvariant(),
            InvoiceNumberPrefix = cloneSource?.InvoiceNumberPrefix ?? "INV-",
            InvoiceNumberTemplate = cloneSource?.InvoiceNumberTemplate,
            OrderRoundingMode = cloneSource?.OrderRoundingMode ?? OrderRoundingMode.Default,
            DiscountSelectionMode = cloneSource?.DiscountSelectionMode ?? DiscountSelectionMode.Priority,
            TaxCalculationSource = cloneSource?.TaxCalculationSource ?? TaxCalculationSource.Destination,
            MeasurementSystem = cloneSource?.MeasurementSystem ?? MeasurementSystem.Metric,
            FreezeBasketPrices = cloneSource?.FreezeBasketPrices ?? false,
            PriceFreezeDurationMinutes = cloneSource?.PriceFreezeDurationMinutes ?? 1440,
            DisplayPricesIncTax = cloneSource?.DisplayPricesIncTax ?? false,
            PricesIncludeTax = cloneSource?.PricesIncludeTax ?? false,
            ShippingPricesIncludeTax = cloneSource?.ShippingPricesIncludeTax ?? false,
            EnableCrossBorderDynamicVat = cloneSource?.EnableCrossBorderDynamicVat ?? false,
            HomeTaxCountryCode = cloneSource?.HomeTaxCountryCode,
            ShowStockLevels = cloneSource?.ShowStockLevels ?? false,
            LowStockThreshold = cloneSource?.LowStockThreshold ?? 5,
            StoreEmail = cloneSource?.StoreEmail,
            StorePhone = cloneSource?.StorePhone,
            StoreLogoMediaKey = cloneSource?.StoreLogoMediaKey,
            StoreAddress = cloneSource?.StoreAddress ?? string.Empty,
            HeadlessCatalogRequireApiKey = cloneSource?.HeadlessCatalogRequireApiKey ?? false,
            SetupCompleted = true,
            SetupCompletedUtc = now,
            DateCreatedUtc = now,
            DateUpdatedUtc = now
        };

        if (cloneSource != null)
        {
            store.AllowedUserGroupKeys = [.. cloneSource.AllowedUserGroupKeys ?? []];
            store.Checkout = DeepCloneJson(cloneSource.Checkout);
            store.Policies = DeepCloneJson(cloneSource.Policies);
            store.Email = DeepCloneJson(cloneSource.Email);
            store.InvoiceReminders = DeepCloneJson(cloneSource.InvoiceReminders);
            store.AbandonedCheckout = DeepCloneJson(cloneSource.AbandonedCheckout);
            store.Reviews = DeepCloneJson(cloneSource.Reviews);
            store.Returns = DeepCloneJson(cloneSource.Returns);
            store.BackInStock = DeepCloneJson(cloneSource.BackInStock);
            store.Ucp = DeepCloneJson(cloneSource.Ucp);
            store.Ucp.PublicBaseUrl = null; // the address of the other store
        }

        return store;
    }

    public MerchelloStoreDomain CreateDomain(
        Guid storeId,
        Guid? umbracoRootKey,
        string? hostname,
        string? pathPrefix,
        string? culture,
        bool isPrimary)
    {
        var now = DateTime.UtcNow;
        var normalizedHost = string.IsNullOrWhiteSpace(hostname)
            ? null
            : hostname.Trim().ToLowerInvariant().TrimEnd('/');
        if (!string.IsNullOrWhiteSpace(normalizedHost))
        {
            normalizedHost = normalizedHost
                .Replace("https://", string.Empty, StringComparison.OrdinalIgnoreCase)
                .Replace("http://", string.Empty, StringComparison.OrdinalIgnoreCase);
        }

        string? normalizedPrefix = null;
        if (!string.IsNullOrWhiteSpace(pathPrefix))
        {
            normalizedPrefix = "/" + pathPrefix.Trim().Trim('/');
            if (normalizedPrefix == "/")
            {
                normalizedPrefix = null;
            }
        }

        return new MerchelloStoreDomain
        {
            Id = GuidExtensions.NewSequentialGuid,
            StoreId = storeId,
            UmbracoRootKey = umbracoRootKey,
            Hostname = normalizedHost,
            PathPrefix = normalizedPrefix,
            Culture = string.IsNullOrWhiteSpace(culture) ? null : culture.Trim(),
            IsPrimary = isPrimary,
            DateCreatedUtc = now,
            DateUpdatedUtc = now
        };
    }

    public MerchelloStoreProduct CreateStoreProduct(Guid storeId, Guid productRootId) =>
        new()
        {
            StoreId = storeId,
            ProductRootId = productRootId,
            DateCreatedUtc = DateTime.UtcNow
        };

    public MerchelloStoreWarehouse CreateStoreWarehouse(Guid storeId, Guid warehouseId, int sortOrder = 0) =>
        new()
        {
            StoreId = storeId,
            WarehouseId = warehouseId,
            SortOrder = sortOrder,
            DateCreatedUtc = DateTime.UtcNow
        };

    public DocumentTemplate CloneDocumentTemplate(DocumentTemplate source, Guid targetStoreId)
    {
        var now = DateTime.UtcNow;
        return new DocumentTemplate
        {
            Id = GuidExtensions.NewSequentialGuid,
            StoreId = targetStoreId,
            TemplateType = source.TemplateType,
            EntityType = source.EntityType,
            Alias = source.Alias,
            Name = source.Name,
            Description = source.Description,
            ViewPath = source.ViewPath,
            TemplateContent = source.TemplateContent,
            PdfSettings = source.PdfSettings == null ? null : DeepCloneJson(source.PdfSettings),
            OutputFormat = source.OutputFormat,
            IsDefault = source.IsDefault,
            IsEnabled = source.IsEnabled,
            SortOrder = source.SortOrder,
            DateCreated = now,
            DateUpdated = now
        };
    }

    public CustomOrderStatus CloneCustomOrderStatus(CustomOrderStatus source, Guid targetStoreId)
    {
        var now = DateTime.UtcNow;
        return new CustomOrderStatus
        {
            Id = GuidExtensions.NewSequentialGuid,
            StoreId = targetStoreId,
            Alias = source.Alias,
            Name = source.Name,
            ColorHex = source.ColorHex,
            MappedOrderStatus = source.MappedOrderStatus,
            SortOrder = source.SortOrder,
            IsActive = source.IsActive,
            TriggerEmailTopic = source.TriggerEmailTopic,
            TriggerWebhookTopic = source.TriggerWebhookTopic,
            DateCreated = now,
            DateUpdated = now
        };
    }

    public EmailConfiguration CloneEmailConfiguration(EmailConfiguration source, Guid targetStoreId)
    {
        var now = DateTime.UtcNow;
        return new EmailConfiguration
        {
            Id = GuidExtensions.NewSequentialGuid,
            StoreId = targetStoreId,
            Name = source.Name,
            Topic = source.Topic,
            Enabled = source.Enabled,
            TemplatePath = source.TemplatePath,
            ToExpression = source.ToExpression,
            CcExpression = source.CcExpression,
            BccExpression = source.BccExpression,
            FromExpression = source.FromExpression,
            ReplyToExpression = source.ReplyToExpression,
            SubjectExpression = source.SubjectExpression,
            Description = source.Description,
            AttachmentAliases = source.AttachmentAliases.ToList(),
            UseCustomCopy = source.UseCustomCopy,
            HeadingExpression = source.HeadingExpression,
            BodyContent = source.BodyContent,
            CtaLabelExpression = source.CtaLabelExpression,
            CtaUrlExpression = source.CtaUrlExpression,
            FooterCopyExpression = source.FooterCopyExpression,
            IncludeOrderSummary = source.IncludeOrderSummary,
            ExtendedData = new Dictionary<string, object>(source.ExtendedData),
            DateCreated = now,
            DateModified = now
        };
    }

    public ReturnReason CloneReturnReason(ReturnReason source, Guid targetStoreId)
    {
        return new ReturnReason
        {
            Id = GuidExtensions.NewSequentialGuid,
            StoreId = targetStoreId,
            Name = source.Name,
            Description = source.Description,
            RequiresCustomerComment = source.RequiresCustomerComment,
            IsActive = source.IsActive,
            SortOrder = source.SortOrder,
            DateCreated = DateTime.UtcNow
        };
    }

    public List<ReturnReason> CreateDefaultReturnReasons(Guid targetStoreId)
    {
        var now = DateTime.UtcNow;
        return ReturnFactory.DefaultReasonDefinitions
            .Select(d => new ReturnReason
            {
                Id = GuidExtensions.NewSequentialGuid,
                StoreId = targetStoreId,
                Name = d.Name,
                Description = d.Description,
                RequiresCustomerComment = d.RequiresComment,
                IsActive = true,
                SortOrder = d.SortOrder,
                DateCreated = now
            })
            .ToList();
    }

    public static MerchelloStore CreateUnpersisted(
        string storeKey,
        string displayName,
        bool isDefault)
    {
        return new MerchelloStore
        {
            StoreKey = storeKey,
            DisplayName = displayName,
            IsDefault = isDefault,
            IsActive = true,
            IsPersistedInDatabase = false
        };
    }

    public static string NormalizeStoreKey(string? storeKey)
    {
        if (string.IsNullOrWhiteSpace(storeKey))
        {
            return "default";
        }

        var chars = storeKey.Trim().ToLowerInvariant()
            .Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '-')
            .ToArray();
        var cleaned = new string(chars).Trim('-');
        return string.IsNullOrWhiteSpace(cleaned) ? "default" : cleaned[..Math.Min(cleaned.Length, 64)];
    }

    private static T DeepCloneJson<T>(T? source) where T : class, new()
    {
        if (source == null)
        {
            return new T();
        }

        return JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(source)) ?? new T();
    }
}
