using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Models;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Fulfilment.Providers.SupplierDirect;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Models;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Warehouses.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Merchello.Tests.Mcp.Review;

/// <summary>
/// At least one proposal of every kind. A change of an existing record sends only a part of the fields, so that a
/// handler that resets the others is found.
/// <para>
/// A "(control)" never had a hidden change: the handler applied what it listed before the review was made complete, so no
/// fix can be taken out that would make it fail. It fails only when the list or the guard itself loses something.
/// </para>
/// </summary>
internal static class McpProposalScenarios
{
    public static readonly IReadOnlyList<McpProposalScenario> All =
    [
        new("store setup", McpActionKind.StoreSetup, async host =>
        {
            await EnsureStoreRowAsync(host);
            return new
            {
                storeMode = "advanced",
                storeName = Unique("Reviewed Store"),
                storeCurrencyCode = await PossibleCurrencyAsync(host),
                defaultShippingCountry = "GB",
                storeEmail = "owner@example.com",
                taxGroupName = "Setup tax",
                taxRate = 20,
                warehouseName = "Setup location",
                shippingRegionMode = "domestic"
            };
        }),
        new("store settings", McpActionKind.UpdateStoreSettings, async host =>
        {
            await EnsureStoreRowAsync(host);
            return new
            {
                store = new { phone = "+44 20 7946 0000", lowStockThreshold = 9 },
                checkout = new { logoMaxWidth = 210, orderTerms = new { showCheckbox = true } },
                email = new { theme = new { primaryColor = "#123456" } },
                abandonedCheckout = new { firstEmailDelayHours = 3 }
            };
        }) { ReachesListedValues = true },
        new("tax groups and a shipping override", McpActionKind.TaxSetup, async host =>
        {
            var name = Unique("Reduced tax");
            var shippingName = Unique("Shipping tax");
            await host.ChangeAsync(McpActionKind.TaxSetup, new
            {
                taxGroups = new object[]
                {
                    new { name, taxPercentage = 5m, rates = new[] { new { countryCode = "IE", taxPercentage = 9m } } },
                    new { name = shippingName, taxPercentage = 8m }
                }
            });
            var shippingId = await host.QueryAsync(db => db.TaxGroups.Where(g => g.Name == shippingName).Select(g => g.Id).SingleAsync());
            var id = await host.QueryAsync(db => db.TaxGroups.Where(g => g.Name == name).Select(g => g.Id).SingleAsync());
            return new
            {
                taxGroups = new object[] { new { id, taxPercentage = 6m }, new { name = Unique("New tax"), taxPercentage = 21m } },
                shippingTaxOverrides = new[] { new { countryCode = "DE", shippingTaxGroupId = id } },
                manualProviderSettings = new { activateManualProvider = true, isShippingTaxable = true, shippingTaxGroupId = shippingId }
            };
        }),
        new("a new warehouse with its supplier, regions and shipping", McpActionKind.WarehouseAndShippingSetup, async host =>
        {
            await host.AllowMoreWarehousesAsync();
            return new
            {
                supplier = new { name = Unique("New supplier"), contactEmail = "supplier@example.com" },
                warehouse = new
                {
                    name = Unique("New warehouse"),
                    address = new { addressOne = "1 Dock Road", townCity = "Leeds", postalCode = "LS1 1AA", countryCode = "GB", country = "United Kingdom" }
                },
                serviceRegions = new[] { new { countryCode = "GB", isExcluded = false } },
                shippingOptions = new[]
                {
                    new
                    {
                        name = "Tracked parcel",
                        fixedCost = 4.95m,
                        daysFrom = 2,
                        daysTo = 4,
                        costs = new[] { new { countryCode = "GB", cost = 3.95m } },
                        weightTiers = new[] { new { countryCode = "GB", minWeightKg = 10m, surcharge = 5m } },
                        postcodeRules = new[] { new { countryCode = "GB", pattern = "BT", surcharge = 7m } }
                    }
                }
            };
        }),
        new("an existing warehouse and shipping option", McpActionKind.WarehouseAndShippingSetup, async host =>
        {
            Warehouse warehouse = null!;
            ShippingOptionIds option = null!;
            await host.SeedAsync(data =>
            {
                warehouse = data.CreateWarehouse(Unique("Depot"), "GB", data.CreateSupplier());
                data.AddServiceRegion(warehouse, "GB");
                var created = data.CreateShippingOption("Courier", warehouse, fixedCost: 6m);
                created.IsDeliveryDateGuaranteed = true;
                created.AllowsDeliveryDateSelection = true;
                option = new ShippingOptionIds(created.Id);
            });
            return new
            {
                warehouse = new { id = warehouse.Id, address = new { townCity = "Hull" } },
                shippingOptions = new[] { new { id = option.Id, daysTo = 9 } }
            };
        }) { ReachesListedValues = true },
        new("provider hand-off (control)", McpActionKind.ProviderHandoff, _ => Args(new
        {
            category = "payment",
            alias = "stripe",
            displayName = "Card payments",
            enableAfterSave = false,
            configuration = new Dictionary<string, string> { ["publishableKey"] = "pk_test_reviewed" }
        }))
        {
            Secrets = new Dictionary<string, string> { ["secretKey"] = "sk_test_reviewed", ["webhookSecret"] = "whsec_reviewed" }
        },
        new("provider hand-off for a configured provider", McpActionKind.ProviderHandoff, async host =>
        {
            var secrets = new Dictionary<string, string> { ["privateKey"] = "first private key" };
            var created = await host.ApplyAsync(await host.StageAsync(McpActionKind.ProviderHandoff, new
            {
                category = "payment",
                alias = "braintree",
                displayName = "Braintree",
                enableAfterSave = false,
                configuration = new Dictionary<string, string> { ["merchantId"] = "merchant", ["publicKey"] = "public" }
            }), secrets);
            created.Succeeded.ShouldBeTrue(created.ErrorMessage);
            return new
            {
                category = "payment",
                alias = "braintree",
                configuration = new Dictionary<string, string> { ["merchantId"] = "other merchant" }
            };
        })
        {
            Secrets = new Dictionary<string, string> { ["privateKey"] = "second private key" }
        },
        new("a new email", McpActionKind.EmailConfiguration, _ => Args(NewEmail(Unique("Order email")))),
        new("an existing email", McpActionKind.EmailConfiguration, async host =>
        {
            var name = Unique("Existing email");
            await host.ChangeAsync(McpActionKind.EmailConfiguration, NewEmail(name));
            var id = await host.QueryAsync(async db =>
            {
                var email = await db.EmailConfigurations.SingleAsync(e => e.Name == name);
                email.CcExpression = "accounts@example.com";
                email.ExtendedData["custom"] = "stays";
                await db.SaveChangesAsync();
                return email.Id;
            });
            return new { id, bccExpression = "copy@example.com" };
        }) { ReachesListedValues = true },
        new("a new discount", McpActionKind.Discount, _ => Args(new
        {
            name = Unique("New discount"),
            method = "Code",
            code = Unique("SAVE").Replace(" ", ""),
            valueType = "Percentage",
            value = 10,
            requirementType = "MinimumPurchaseAmount",
            requirementValue = 50
        })),
        new("an existing discount", McpActionKind.Discount, async host =>
        {
            var name = Unique("Existing discount");
            await host.ChangeAsync(McpActionKind.Discount, new
            {
                name,
                method = "Code",
                code = Unique("KEEP").Replace(" ", ""),
                valueType = "Percentage",
                value = 10,
                totalUsageLimit = 5,
                requirementType = "MinimumPurchaseAmount",
                requirementValue = 50,
                canCombineWithOrderDiscounts = true
            });
            return new { id = await host.QueryAsync(db => db.Discounts.Where(d => d.Name == name).Select(d => d.Id).SingleAsync()), value = 15 };
        }) { ReachesListedValues = true },
        new("a new upsell rule", McpActionKind.UpsellRule, async host =>
        {
            var product = await NewProductAsync(host);
            return NewUpsell(Unique("New upsell"), product);
        }),
        new("an existing upsell rule", McpActionKind.UpsellRule, async host =>
        {
            var product = await NewProductAsync(host);
            var name = Unique("Existing upsell");
            await host.ChangeAsync(McpActionKind.UpsellRule, NewUpsell(name, product));
            return new { id = await host.QueryAsync(db => db.UpsellRules.Where(u => u.Name == name).Select(u => u.Id).SingleAsync()), heading = "Goes well with" };
        }) { ReachesListedValues = true },
        new("a new product", McpActionKind.CreateProduct, async host =>
        {
            var product = await NewProductAsync(host);
            return new
            {
                rootName = Unique("New product"),
                sku = Unique("NEW"),
                price = 12.5m,
                costOfGoods = 4m,
                taxGroupId = product.TaxGroupId,
                productTypeId = product.ProductTypeId,
                warehouseIds = new[] { product.WarehouseId },
                initialStock = 7,
                pageTitle = "A new product"
            };
        }),
        new("a new product with variants and an add-on", McpActionKind.CreateProduct, async host =>
        {
            var product = await NewProductAsync(host);
            return NewProductWithVariants(product, isForSale: true, stock: 7);
        }) { InSecondStore = true },
        new("a new product with variants that are not for sale", McpActionKind.CreateProduct, async host =>
        {
            var product = await NewProductAsync(host);
            return NewProductWithVariants(product, isForSale: false, stock: 7);
        }),
        new("a new product with variants that are out of stock", McpActionKind.CreateProduct, async host =>
        {
            var product = await NewProductAsync(host);
            return NewProductWithVariants(product, isForSale: true, stock: 0);
        }),
        new("a new digital product", McpActionKind.CreateProduct, async host =>
        {
            var product = await NewProductAsync(host);
            return new
            {
                rootName = Unique("New e-book"),
                price = 9m,
                taxGroupId = product.TaxGroupId,
                productTypeId = product.ProductTypeId,
                isDigitalProduct = true,
                description = "A book"
            };
        }),
        new("the default variant is no longer for sale", McpActionKind.UpdateProduct, async host =>
        {
            var product = await NewProductAsync(host);
            return new
            {
                productRootId = product.RootId,
                variantUpdates = new[] { new { variantId = product.Id, availableForPurchase = false } }
            };
        }) { ReachesListedValues = true },
        new("the default variant is sold out", McpActionKind.UpdateProduct, async host =>
        {
            var product = await NewProductAsync(host);
            return new
            {
                productRootId = product.RootId,
                variantUpdates = new[]
                {
                    new
                    {
                        variantId = product.Id,
                        stockUpdates = new[] { new { warehouseId = product.WarehouseId, stock = 0 }, new { warehouseId = product.SecondWarehouseId, stock = 0 } }
                    }
                }
            };
        }),
        new("the warehouses and collections of a product (control)", McpActionKind.UpdateProduct, async host =>
        {
            var product = await NewProductAsync(host);
            var other = await NewProductAsync(host);
            return new
            {
                productRootId = product.RootId,
                rootUpdates = new { warehouseIds = new[] { other.WarehouseId, product.WarehouseId }, collectionIds = new[] { other.CollectionId } }
            };
        }) { ReachesListedValues = true },
        new("an existing product (control)", McpActionKind.UpdateProduct, async host =>
        {
            var product = await NewProductAsync(host);
            return new
            {
                productRootId = product.RootId,
                rootUpdates = new { pageTitle = "Better title" },
                variantUpdates = new[]
                {
                    new { variantId = product.Id, price = 19.95m }
                }
            };
        }) { ReachesListedValues = true },
        new("the stock of a product", McpActionKind.UpdateProduct, async host =>
        {
            var product = await NewProductAsync(host);
            return new
            {
                productRootId = product.RootId,
                variantUpdates = new[]
                {
                    new { variantId = product.Id, stockUpdates = new[] { new { warehouseId = product.WarehouseId, stock = 33 } } }
                }
            };
        }),
        new("many products", McpActionKind.BulkCatalogUpdate, async host =>
        {
            var first = await NewProductAsync(host);
            var second = await NewProductAsync(host, first);
            return new
            {
                productIds = new[] { first.Id, second.Id },
                priceAdjustment = new { mode = "percent", value = 10 },
                stockAdjustment = new { warehouseId = first.WarehouseId, mode = "delta", quantity = -2 },
                availableForPurchase = false
            };
        }),
        new("a new collection (control)", McpActionKind.ManageCollection, _ => Args(new { name = Unique("New collection") })),
        new("an existing collection (control)", McpActionKind.ManageCollection, async host =>
        {
            ProductCollection collection = null!;
            await host.SeedAsync(data => collection = data.CreateProductCollection(Unique("Old collection")));
            return new { id = collection.Id, name = Unique("Renamed collection") };
        }) { ReachesListedValues = true },
        new("a new product type (control)", McpActionKind.ManageProductType, _ => Args(new { name = Unique("New type") })),
        new("an existing product type", McpActionKind.ManageProductType, async host =>
        {
            ProductType type = null!;
            await host.SeedAsync(data => type = data.CreateProductType(Unique("Old type"), Unique("old-type").Replace(" ", "-")));
            return new { id = type.Id, name = Unique("Renamed type") };
        }) { ReachesListedValues = true },
        new("a new filter group (control)", McpActionKind.ManageFilterGroup, _ => Args(new
        {
            name = Unique("New filters"),
            filters = new[] { new { name = "Red", hexColour = "#FF0000" } }
        })),
        new("an existing filter group (control)", McpActionKind.ManageFilterGroup, async host =>
        {
            var name = Unique("Existing filters");
            await host.ChangeAsync(McpActionKind.ManageFilterGroup, new
            {
                name,
                sortOrder = 4,
                filters = new[] { new { name = "Red", hexColour = "#FF0000" }, new { name = "Blue", hexColour = "#0000FF" } }
            });
            var group = await host.QueryAsync(db => db.ProductFilterGroups.Include(g => g.Filters).SingleAsync(g => g.Name == name));
            var red = group.Filters.Single(f => f.Name == "Red").Id;
            return new { id = group.Id, filters = new object[] { new { id = red, name = "Crimson" }, new { name = "Green" } } };
        }),
        new("a manual order", McpActionKind.CreateManualOrder, async host =>
        {
            var product = await NewProductAsync(host);
            return new
            {
                billingAddress = new { name = "Ann Buyer", addressOne = "5 High Street", townCity = "York", postalCode = "YO1 1AA", countryCode = "GB", country = "United Kingdom", email = $"{Guid.NewGuid():N}@example.com" },
                customItems = new[] { new { name = "Engraving", sku = "ENG", price = 15m, cost = 3m, quantity = 2, taxGroupId = product.TaxGroupId } }
            };
        }),
        new("an order note (control)", McpActionKind.AddOrderNote, async host =>
        {
            Invoice invoice = null!;
            await host.SeedAsync(data => invoice = data.CreateInvoice());
            return new { invoiceId = invoice.Id, text = "Your order is gift wrapped", visibleToCustomer = true };
        }),
        new("supplier fulfilment", McpActionKind.ReleaseSupplierFulfilment, async host =>
        {
            Order order = null!;
            // There can be one of this provider, and every email for the topic would be sent
            await host.QueryAsync(db => db.ProviderConfigurations.Where(p => p.ProviderKey == "supplier-direct").ExecuteDeleteAsync());
            await host.QueryAsync(db => db.EmailConfigurations.Where(e => e.Topic == "fulfilment.supplier_order").ExecuteDeleteAsync());
            await host.ChangeAsync(McpActionKind.EmailConfiguration, new
            {
                name = Unique("Supplier email"),
                topic = "fulfilment.supplier_order",
                templatePath = "SupplierOrder.cshtml",
                toExpression = "{{supplierEmail}}",
                subjectExpression = "New order"
            });
            await host.SeedAsync(data =>
            {
                var supplier = data.CreateSupplier(Unique("Supplier"));
                supplier.ContactEmail = "supplier@example.com";
                supplier.ExtendedData[SupplierDirectExtendedDataKeys.Profile] = new SupplierDirectProfile
                {
                    SubmissionTrigger = SupplierDirectSubmissionTrigger.ExplicitRelease,
                    DeliveryMethod = SupplierDirectDeliveryMethod.Email
                }.ToJson();
                var warehouse = data.CreateWarehouse(Unique("Supplier depot"), "GB", supplier);
                var provider = data.CreateFulfilmentProviderConfiguration("supplier-direct");
                data.AssignFulfilmentProviderToWarehouse(warehouse, provider);
                var invoice = data.CreateInvoice(total: 12m);
                order = data.CreateOrder(invoice, warehouse);
                data.CreateLineItem(order, name: "Lamp", amount: 10m, quantity: 1, taxRate: 20m);
                data.CreatePayment(invoice, 12m);
            });
            return new { orderId = order.Id };
        }),
        new("a new translation (control)", McpActionKind.ProductTranslation, async host =>
        {
            var product = await NewProductAsync(host);
            return new { productRootId = product.RootId, culture = "fr-FR", rootName = "Produit", description = "Description" };
        }),
        new("an existing translation", McpActionKind.ProductTranslation, async host =>
        {
            var product = await NewProductAsync(host);
            await host.ChangeAsync(McpActionKind.ProductTranslation, new
            {
                productRootId = product.RootId,
                culture = "fr-FR",
                rootName = "Produit",
                description = "Description",
                pageTitle = "Titre"
            });
            return new { productRootId = product.RootId, culture = "fr-FR", rootName = "Meilleur produit" };
        }) { ReachesListedValues = true },
        new("a new market", McpActionKind.ManageMarket, _ => Args(new { name = Unique("New market"), currencyCode = "EUR", countryCodes = new[] { "PT" } })),
        new("an existing market", McpActionKind.ManageMarket, async host =>
        {
            var name = Unique("Existing market");
            await host.ChangeAsync(McpActionKind.ManageMarket, new
            {
                name,
                currencyCode = "EUR",
                defaultCulture = "es-ES",
                pricesIncludeTax = true,
                sortOrder = 6,
                countryCodes = new[] { "ES", "AD" }
            });
            return new
            {
                id = await host.QueryAsync(db => db.Markets.Where(m => m.Name == name).Select(m => m.Id).SingleAsync()),
                percentageAdjustment = 4,
                countryCodes = new[] { "ES" }
            };
        }) { ReachesListedValues = true },
        new("a market that becomes the default", McpActionKind.ManageMarket, async host =>
        {
            var name = Unique("Default market");
            await host.ChangeAsync(McpActionKind.ManageMarket, new { name = Unique("Old default"), currencyCode = "EUR", isDefault = true });
            await host.ChangeAsync(McpActionKind.ManageMarket, new { name, currencyCode = "EUR" });
            return new { id = await host.QueryAsync(db => db.Markets.Where(m => m.Name == name).Select(m => m.Id).SingleAsync()), isDefault = true };
        }) { ReachesListedValues = true },
        new("a new price list", McpActionKind.ManagePriceList, async host =>
        {
            var product = await NewProductAsync(host);
            return new { name = Unique("New prices"), currencyCode = "EUR", entries = new[] { new { productId = product.Id, price = 17m } } };
        }),
        new("an existing price list", McpActionKind.ManagePriceList, async host =>
        {
            var product = await NewProductAsync(host);
            var other = await NewProductAsync(host, product);
            var name = Unique("Existing prices");
            await host.ChangeAsync(McpActionKind.ManagePriceList, new
            {
                name,
                currencyCode = "EUR",
                priority = 3,
                entries = new[] { new { productId = product.Id, price = 17m, compareAtPrice = 20m } }
            });
            return new
            {
                id = await host.QueryAsync(db => db.PriceLists.Where(p => p.Name == name).Select(p => p.Id).SingleAsync()),
                isActive = false,
                entries = new[] { new { productId = product.Id, price = 18m }, new { productId = other.Id, price = 8m } }
            };
        }) { ReachesListedValues = true },
        new("a bundle", McpActionKind.ProductBundle, async host =>
        {
            var bundle = await NewProductAsync(host);
            var part = await NewProductAsync(host, bundle);
            return new
            {
                productId = bundle.Id,
                isBundle = true,
                fulfilmentMode = "ExplodeComponents",
                components = new[] { new { componentProductId = part.Id, quantity = 2 } }
            };
        }) { ReachesListedValues = true },
        new("an existing bundle", McpActionKind.ProductBundle, async host =>
        {
            var bundle = await NewProductAsync(host);
            var part = await NewProductAsync(host, bundle);
            await host.ChangeAsync(McpActionKind.ProductBundle, new
            {
                productId = bundle.Id,
                isBundle = true,
                fulfilmentMode = "ExplodeComponents",
                components = new[] { new { componentProductId = part.Id, quantity = 2 } }
            });
            return new { productId = bundle.Id, fulfilmentMode = "PrePacked" };
        }) { ReachesListedValues = true },
        new("a draft order", McpActionKind.CreateDraftOrder, async host =>
        {
            var product = await NewProductAsync(host);
            await SaveExchangeRatesAsync(host);
            return new
            {
                customerEmail = $"{Guid.NewGuid():N}@example.com",
                purchaseOrder = "PO-778",
                currencyCode = "GBP",
                shippingName = "Courier",
                shippingAmount = 15,
                discountAmount = 5,
                discountDescription = "Trade",
                notes = "Quote",
                lineItems = new[] { new { productId = product.Id, name = "Lamp", quantity = 2, unitPrice = 40m } }
            };
        }),
        new("a gift card", McpActionKind.IssueGiftCard, _ => Args(new
        {
            initialBalance = 75,
            currencyCode = "GBP",
            recipientName = "Alex",
            recipientEmail = "alex@example.com",
            personalMessage = "Enjoy",
            expirationDate = DateTime.UtcNow.Date.AddMonths(6)
        }))
    ];

