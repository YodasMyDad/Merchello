using System.Globalization;
using Merchello.Core.DataSync.Adapters;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.Markets.Dtos;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;

namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// Compares the rows of a file with an existing product and returns only what is different. Nothing is written here, so
/// the preview uses it too.
/// </summary>
internal sealed class ProductImportReader(ProductImportSettings settings)
{
    private const string DefaultCondition = "new";
    private const int StoredDecimals = 4; // Of a cost in the database
    private static readonly HashSet<string> UntrackedMarkers = new(["none", "untracked", "not tracked", "off", "false", "no"], StringComparer.OrdinalIgnoreCase);

    private DataSyncImportOptionsDto Options => settings.Options;
    private bool IsPatch => Options.UpdateMode == DataSyncUpdateMode.PatchNonEmpty;

    public ProductUpdate Read(ProductRoot root, ProductRowGroup group)
    {
        var update = new ProductUpdate(root, group);
        var rows = group.Rows;
        var variantRows = rows.Where(ProductDataSyncProcessor.IsVariantRow).ToList();
        if (variantRows.Count == 0)
        {
            variantRows = [rows[0]];
        }

        ReadTexts(update);
        ReadCollectionsAndTags(update);
        ReadTaxGroup(update, variantRows);
        ReadDigital(update, variantRows);
        ReadImages(update);
        var variants = ReadVariants(update, variantRows);
        ReadExtended(update, variants);
        ReadAvailability(update, variants);
        return update;
    }

    /// <summary>
    /// "none", "untracked" and the like switch tracking off, any other text is the name of the system that tracks the
    /// stock, and a blank cell says nothing.
    /// </summary>
    public static bool? ReadTracker(DataSyncMappedRow row) =>
        row.Get("VariantInventoryTracker") is { } tracker ? !UntrackedMarkers.Contains(tracker) : null;

    /// <param name="recordId">The product or variant that the cells describe.</param>
    private DataSyncRowChanges Changes(DataSyncMappedRow row, Guid recordId) => new(row, settings.Plan, recordId);

    /// <summary>
    /// Product fields are written once per product, usually on its first row.
    /// </summary>
    private DataSyncRowChanges Product(ProductUpdate update, string field) =>
        Changes(
            update.Group.Rows.FirstOrDefault(r => r.Get(field) != null) ??
            update.Group.Rows.FirstOrDefault(r => r.HasColumn(field)) ??
            update.Group.Rows[0],
            update.Root.Id);

    private int? Limit(int maxLength) => settings.TruncatesText ? maxLength : null;

