using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Discounts.Models;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Email.Models;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.Localization.Models;
using Merchello.Core.Markets.Models;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Suppliers.Models;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Warehouses.Models;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Merchello.Core.Mcp.Proposals;

/// <summary>
/// Checks that every value of a proposal can be stored as it is shown. SQL Server refuses text that is too long and
/// rounds extra decimals, and SQLite does neither, so the limits come from the database model and are the same on both.
/// </summary>
internal static partial class McpProposalValueChecker
{
    private const string EmailThemePath = "email.theme";

    private static readonly Dictionary<McpActionKind, McpProposalStorage[]> Storage = new()
    {
        [McpActionKind.ManageMarket] = [new("", typeof(Market)), new("countryCodes", null, "countryCodes")],
        [McpActionKind.ManagePriceList] =
        [
            new("", typeof(PriceList)),
            new("assignments", typeof(PriceListAssignment)),
            new("entries", typeof(PriceListEntry))
        ],
        [McpActionKind.BulkCatalogUpdate] = [new("variants", typeof(Product)), new("products", typeof(ProductRoot))],
        [McpActionKind.Discount] =
        [
            new("", typeof(Discount)),
            new("buyXGetYConfig", null),
            new("freeShippingConfig", null)
        ],
        [McpActionKind.CreateDraftOrder] =
        [
            new("", typeof(DraftOrder)),
            new("lineItems", typeof(DraftOrderLineItem)),
            new("lineItems.unitPriceCurrencyCode", typeof(DraftOrder), nameof(DraftOrder.CurrencyCode)),
            .. AddressOf("billingAddress", typeof(DraftOrder)),
            .. AddressOf("shippingAddress", typeof(DraftOrder))
        ],
        [McpActionKind.CreateManualOrder] =
        [
            new("customItems", typeof(LineItem)),
            new("customItems.price", typeof(LineItem), nameof(LineItem.Amount)),
            .. AddressOf("billingAddress", typeof(Invoice)),
            .. AddressOf("shippingAddress", typeof(Invoice))
        ],
        [McpActionKind.CreateProduct] =
        [
            new("", typeof(Product)),
            new("", typeof(ProductRoot)),
            new("rootName", typeof(Product), nameof(Product.Name)),
            new("variantName", typeof(Product), nameof(Product.Name)),
            new("taxGroupName", null, "taxGroupName"),
            new("productTypeName", null, "productTypeName"),
            new("digitalDeliveryMethod", null, "digitalDeliveryMethod"),
            new("options", null),
            new("options.values", null),
            new("variants", typeof(Product))
        ],
        [McpActionKind.EmailConfiguration] = [new("", typeof(EmailConfiguration))],
        [McpActionKind.IssueGiftCard] = [new("", typeof(GiftCard))],
        [McpActionKind.ManageCollection] = [new("", typeof(ProductCollection))],
        [McpActionKind.ManageFilterGroup] = [new("", typeof(ProductFilterGroup)), new("filters", typeof(ProductFilter))],
        [McpActionKind.ManageProductType] = [new("", typeof(ProductType))],
        [McpActionKind.ProductBundle] = [new("components", typeof(ProductBundleComponent))],
        [McpActionKind.ProductTranslation] =
        [
            new("", typeof(ProductRootTranslation)),
            new("optionTranslations", typeof(ProductOptionTranslation)),
            new("optionValueTranslations", typeof(ProductOptionValueTranslation))
        ],
        [McpActionKind.ProviderHandoff] =
        [
            new("category", null, "category"),
            new("alias", null, "alias"),
            new("displayName", null, "displayName"),
            new("configuration", null)
        ],
        [McpActionKind.AddOrderNote] = [new("text", null, "text")],
        [McpActionKind.StoreSetup] =
        [
            new("", typeof(MerchelloStore)),
            new("storeMode", null, "storeMode"),
            new("taxGroup", typeof(TaxGroup)),
            new("warehouse", typeof(Warehouse)),
            new("warehouse.supplierName", typeof(Supplier), nameof(Supplier.Name)),
            new("warehouse.addressOne", null, "addressOne"),
            new("warehouse.townCity", null, "townCity"),
            new("warehouse.regionCode", null, "regionCode"),
            new("warehouse.postalCode", null, "postalCode"),
            new("warehouse.countryCode", null, "countryCode"),
            new("warehouse.shipsTo", null, "shipsTo"),
            new("warehouse.shippingOptions", typeof(ShippingOption)),
            new("warehouse.shippingOptions.cost", typeof(ShippingOption), nameof(ShippingOption.FixedCost))
        ],
        [McpActionKind.TaxSetup] =
        [
            new("taxGroups", typeof(TaxGroup)),
            new("taxGroups.rates", typeof(TaxGroupRate)),
            new("shippingTaxOverrides", typeof(ShippingTaxOverride)),
            new("shippingTaxOverrides.shippingTaxGroupName", typeof(TaxGroup), nameof(TaxGroup.Name)),
            new("manualProviderSettings", null)
        ],
        [McpActionKind.UpdateProduct] =
        [
            new("rootUpdates", typeof(ProductRoot)),
            new("rootUpdates.rootName", typeof(Product), nameof(Product.Name)),
            new("variantUpdates", typeof(Product))
        ],
        [McpActionKind.UpdateStoreSettings] =
        [
            new("store", typeof(MerchelloStore)),
            new("store", typeof(MerchelloStore), "Store*"),
            new("policies", null),
            new("checkout", null),
            new("checkout.orderTerms", null),
            new("email", null),
            new("email.defaultFromAddress", null, "defaultFromAddress", 254),
            new("email.defaultFromName", null, "defaultFromName", 200),
            new(EmailThemePath, null),
            new($"{EmailThemePath}.fontFamily", null, "fontFamily", 200),
            new("invoiceReminders", null),
            new("abandonedCheckout", null)
        ],
        [McpActionKind.UpsellRule] = [new("", typeof(UpsellRule)), new("triggerRules", null), new("recommendationRules", null)],
        [McpActionKind.WarehouseAndShippingSetup] =
        [
            new("supplier", typeof(Supplier)),
            new("warehouse", typeof(Warehouse)),
            new("warehouse.address", null),
            new("serviceRegions", null),
            new("shippingOptions", typeof(ShippingOption)),
            new("shippingOptions.costs", null),
            new("shippingOptions.weightTiers", null),
            new("shippingOptions.postcodeRules", null)
        ]
    };