    /// <summary>The first change of the settings writes the row of the store, with all defaults.</summary>
    /// <summary>The currency of a store is locked when it has invoices, for example of another test.</summary>
    public static async Task<string> PossibleCurrencyAsync(McpProposalReviewHost host)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var status = await scope.ServiceProvider.GetRequiredService<IStoreSetupService>().GetSetupStatusAsync();
        return status.IsCurrencyLocked ? status.StoreCurrencyCode! : "GBP";
    }

    /// <summary>Two store currency units buy one pound, or one of another currency. A site gets its rates from a provider and keeps them.</summary>
    internal static async Task SaveExchangeRatesAsync(McpProposalReviewHost host, string currency = "GBP")
    {
        await using var scope = host.Services.CreateAsyncScope();
        var settings = await scope.ServiceProvider.GetRequiredService<IMerchelloStoreSettingsService>().GetRuntimeSettingsAsync();
        await scope.ServiceProvider.GetRequiredService<IExchangeRateCache>().SetSnapshotAsync(new ExchangeRateSnapshot(
            "frankfurter",
            settings.Merchello.StoreCurrencyCode,
            new Dictionary<string, decimal> { [currency] = 0.5m },
            DateTime.UtcNow));
    }

    private static Task EnsureStoreRowAsync(McpProposalReviewHost host) =>
        host.ChangeAsync(McpActionKind.UpdateStoreSettings, new { store = new { phone = Unique("+44") } });

    private static object NewEmail(string name) => new
    {
        name,
        topic = "order.created",
        templatePath = "OrderConfirmation.cshtml",
        toExpression = "{{order.customerEmail}}",
        subjectExpression = "Your order"
    };

    private static object NewUpsell(string name, ProductIds product) => new
    {
        name,
        heading = "You may also like",
        priority = 40,
        maxProducts = 3,
        defaultChecked = true,
        triggerRules = new[] { new { triggerType = "SpecificProducts", triggerIds = new[] { product.RootId } } },
        recommendationRules = new[] { new { recommendationType = "SpecificProducts", recommendationIds = new[] { product.RootId } } }
    };

    private static object NewProductWithVariants(ProductIds product, bool isForSale, int stock) => new
    {
        rootName = Unique("New shirt"),
        sku = Unique("SHIRT"),
        price = 12.5m,
        costOfGoods = 4m,
        taxGroupId = product.TaxGroupId,
        productTypeId = product.ProductTypeId,
        collectionIds = new[] { product.CollectionId },
        warehouseIds = new[] { product.WarehouseId, product.SecondWarehouseId },
        initialStock = stock,
        availableForPurchase = isForSale,
        canPurchase = isForSale,
        options = new object[]
        {
            new { name = "Size", isVariant = true, values = new[] { new { name = "Small", skuSuffix = "S" }, new { name = "Large", skuSuffix = "L" } } },
            new { name = "Colour", isVariant = true, values = new[] { new { name = "Red", hexValue = "#FF0000" }, new { name = "Blue", hexValue = "#0000FF" } } },
            new { name = "Print", isVariant = false, isRequired = true, values = new[] { new { name = "Name on the back", priceAdjustment = 5m, costAdjustment = 1m } } }
        }
    };

    /// <param name="host">The site.</param>
    /// <param name="like">A product to share the tax group, type and warehouse with.</param>
    /// <remarks>
    /// Two variants of which the first is the default, an option that makes variants and an add-on, two warehouses with
    /// stock, a manual collection, and an assignment to both stores.
    /// </remarks>
    internal static async Task<ProductIds> NewProductAsync(McpProposalReviewHost host, ProductIds? like = null)
    {
        var secondStoreId = await host.SecondStoreAsync();
        Product product = null!;
        Product other = null!;
        TaxGroup taxGroup = null!;
        ProductType type = null!;
        Warehouse warehouse = null!;
        Warehouse secondWarehouse = null!;
        ProductCollection collection = null!;
        await host.SeedAsync(data =>
        {
            taxGroup = data.CreateTaxGroup(Unique("Tax"));
            type = data.CreateProductType(Unique("Type"), Unique("type").Replace(" ", "-"));
            warehouse = data.CreateWarehouse(Unique("Warehouse"));
            secondWarehouse = data.CreateWarehouse(Unique("Second warehouse"));
            collection = data.CreateProductCollection(Unique("Collection"));
            var root = data.CreateProductRoot(Unique("Product"), taxGroup, type);
            root.Collections.Add(collection);
            var colour = new ProductOption
            {
                Name = "Colour",
                Alias = "colour",
                IsVariant = true,
                IsMultiSelect = false,
                ProductOptionValues = [new() { Name = "Red", FullName = "Colour: Red" }, new() { Name = "Blue", FullName = "Colour: Blue", SortOrder = 1 }]
            };
            var wrapping = new ProductOption
            {
                Name = "Wrapping",
                Alias = "wrapping",
                IsVariant = false,
                SortOrder = 1,
                ProductOptionValues = [new() { Name = "Gift wrap", FullName = "Wrapping: Gift wrap", PriceAdjustment = 2m }]
            };
            root.ProductOptions = [colour, wrapping];
            product = AddVariant("Red", 20m, colour.ProductOptionValues[0].Id, isDefault: true);
            other = AddVariant("Blue", 18m, colour.ProductOptionValues[1].Id, isDefault: false);
            data.AddWarehouseToProductRoot(root, warehouse);
            data.AddWarehouseToProductRoot(root, secondWarehouse, priorityOrder: 2);

            Product AddVariant(string name, decimal price, Guid optionValueId, bool isDefault)
            {
                var variant = data.CreateProduct(name, root, price, isDefault);
                variant.Sku = Unique("SKU");
                variant.CostOfGoods = 5m;
                variant.VariantOptionsKey = optionValueId.ToString("D");
                data.CreateProductWarehouse(variant, warehouse, stock: 50).ReorderPoint = 6;
                data.CreateProductWarehouse(variant, secondWarehouse, stock: 1).ReorderPoint = 3;
                return variant;
            }
        });
        await host.QueryAsync(async db =>
        {
            var defaultStoreId = await db.MerchelloStores.Where(s => s.IsDefault).Select(s => s.Id).SingleAsync();
            db.MerchelloStoreProducts.AddRange(
                new MerchelloStoreProduct { StoreId = defaultStoreId, ProductRootId = product.ProductRootId },
                new MerchelloStoreProduct { StoreId = secondStoreId, ProductRootId = product.ProductRootId });
            if (like != null)
            {
                db.ProductWarehouses.Add(new ProductWarehouse
                {
                    ProductId = product.Id,
                    WarehouseId = like.WarehouseId,
                    Stock = 20,
                    ReorderPoint = 4,
                    TrackStock = true
                });
            }

            return await db.SaveChangesAsync();
        });

        return new ProductIds(product.Id, other.Id, product.ProductRootId, taxGroup.Id, type.Id, warehouse.Id, secondWarehouse.Id, collection.Id);
    }

    private static Task<object> Args(object arguments) => Task.FromResult(arguments);

    private static string Unique(string name) => $"{name} {Guid.NewGuid().ToString("N")[..8]}";

    internal sealed record ProductIds(
        Guid Id,
        Guid OtherVariantId,
        Guid RootId,
        Guid TaxGroupId,
        Guid ProductTypeId,
        Guid WarehouseId,
        Guid SecondWarehouseId,
        Guid CollectionId);

    private sealed record ShippingOptionIds(Guid Id);
}