    private void ReadTexts(ProductUpdate update)
    {
        var root = update.Root;
        if (NewValue(Product(update, "Title").Row, "Title", root.RootName) is { } title)
        {
            update.Edit().RootName = DataSyncHelpers.Truncate(title, 500);
        }

        if (NewValue(Product(update, "Type").Row, "Type", root.ProductType?.Name) is { } type)
        {
            update.TypeName = type;
            SetExistingExtendedData(update, ProductDataSyncProcessor.ShopifyTypeKey, type);
        }

        var description = Product(update, "BodyHtml").Text("BodyHtml", ProductExportCells.DescriptionMarkup(root.Description));
        if (description.IsChange)
        {
            update.DescriptionHtml = description.Value ?? string.Empty;
        }

        var vendor = Product(update, "Vendor").Text("Vendor", ProductExportCells.Vendor(root), Limit(150));
        // A product without a vendor is exported with its brand. So a brand of its own is cleared together with the vendor,
        // or it would be back in the next export.
        var followsVendor = string.IsNullOrWhiteSpace(root.ShoppingFeedBrand) ||
                            DataSyncCellComparer.SameText(root.ShoppingFeedBrand, ProductExportCells.Vendor(root)) ||
                            Product(update, "Vendor").TryClearBlank("Vendor", root.ShoppingFeedBrand, "brand");
        if (vendor.IsChange)
        {
            var fields = update.Edit();
            fields.Vendor = vendor.Value;
            fields.ClearVendor = vendor.IsClear;
            fields.ShoppingFeedBrand = followsVendor ? vendor.Value ?? string.Empty : null;
            SetExistingExtendedData(update, ProductExportCells.ShopifyVendorKey, vendor.Value);
        }

        var category = Product(update, "ProductCategory").Text("ProductCategory",
            ProductExportCells.GetExtendedString(root.ExtendedData, ProductExportCells.ShopifyProductCategoryKey));
        if (category.IsChange)
        {
            update.ExtendedData[ProductExportCells.ShopifyProductCategoryKey] = category.Value;
        }

        ReadGoogleCategory(update, category);

        var condition = Product(update, "GoogleCondition").Text("GoogleCondition",
            string.Equals(root.ShoppingFeedCondition, DefaultCondition, StringComparison.OrdinalIgnoreCase) &&
            Product(update, "GoogleCondition").Row.Get("GoogleCondition") == null
                ? null
                : root.ShoppingFeedCondition,
            Limit(20));
        if (condition.IsSet && condition.Value?.Trim().ToLowerInvariant() is not ("new" or "used" or "refurbished"))
        {
            update.Problems.Add(new ProductImportProblem("product_condition_unknown",
                $"'{update.Group.Handle}' keeps its condition, because \"{condition.Value}\" is not new, used or refurbished.",
                Product(update, "GoogleCondition").Row.RowNumber, "GoogleCondition"));
        }
        else if (condition.IsChange && !string.Equals(condition.Value?.Trim(), root.ShoppingFeedCondition, StringComparison.OrdinalIgnoreCase))
        {
            update.Edit().ShoppingFeedCondition = condition.Value ?? DefaultCondition;
        }

        var seoTitle = Product(update, "SeoTitle").Text("SeoTitle", root.PageTitle, Limit(100));
        if (seoTitle.IsChange)
        {
            update.Edit().PageTitle = seoTitle.Value ?? string.Empty;
        }

        var seoDescription = Product(update, "SeoDescription").Text("SeoDescription", root.MetaDescription, Limit(200));
        if (seoDescription.IsChange)
        {
            update.Edit().MetaDescription = seoDescription.Value ?? string.Empty;
        }

        var first = update.Group.Rows[0];
        foreach (var header in first.RawRow.Values.Keys.Where(h => h.Contains("product.metafields.", StringComparison.OrdinalIgnoreCase)))
        {
            var key = $"Shopify:Metafield:{header}";
            var current = ProductExportCells.GetExtendedString(root.ExtendedData, key);
            var cell = first.GetFromColumn(header);
            if (cell != null
                    ? !DataSyncCellComparer.SameText(cell, current)
                    : current != null && settings.Plan.TryClear(header, root.Id, current))
            {
                update.ExtendedData[key] = cell;
            }
        }
    }

    /// <summary>
    /// Shopify files often leave the Google category empty, and then the product category is used for it.
    /// </summary>
    private void ReadGoogleCategory(ProductUpdate update, DataSyncCellChange<string> category)
    {
        var root = update.Root;
        var oldCategory = ProductExportCells.GetExtendedString(root.ExtendedData, ProductExportCells.ShopifyProductCategoryKey);
        var changes = Product(update, "GoogleProductCategory");
        var hasCategory = Product(update, "ProductCategory").Row.Get("ProductCategory") != null;
        if (changes.Row.Get("GoogleProductCategory") == null && hasCategory &&
            (string.IsNullOrWhiteSpace(root.GoogleShoppingFeedCategory) || DataSyncCellComparer.SameText(root.GoogleShoppingFeedCategory, oldCategory)))
        {
            if (category.IsSet)
            {
                update.Edit().GoogleShoppingFeedCategory = DataSyncHelpers.Truncate(category.Value, 1000);
            }

            return;
        }

        var google = changes.Text("GoogleProductCategory", root.GoogleShoppingFeedCategory, Limit(1000));
        if (google.IsChange)
        {
            update.Edit().GoogleShoppingFeedCategory = google.Value ?? string.Empty;
        }
    }

    private void ReadCollectionsAndTags(ProductUpdate update)
    {
        var collections = ProductExportCells.CollectionNames(update.Root);
        if (ReadNames("Collection", string.Join(", ", collections), collections, collections.Concat(settings.CollectionNames)) is { } newCollections)
        {
            update.CollectionNames = newCollections;
            SetExistingExtendedData(update, ProductDataSyncProcessor.ShopifyCollectionKey, newCollections.Count > 0 ? string.Join(", ", newCollections) : null);
        }

        var tags = ProductExportCells.TagNames(update.Root);
        var exportedTags = ProductExportCells.Tags(update.Root);
        if (ReadNames("Tags", exportedTags, tags.Count > 0 ? tags : DataSyncNameList.Parse(exportedTags, []), tags) is { } newTags)
        {
            update.Edit().Tags = newTags;
            SetExistingExtendedData(update, ProductExportCells.ShopifyTagsKey, newTags.Count > 0 ? string.Join(", ", newTags) : null);
        }

        List<string>? ReadNames(string field, string? exported, List<string> current, IEnumerable<string> known)
        {
            var change = Product(update, field).Text(field, exported);
            if (!change.IsChange)
            {
                return null;
            }

            var names = DataSyncNameList.Parse(change.Value, known);
            // A name that a filled cell does not list is lost like any other value
            if (change.IsSet && current.Except(names, StringComparer.OrdinalIgnoreCase).Any() && !Product(update, field).TryClear(field, exported))
            {
                names = [.. current, .. names.Except(current, StringComparer.OrdinalIgnoreCase)];
            }

            return DataSyncNameList.HasSameNames(names, current) ? null : names;
        }
    }