    /// <summary>
    /// Returns what is wrong with the first value that cannot be stored as it is shown, or <see langword="null"/>.
    /// </summary>
    public static string? FindProblem(McpActionKind kind, JsonObject payload, McpProposalState state, IModel model)
    {
        return CheckObject(payload, state.Current, string.Empty);

        string? CheckObject(JsonObject source, JsonObject? current, string path)
        {
            foreach (var (name, value) in source)
            {
                var childPath = path.Length == 0 ? name : $"{path}.{name}";
                if (state.DictionaryPaths.Contains(childPath))
                {
                    continue;
                }

                var problem = Check(value, McpProposalJson.GetProperty(current, name), childPath);
                if (problem != null)
                {
                    return problem;
                }
            }

            return null;
        }

        string? Check(JsonNode? value, JsonNode? current, string path)
        {
            switch (value)
            {
                case JsonObject { Count: 0 } when current is null:
                    return $"{path} has no fields. Leave it out, or send its values.";
                case JsonObject child:
                    return CheckObject(child, current as JsonObject, path);
                case JsonArray items:
                    var currentItems = current as JsonArray;
                    for (var i = 0; i < items.Count; i++)
                    {
                        var problem = Check(items[i], currentItems != null && i < currentItems.Count ? currentItems[i] : null, $"{path}[{i}]");
                        if (problem != null)
                        {
                            return problem;
                        }
                    }

                    return null;
                case JsonValue scalar:
                    return FindLimits(kind, IndexRegex().Replace(path, string.Empty), model)
                        .Select(limit => limit.Check(path, scalar))
                        .FirstOrDefault(problem => problem != null);
                default:
                    return null;
            }
        }
    }