    private void ReadTaxGroup(ProductUpdate update, List<DataSyncMappedRow> variantRows)
    {
        var current = update.Root.TaxGroup ?? settings.TaxGroups.FirstOrDefault(t => t.Id == update.Root.TaxGroupId);
        update.TaxRatePercent = current?.TaxPercentage ?? 0m;
        var code = variantRows.Select(r => r.Get("VariantTaxCode")).FirstOrDefault(c => c != null);
        var named = code == null ? null
            : DataSyncCellComparer.SameText(code, current?.Name) ? current
            : settings.TaxGroups.FirstOrDefault(t => string.Equals(t.Name?.Trim(), code, StringComparison.OrdinalIgnoreCase));

        // The variants share one tax group. A blank cell says nothing, so it neither makes the product taxable nor lets the
        // other rows decide for its variant.
        var cells = variantRows.Select(r => r.GetBool("VariantTaxable")).ToList();
        if (cells.All(c => c == false) && named is not { TaxPercentage: <= 0m })
        {
            // Not taxable also wins from the name of a group with tax, whether or not the product has that group now
            named = null;
            if (update.TaxRatePercent > 0m)
            {
                update.UsesNoTaxGroup = true;
                update.TaxRatePercent = 0m;
            }
        }
        else if (named is { TaxPercentage: <= 0m } && cells.Any(c => c == true))
        {
            update.Problems.Add(new ProductImportProblem("product_tax_unclear",
                $"'{update.Group.Handle}' is taxable in the file, but its tax code \"{code}\" has no tax. The tax code was used. Change it to a group with tax to make the product taxable.",
                variantRows[0].RowNumber, "VariantTaxable"));
        }
        else if (named == null)
        {
            if (cells.Any(c => c == true) && update.TaxRatePercent == 0m)
            {
                named = settings.TaxGroups.FirstOrDefault(t => t.Id == Options.DefaultTaxGroupId && t.TaxPercentage > 0m);
            }
        }

        if (named != null && named.Id != update.Root.TaxGroupId)
        {
            update.Edit().TaxGroupId = named.Id;
            update.TaxRatePercent = named.TaxPercentage;
        }

        update.TaxRatePercent = Options.SourceTaxRatePercent ?? update.TaxRatePercent;
    }

    private static void ReadDigital(ProductUpdate update, List<DataSyncMappedRow> variantRows)
    {
        var root = update.Root;
        var needsShipping = variantRows.Select(r => r.GetBool("VariantRequiresShipping")).ToList();
        if (root.IsDigitalProduct && needsShipping.Any(s => s == true))
        {
            update.Edit().IsDigitalProduct = false;
        }
        else if (!root.IsDigitalProduct && needsShipping.All(s => s == false))
        {
            if (root.ProductOptions.Any(o => o.IsVariant) || root.Products.Count > 1 || ProductDataSyncProcessor.HasIncomingVariantOptions(update.Group.Rows))
            {
                update.Problems.Add(ProductDataSyncProcessor.DigitalProductWithVariants(update.Group.Handle, variantRows[0].RowNumber));
            }
            else
            {
                update.Edit().IsDigitalProduct = true;
            }
        }
    }

    private void ReadImages(ProductUpdate update)
    {
        var rows = update.Group.Rows;
        var current = update.Root.RootImages.Select(r => (Reference: r, Url: settings.ImageUrl(r))).ToList();
        var shown = current.Where(c => !string.IsNullOrWhiteSpace(c.Url)).ToList();
        // Without a number, a picture the product has keeps its place, and a new one goes to the end
        var cells = rows
            .Select((row, index) => (Row: row, Url: row.Get("ImageSrc"), Position: row.GetInt("ImagePosition") ?? CurrentPosition(row.Get("ImageSrc")) ?? 10000 + index))
            .Where(c => c.Url != null)
            .OrderBy(c => c.Position)
            .ToList();
        if (cells.Count == shown.Count && cells.Zip(shown).All(p => IsSameImage(p.First.Url, p.Second.Url)))
        {
            return;
        }

        var listed = cells
            .DistinctBy(c => c.Url, StringComparer.OrdinalIgnoreCase)
            .Select(c => (c.Position, Image: shown.FirstOrDefault(s => IsSameImage(c.Url, s.Url)).Reference is { } reference
                ? new ProductImageSource(reference)
                : new ProductImageSource(null, c.Url, c.Row.RowNumber, c.Row.Get("ImageAltText"))))
            .ToList();
        // Pictures whose file was deleted from the media library are not in the export, so the file cannot leave them out
        var kept = current.Where(c => listed.All(l => l.Image.Reference != c.Reference) && (string.IsNullOrWhiteSpace(c.Url) || !IsRemoved(c.Reference, c.Url))).ToList();
        List<ProductImageSource> images = IsPatch
            ? [.. current.Select(c => new ProductImageSource(c.Reference)), .. listed.Select(l => l.Image).Where(i => i.Reference == null)]
            : [.. listed.Select(l => l.Image)];
        foreach (var image in IsPatch ? [] : kept)
        {
            // A picture that stays goes back behind the one it followed
            var before = current.TakeWhile(c => c.Reference != image.Reference).Select(c => c.Reference).ToHashSet();
            images.Insert(images.FindLastIndex(i => i.Reference != null && before.Contains(i.Reference)) + 1, new ProductImageSource(image.Reference));
        }

        update.Images = images.Select(i => i.Reference).SequenceEqual(update.Root.RootImages) ? null : images;

        int? CurrentPosition(string? url) =>
            shown.FindIndex(s => IsSameImage(url, s.Url)) is var index && index >= 0 ? index + 1 : null;

        bool IsRemoved(string reference, string? url)
        {
            // Files number the pictures, so a blank cell means the picture with that number, or all of them when no row has a picture
            var position = shown.FindIndex(s => s.Reference == reference) + 1;
            var blankRow = rows.FirstOrDefault(r => r.IsBlank("ImageSrc") && r.GetInt("ImagePosition") == position) ??
                           (cells.Count == 0 && !settings.IsOwnFile ? rows.FirstOrDefault(r => r.IsBlank("ImageSrc")) : null);
            if (blankRow != null)
            {
                return Changes(blankRow, update.Root.Id).TryClearBlank("ImageSrc", url, reference);
            }

            // A row left out of our own export changes nothing. A file of another system lists every picture it has.
            return !settings.IsOwnFile && cells.Count > 0 &&
                   settings.Plan.TryRemove(DataSyncRemovalKind.Picture, update.Root.Id, url, reference);
        }
    }

    private bool IsSameImage(string? cell, string? url)
    {
        return string.Equals(cell, url, StringComparison.OrdinalIgnoreCase) ||
               // The file may come from the same shop on another domain
               (MediaPath(cell) is { } path && string.Equals(path, MediaPath(url), StringComparison.OrdinalIgnoreCase)) ||
               settings.IsImportedImage(url, cell);

        static string? MediaPath(string? value)
        {
            var path = Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? uri.AbsolutePath
                : value?.Split('?')[0];
            return path?.StartsWith("/media/", StringComparison.OrdinalIgnoreCase) == true ? Uri.UnescapeDataString(path) : null;
        }
    }

    private ProductOptionReader ReadVariants(ProductUpdate update, List<DataSyncMappedRow> variantRows)
    {
        var root = update.Root;
        var options = new ProductOptionReader(root, update.Group.Rows, variantRows, settings.NormalizeOptionValue);
        if (options.NewOptionNames.Count > 0)
        {
            var fits = root.ProductOptions.Count(o => o.IsVariant) + options.NewOptionNames.Count <= ProductExportCells.MaxOptions;
            var placement = !IsPatch && fits ? options.PlaceRows(variantRows) : null;
            var removed = placement?.RemovedVariants ?? [];
            var hasReservations = removed.Any(p => p.ProductWarehouses.Any(w => w.ReservedStock > 0));
            if (placement != null && !hasReservations &&
                settings.Plan.TryRemoveAll(DataSyncRemovalKind.Variant, removed.Select(p => ((object)p.Id, p.Sku))))
            {
                update.Placement = placement;
            }
            else
            {
                update.Problems.Add(new ProductImportProblem("product_option_not_added",
                    $"'{update.Group.Handle}' does not have the option '{string.Join("', '", options.NewOptionNames)}'. " +
                    (IsPatch ? "This import does not add options, so add it in the backoffice and import the file again."
                        : !fits ? $"A product can have {ProductExportCells.MaxOptions} options at most."
                        : $"Adding it would remove {removed.Count} variant(s), because no row has their SKU: {string.Join(", ", removed.Take(5).Select(Label))}{(removed.Count > 5 ? ", ..." : "")}. " +
                          (hasReservations
                              ? "Some of them are reserved for orders. Put their SKU in the row that they go on as."
                              : "That only happens after confirmation. To keep a variant with its stock, price lists and settings, put its SKU in the row that it goes on as.")),
                    update.Group.Rows[0].RowNumber, "Option1Name"));
            }
        }

        foreach (var row in variantRows)
        {
            var assignment = update.Placement?.Rows.GetValueOrDefault(row);
            var variant = update.Placement == null
                ? options.Matches.GetValueOrDefault(row)
                : root.Products.FirstOrDefault(p => p.Id == assignment?.VariantId);
            if (variant != null)
            {
                update.Variants.Add(ReadVariant(update, row, variant));
            }
            else if (update.Placement == null ? options.IsNewVariant(row) : assignment != null)
            {
                update.NewVariantRows.Add(row);
            }
            else if (ProductDataSyncProcessor.IsVariantRow(row))
            {
                update.Problems.Add(new ProductImportProblem("variant_not_matched",
                    $"Could not match variant row {row.RowNumber} (SKU '{row.Get("VariantSku")}') on product '{update.Group.Handle}'.",
                    row.RowNumber, "VariantSku"));
            }
        }

        if (update.Placement != null)
        {
            update.Options = update.Placement.Options;
        }
        else if (options.HasChanges(update.NewVariantRows))
        {
            update.Options = options.BuildOptions(update.NewVariantRows, addsOptions: false);
        }

        return options;
    }