    /// <summary>
    /// Whether it is known where the value at this path is stored. A test requires it of every field of every action.
    /// </summary>
    internal static bool IsKnown(McpActionKind kind, string path, IModel model) =>
        StorageOf(kind, path).Any(s => s.Storage.Entity == null || FindProperty(model, s.Storage.Entity, s.Column) != null);

    /// <summary>
    /// Refuses an amount with more decimals than its currency has. The services round it, so another amount would be
    /// stored than the reviewer sees.
    /// </summary>
    public static string? FindCurrencyProblem(string path, decimal amount, string currencyCode, ICurrencyService currencyService)
    {
        var rounded = currencyService.Round(amount, currencyCode);
        return rounded == amount
            ? null
            : $"{path} {Text(amount)} has more decimals than the currency {currencyCode} has. It would be stored as {Text(rounded)}. " +
              $"Send an amount with at most {currencyService.GetDecimalPlaces(currencyCode)} decimals.";
    }

    private static IEnumerable<Limit> FindLimits(McpActionKind kind, string path, IModel model)
    {
        foreach (var (storage, column) in StorageOf(kind, path))
        {
            if (storage.MaxLength.HasValue)
            {
                yield return new Limit(storage.MaxLength, null, null);
            }

            if (storage.Entity != null && FindProperty(model, storage.Entity, column) is { } property)
            {
                yield return new Limit(
                    property.ClrType == typeof(string) ? property.GetMaxLength() : null,
                    property.GetPrecision(),
                    property.GetScale());
            }
        }
    }

    private static IEnumerable<(McpProposalStorage Storage, string Column)> StorageOf(McpActionKind kind, string path) =>
        Storage.GetValueOrDefault(kind, [])
            .Select(s => (s, s.FindColumn(path)))
            .Where(s => s.Item2 != null)
            .Select(s => (s.s, s.Item2!));

    private static IProperty? FindProperty(IModel model, Type entity, string column)
    {
        var type = model.FindEntityType(entity);
        var parts = column.Split('.');
        foreach (var part in parts[..^1])
        {
            type = type?.GetNavigations().FirstOrDefault(n => n.Name.Equals(part, StringComparison.OrdinalIgnoreCase))?.TargetEntityType;
        }

        return type?.GetProperties().FirstOrDefault(p => p.Name.Equals(parts[^1], StringComparison.OrdinalIgnoreCase));
    }

    private static McpProposalStorage[] AddressOf(string path, Type entity) =>
    [
        new(path, entity, $"{path}.*"),
        new($"{path}.countyState", entity, $"{path}.CountyState.Name"),
        new($"{path}.regionCode", entity, $"{path}.CountyState.RegionCode")
    ];

    private static string Text(decimal number) => number.ToString("0.############################", CultureInfo.InvariantCulture);

    [GeneratedRegex(@"\[\d+\]", RegexOptions.CultureInvariant)]
    private static partial Regex IndexRegex();

    private sealed record Limit(int? MaxLength, int? Precision, int? Scale)
    {
        public string? Check(string path, JsonValue value)
        {
            if (value.GetValueKind() == JsonValueKind.String)
            {
                var length = value.ToString().Length;
                return length > MaxLength
                    ? $"{path} is {length} characters long. The limit is {MaxLength}. Send a shorter text."
                    : null;
            }

            if (Precision == null || Scale == null || value.GetValueKind() != JsonValueKind.Number)
            {
                return null;
            }

            if (!decimal.TryParse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ||
                Math.Abs(decimal.Truncate(number)) >= (decimal)Math.Pow(10, Precision.Value - Scale.Value))
            {
                return $"{path} is too large. The limit is {Precision - Scale} digits before the decimal point.";
            }

            var rounded = Math.Round(number, Scale.Value, MidpointRounding.AwayFromZero);
            return rounded == number
                ? null
                : $"{path} {Text(number)} has too many decimals, so it would be stored as {Text(rounded)}. The limit is {Scale} decimals.";
        }
    }
}