    private static void ReadExtended(ProductUpdate update, ProductOptionReader reader)
    {
        var rows = update.Group.Rows;
        var options = update.Options ?? reader.BuildOptions([], addsOptions: false);
        var hasAddonChanges = ProductExtendedReader.ApplyAddonOptions(options, rows, update.Problems);
        if (ProductExtendedReader.ApplyOptionTypes(options, rows, update.Problems) || hasAddonChanges)
        {
            update.Options = options;
        }

        var isDigital = update.Fields?.IsDigitalProduct ?? update.Root.IsDigitalProduct;
        foreach (var (key, value) in ProductExtendedReader.ReadExtendedData(update.Root.ExtendedData, isDigital, rows, update.Problems))
        {
            update.ExtendedData[key] = value;
        }
    }

    private void ReadAvailability(ProductUpdate update, ProductOptionReader options)
    {
        var root = update.Root;
        var status = ProductDataSyncProcessor.ParseProductStatus(Product(update, "Status").Row.Get("Status")) is { } cell && cell != root.Status
            ? cell
            : (ProductStatus?)null;
        if (status.HasValue && HasStatusOfVariants(update.Group.Rows))
        {
            update.Problems.Add(new ProductImportProblem("product_status_not_used",
                $"'{update.Group.Handle}' keeps the status {root.Status}. The file is from an earlier release, which wrote in this column whether a variant can be bought, not the status of the product. " +
                "Change the status in the backoffice or in a new export.",
                Product(update, "Status").Row.RowNumber, "Status"));
            status = null;
        }

        if (status.HasValue)
        {
            update.Edit().Status = status;
        }

        var isActive = (status ?? root.Status) == ProductStatus.Active;
        var cells = update.Group.Rows.Select(r => r.GetBool("Published")).Where(p => p.HasValue).ToList();
        var published = cells.FirstOrDefault();
        update.NewVariantsAreAvailable = isActive && (published ?? root.Products.Any(p => p.AvailableForPurchase));

        // Compared with the status after this import. With the old status, "Published" would only count at the second import.
        if (status == ProductStatus.Active &&
            update.Variants.Any(v => v.Variant.AvailableForPurchase && (cells.Count > 1 ? v.Row.GetBool("Published") : published) == false))
        {
            update.Problems.Add(new ProductImportProblem("product_published_unclear",
                $"'{update.Group.Handle}' becomes active, but nobody can buy it or a variant of it, because \"Published\" is still false. Change \"Published\" to true as well to sell it.",
                Product(update, "Published").Row.RowNumber, "Published"));
        }

        if (cells.Count > 1)
        {
            // The file has a value for each variant. A blank one says nothing, and neither does the value an export writes.
            foreach (var variant in update.Variants)
            {
                if (variant.Row.GetBool("Published") is { } isAvailable &&
                    isAvailable != (isActive && variant.Variant.AvailableForPurchase))
                {
                    SetAvailable(variant, isAvailable);
                }
            }
        }
        else if (published.HasValue && published.Value != (isActive && root.Products.Any(p => p.AvailableForPurchase)))
        {
            foreach (var variant in update.Variants)
            {
                SetAvailable(variant, published.Value);
            }

            if (!published.Value)
            {
                update.UnlistedVariants = Unlisted();
                return;
            }
        }

        // A file of another system lists every variant it has. Rows left out of our own export are just not changed.
        if (!settings.IsOwnFile && !settings.IsPartialFile && options.HasOptions &&
            !update.Problems.Any(p => p.Code is "variant_not_matched" or "product_option_not_added"))
        {
            update.UnlistedVariants = Unlisted().Where(p => settings.Plan.TryRemove(DataSyncRemovalKind.Variant, p.Id, p.Sku)).ToList();
        }

        List<Product> Unlisted() =>
            root.Products
                .Where(p => (p.AvailableForPurchase || p.CanPurchase) && update.Variants.All(v => v.Variant.Id != p.Id))
                .Except(update.Placement?.RemovedVariants ?? [])
                .ToList();

        void SetAvailable(ProductVariantUpdate variant, bool isAvailable)
        {
            if (variant.Variant.AvailableForPurchase != isAvailable && (isActive || !isAvailable))
            {
                variant.Edit().AvailableForPurchase = isAvailable;
                variant.Edit().CanPurchase = isAvailable;
            }
        }
    }

    /// <summary>
    /// True when each status is what the older product sync made of the "Published" cell next to it.
    /// </summary>
    private static bool HasStatusOfVariants(IReadOnlyList<DataSyncMappedRow> rows) =>
        ProductExportCells.IsOldProductSyncFile(rows) &&
        rows.Where(r => r.Get("Status") != null).All(r => r.GetBool("Published") is { } isAvailable &&
            ProductDataSyncProcessor.ParseProductStatus(r.Get("Status")) == (isAvailable ? ProductStatus.Active : ProductStatus.Draft));

    private ProductVariantUpdate ReadVariant(ProductUpdate product, DataSyncMappedRow row, Product variant)
    {
        var update = new ProductVariantUpdate(row, variant);
        var changes = Changes(row, variant.Id);

        if (NewValue(row, "VariantSku", variant.Sku) is { } sku)
        {
            update.Edit().Sku = DataSyncHelpers.Truncate(sku, 150);
        }

        var barcode = changes.Text("VariantBarcode", variant.Gtin, Limit(150), _ => Barcode(row, variant.Gtin));
        if (barcode.IsChange)
        {
            update.Edit().Gtin = barcode.Value ?? string.Empty;
        }

        var hsCode = changes.Text("HsCode", variant.HsCode, Limit(10));
        if (hsCode.IsChange)
        {
            update.Edit().HsCode = hsCode.Value ?? string.Empty;
        }

        if (!HasCalculatedCost(variant))
        {
            var cost = changes.Number("CostPerItem", variant.CostOfGoods > 0m ? variant.CostOfGoods : null, exportedDecimals: 2);
            var newCost = Math.Round(cost.Value ?? 0m, StoredDecimals, MidpointRounding.AwayFromZero);
            if (cost.IsChange && newCost != variant.CostOfGoods)
            {
                update.Edit().CostOfGoods = newCost;
            }
        }
        else if (row.GetDecimal("CostPerItem") is { } cell && Math.Round(cell, 2) != Math.Round(variant.CostOfGoods, 2))
        {
            product.Problems.Add(new ProductImportProblem("bundle_cost_calculated",
                $"{Label(variant)}: the cost of this bundle is the sum of its parts, so the cost in the file was not used. Change the cost of the parts instead.",
                row.RowNumber, "CostPerItem"));
        }

        ReadPrice(update, changes, product);
        ReadPackage(product.Root, update, changes);
        ReadVariantImage(product.Root, update, changes);
        update.Stock = ReadStock(product, row, variant);
        ReadMarketPrices(product, update);
        return update;
    }

    /// <summary>
    /// The stored cost follows the parts (see BundleCostRollup). Writing the cell would only last until a part changes.
    /// </summary>
    private static bool HasCalculatedCost(Product variant) =>
        variant.IsBundle &&
        variant.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents &&
        variant.BundleComponents.Any(c => !c.IsOptional && c.Quantity > 0);

    private void ReadPrice(ProductVariantUpdate update, DataSyncRowChanges changes, ProductUpdate product)
    {
        var price = ProductPriceReader.Read(
            changes,
            ProductPrice.From(update.Variant),
            settings.UtcNow,
            Options.TaxPriceMode == DataSyncTaxPriceMode.GrossIncludingTax && product.TaxRatePercent > 0m
                ? value => settings.ToNetPrice(value, product.TaxRatePercent)
                : null,
            value => settings.Round(value, null),
            out var problem);
        price?.ApplyTo(update.Edit());
        if (problem != null)
        {
            product.Problems.Add(problem with { Message = $"{Label(update.Variant)}: {problem.Message}" });
        }
    }

    /// <summary>
    /// The one barcode of the row's cell, which can list several in Shopify's current files.
    /// </summary>
    internal static string? Barcode(DataSyncMappedRow row, string? current = null) =>
        ShopifyProductHeaders.Barcode(row.Get("VariantBarcode"), row.GetSourceColumn("VariantBarcode"), current);

    /// <summary>
    /// Shopify's grams column is in grams whatever its unit column says: that unit is only how the shop shows the weight.
    /// The unit column counts for a weight column that does not name its unit.
    /// </summary>
    internal static string? WeightUnit(DataSyncMappedRow row) =>
        row.GetSourceColumn("VariantGrams") is { } header &&
        header.Contains("gram", StringComparison.OrdinalIgnoreCase) &&
        !header.Contains("kilogram", StringComparison.OrdinalIgnoreCase)
            ? "g"
            : row.Get("VariantWeightUnit");

    private static void ReadPackage(ProductRoot root, ProductVariantUpdate update, DataSyncRowChanges changes)
    {
        var row = changes.Row;
        var current = ProductExportCells.Package(root, update.Variant);
        var unit = WeightUnit(row);
        var weight = row.GetDecimal("VariantGrams") switch
        {
            // Exports write 0 when there is no weight
            <= 0m => default,
            { } cell when current != null && unit is null or "g" && cell == Math.Round(current!.Weight * 1000m, 2) => default,
            _ => changes.Number("VariantGrams", current is { Weight: > 0m } ? current.Weight : null, convert: w => DataSyncHelpers.ConvertWeightToKg(w, unit))
        };
        var packages = DataSyncPackageChanges.Apply(
            update.Variant.PackageConfigurations.Select(ToDto).ToList(),
            root.DefaultPackageConfigurations.Select(ToDto).ToList(),
            weight,
            Dimension("VariantPackedLength", current?.LengthCm),
            Dimension("VariantPackedWidth", current?.WidthCm),
            Dimension("VariantPackedHeight", current?.HeightCm));
        if (packages != null)
        {
            update.Edit().PackageConfigurations = packages;
        }

        DataSyncCellChange<decimal?> Dimension(string field, decimal? currentCm) =>
            row.GetDecimal(field) <= 0m
                ? default
                : changes.Number(field, currentCm, convert: v => DataSyncHelpers.ConvertDimensionToCm(v, row.Get("VariantPackedDimensionUnit")) ?? 0m);

        static ProductPackageDto ToDto(ProductPackage package) => new()
        {
            Weight = package.Weight,
            LengthCm = package.LengthCm,
            WidthCm = package.WidthCm,
            HeightCm = package.HeightCm
        };
    }

    private void ReadVariantImage(ProductRoot root, ProductVariantUpdate update, DataSyncRowChanges changes)
    {
        var row = changes.Row;
        var current = update.Variant.Images.Count > 0 ? settings.ImageUrl(update.Variant.Images[0]) : null;
        var cell = row.Get("VariantImage");
        if (cell == null)
        {
            // The export only shows the first picture. When all of them stayed but that one, the next one would take its place.
            update.RemovedImages.AddRange(update.Variant.Images.Where(i => !string.IsNullOrWhiteSpace(current) && changes.TryClearBlank("VariantImage", i, i)));
        }
        else if (!IsSameImage(cell, current))
        {
            var known = update.Variant.Images.Concat(root.RootImages).FirstOrDefault(i => IsSameImage(cell, settings.ImageUrl(i)));
            update.FirstImage = known != null ? new ProductImageSource(known) : new ProductImageSource(null, cell, row.RowNumber);
        }
    }

    /// <summary>
    /// "Variant Inventory Qty" is the stock on hand in all warehouses together, including what is reserved for orders.
    /// </summary>
    private ProductStockUpdate? ReadStock(ProductUpdate product, DataSyncMappedRow row, Product variant)
    {
        var stockRows = ProductExportCells.StockRows(variant, settings.AllowedWarehouseIds);
        var isTracked = stockRows.Any(w => w.TrackStock);
        var tracker = ReadTracker(row);
        var trackStock = stockRows.Count > 0 && tracker != isTracked ? tracker : null;

        var onHand = stockRows.Sum(w => settings.OnHandAtStart.GetValueOrDefault((variant.Id, w.WarehouseId), w.Stock));
        var exported = row.GetInt("ExportedOnHand") ??
                       DataSyncMappedRow.ToInt(row.GetFromColumn(ProductExportCells.OnHandHeader));
        var quantity = row.GetInt("VariantInventoryQty");
        // Shopify writes 0 for items it does not track, which says nothing about our stock
        var isMeaningless = quantity <= 0 && exported == null && isTracked && tracker != true && row.HasColumn("VariantInventoryTracker");
        // The shop has the edited figure already when the file was imported before
        if (quantity == (exported ?? onHand) || quantity == onHand || isMeaningless)
        {
            quantity = null;
        }

        if (quantity.HasValue && stockRows.Count > 1)
        {
            product.Problems.Add(new ProductImportProblem("product_stock_in_several_warehouses",
                $"{Label(variant)}: the stock is spread over {stockRows.Count} warehouses, so the new total of {quantity} was not saved. Use the Inventory import, which has a row for each warehouse.",
                row.RowNumber, "VariantInventoryQty"));
            quantity = null;
        }

        return quantity == null && trackStock == null
            ? null
            : new ProductStockUpdate(
                stockRows.Count == 1 ? stockRows[0].WarehouseId : null,
                quantity.HasValue ? Math.Max(0, quantity.Value) : null,
                exported,
                onHand,
                // A blank tracker column on a variant without stock keeps it untracked
                stockRows.Count == 0 && row.HasColumn("VariantInventoryTracker") ? tracker ?? false : trackStock,
                stockRows.Select(w => w.WarehouseId).ToList());
    }

    private void ReadMarketPrices(ProductUpdate product, ProductVariantUpdate update)
    {
        foreach (var column in settings.MarketPriceColumns)
        {
            var row = update.Row;
            var current = settings.MarketPrices.GetValueOrDefault((column.PriceListId, update.Variant.Id));
            var price = DataSyncNumberParser.Parse(row.GetFromColumn(column.PriceHeader)).Value is { } cell and >= 0m
                ? settings.Round(cell, column.CurrencyCode)
                : current?.Price;
            if (price == null)
            {
                continue;
            }

            var compareAt = current?.CompareAtPrice;
            if (column.CompareAtHeader != null)
            {
                if (DataSyncNumberParser.Parse(row.GetFromColumn(column.CompareAtHeader)).Value is { } compareCell)
                {
                    var incoming = settings.Round(compareCell, column.CurrencyCode);
                    // Shops write 0 or the price itself when there is no compare-at price
                    compareAt = incoming == compareAt || (incoming > 0m && incoming != price) ? incoming : null;
                }
                else if (compareAt.HasValue && row.HasRawColumn(column.CompareAtHeader) && row.GetFromColumn(column.CompareAtHeader) == null &&
                         settings.Plan.TryClear(column.CompareAtHeader, update.Variant.Id, Text(compareAt.Value), column.PriceListId))
                {
                    compareAt = null;
                }
            }

            if (current == null || current.Price != price || current.CompareAtPrice != compareAt)
            {
                // Nothing in the file says that the compare-at price has to go, so it is kept and the merchant is told
                if (compareAt <= price)
                {
                    product.Problems.Add(new ProductImportProblem("market_compare_at_price_not_higher",
                        $"{Label(update.Variant)}: the compare-at price {Text(compareAt.Value)} is not higher than the \"{column.PriceHeader}\" price {Text(price.Value)}, so shoppers do not see a reduction. " +
                        "Both prices were saved. Correct the compare-at price, or enter 0 to remove it.",
                        row.RowNumber, column.CompareAtHeader ?? column.PriceHeader));
                }

                update.MarketPrices.Add(new ProductMarketPriceUpdate(column.PriceListId, new UpsertPriceListEntryDto
                {
                    ProductId = update.Variant.Id,
                    CurrencyCode = column.CurrencyCode,
                    Price = price.Value,
                    CompareAtPrice = compareAt,
                    MinQuantity = 1,
                    PricesIncludeTax = current?.PricesIncludeTax
                }));
            }
        }
    }

    /// <summary>
    /// For values a product cannot do without: a blank cell never clears them.
    /// </summary>
    private static string? NewValue(DataSyncMappedRow row, string field, string? current) =>
        row.Get(field) is { } value && !DataSyncCellComparer.SameText(value, current) && !row.IsWithoutApostropheOf(field, current) ? value : null;

    private static string Text(decimal value) => value.ToString("0.00##", CultureInfo.InvariantCulture);

    private static void SetExistingExtendedData(ProductUpdate update, string key, string? value)
    {
        if (update.Root.ExtendedData.ContainsKey(key))
        {
            update.ExtendedData[key] = value;
        }
    }

    private static string Label(Product variant) => $"Variant '{variant.Sku ?? variant.Name ?? variant.Id.ToString()}'";
}
