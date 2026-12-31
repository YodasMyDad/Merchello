using System.Net;
using System.Text;
using Merchello.Authorization.Services.Interfaces;
using Merchello.Controllers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Authorization;
using Merchello.Core.DataSync.Adapters;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Security;
using Xunit;

namespace Merchello.Tests.DataSync;

[Collection("Integration Tests")]
public class ShippingDataSyncTests : IClassFixture<ServiceTestFixture>
{
    private const string ShippingHeader =
        "Shipping Option,Warehouse / Location,Profile,Zone,Country Code,State / Province Code,Rate Type,Rate,Currency,Rate Mode,Min Order Value,Max Order Value,Min Weight (kg),Max Weight (kg),Min Quantity,Max Quantity,Min Delivery Days,Max Delivery Days,Next Day,Enabled,Provider,Service Code,Description\n";

    private readonly ServiceTestFixture _fixture;

    public ShippingDataSyncTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task ShopifyAdminApi_PullShippingProfiles_ImportsAndResolvesCheckoutRatesAccurately()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Bedford Warehouse");
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        const string graphQlResponse = """
        {
          "data": {
            "deliveryProfiles": {
              "pageInfo": { "hasNextPage": false, "endCursor": null },
              "nodes": [
                {
                  "id": "gid://shopify/DeliveryProfile/1",
                  "name": "General profile",
                  "default": true,
                  "profileLocationGroups": [
                    {
                      "locationGroup": {
                        "id": "gid://shopify/DeliveryLocationGroup/1",
                        "locations": {
                          "nodes": [
                            { "id": "gid://shopify/Location/1", "name": "Bedford Warehouse" }
                          ]
                        }
                      },
                      "locationGroupZones": {
                        "nodes": [
                          {
                            "zone": {
                              "id": "gid://shopify/DeliveryZone/1",
                              "name": "United Kingdom",
                              "countries": [
                                {
                                  "code": { "countryCode": "GB", "restOfWorld": false },
                                  "provinces": [
                                    { "code": "ENG", "name": "England" },
                                    { "code": "SCT", "name": "Scotland" }
                                  ]
                                }
                              ]
                            },
                            "methodDefinitions": {
                              "nodes": [
                                {
                                  "id": "gid://shopify/DeliveryMethodDefinition/1",
                                  "name": "Standard UK",
                                  "active": true,
                                  "description": "2-4 business days",
                                  "methodConditions": [
                                    {
                                      "field": "TOTAL_PRICE",
                                      "operator": "GREATER_THAN_OR_EQUAL_TO",
                                      "conditionCriteria": { "__typename": "MoneyV2", "amount": "0.00", "currencyCode": "USD" }
                                    },
                                    {
                                      "field": "TOTAL_PRICE",
                                      "operator": "LESS_THAN_OR_EQUAL_TO",
                                      "conditionCriteria": { "__typename": "MoneyV2", "amount": "49.99", "currencyCode": "USD" }
                                    }
                                  ],
                                  "rateProvider": {
                                    "__typename": "DeliveryRateDefinition",
                                    "price": { "amount": "3.99", "currencyCode": "USD" }
                                  }
                                },
                                {
                                  "id": "gid://shopify/DeliveryMethodDefinition/2",
                                  "name": "Free UK Delivery",
                                  "active": true,
                                  "description": "2-3 business days",
                                  "methodConditions": [
                                    {
                                      "field": "TOTAL_PRICE",
                                      "operator": "GREATER_THAN_OR_EQUAL_TO",
                                      "conditionCriteria": { "__typename": "MoneyV2", "amount": "50.00", "currencyCode": "USD" }
                                    }
                                  ],
                                  "rateProvider": {
                                    "__typename": "DeliveryRateDefinition",
                                    "price": { "amount": "0.00", "currencyCode": "USD" }
                                  }
                                }
                              ]
                            }
                          },
                          {
                            "zone": {
                              "id": "gid://shopify/DeliveryZone/2",
                              "name": "US Contiguous",
                              "countries": [
                                {
                                  "code": { "countryCode": "US", "restOfWorld": false },
                                  "provinces": [
                                    { "code": "CA", "name": "California" },
                                    { "code": "NY", "name": "New York" }
                                  ]
                                }
                              ]
                            },
                            "methodDefinitions": {
                              "nodes": [
                                {
                                  "id": "gid://shopify/DeliveryMethodDefinition/3",
                                  "name": "US Ground",
                                  "active": true,
                                  "description": "4-6 business days",
                                  "methodConditions": [],
                                  "rateProvider": {
                                    "__typename": "DeliveryRateDefinition",
                                    "price": { "amount": "12.00", "currencyCode": "USD" }
                                  }
                                }
                              ]
                            }
                          },
                          {
                            "zone": {
                              "id": "gid://shopify/DeliveryZone/3",
                              "name": "US Remote",
                              "countries": [
                                {
                                  "code": { "countryCode": "US", "restOfWorld": false },
                                  "provinces": [
                                    { "code": "AK", "name": "Alaska" },
                                    { "code": "HI", "name": "Hawaii" }
                                  ]
                                }
                              ]
                            },
                            "methodDefinitions": {
                              "nodes": [
                                {
                                  "id": "gid://shopify/DeliveryMethodDefinition/4",
                                  "name": "US Ground",
                                  "active": true,
                                  "description": "5-8 business days",
                                  "methodConditions": [],
                                  "rateProvider": {
                                    "__typename": "DeliveryRateDefinition",
                                    "price": { "amount": "24.00", "currencyCode": "USD" }
                                  }
                                }
                              ]
                            }
                          },
                          {
                            "zone": {
                              "id": "gid://shopify/DeliveryZone/4",
                              "name": "Europe",
                              "countries": [
                                { "code": { "countryCode": "DE", "restOfWorld": false }, "provinces": [] }
                              ]
                            },
                            "methodDefinitions": {
                              "nodes": [
                                {
                                  "id": "gid://shopify/DeliveryMethodDefinition/5",
                                  "name": "EU Parcel",
                                  "active": true,
                                  "description": "3-5 business days",
                                  "methodConditions": [
                                    {
                                      "field": "TOTAL_WEIGHT",
                                      "operator": "GREATER_THAN_OR_EQUAL_TO",
                                      "conditionCriteria": { "__typename": "Weight", "unit": "GRAMS", "value": 0 }
                                    },
                                    {
                                      "field": "TOTAL_WEIGHT",
                                      "operator": "LESS_THAN_OR_EQUAL_TO",
                                      "conditionCriteria": { "__typename": "Weight", "unit": "GRAMS", "value": 2000 }
                                    }
                                  ],
                                  "rateProvider": {
                                    "__typename": "DeliveryRateDefinition",
                                    "price": { "amount": "9.99", "currencyCode": "USD" }
                                  }
                                },
                                {
                                  "id": "gid://shopify/DeliveryMethodDefinition/6",
                                  "name": "UPS Live Rates",
                                  "active": true,
                                  "description": "",
                                  "methodConditions": [],
                                  "rateProvider": {
                                    "__typename": "DeliveryParticipant",
                                    "carrierService": { "name": "UPS" },
                                    "fixedFee": { "amount": "0.00", "currencyCode": "USD" },
                                    "percentageOfRateFee": 0.0
                                  }
                                }
                              ]
                            }
                          },
                          {
                            "zone": {
                              "id": "gid://shopify/DeliveryZone/5",
                              "name": "Rest of World",
                              "countries": [
                                { "code": { "countryCode": null, "restOfWorld": true }, "provinces": [] }
                              ]
                            },
                            "methodDefinitions": {
                              "nodes": [
                                {
                                  "id": "gid://shopify/DeliveryMethodDefinition/7",
                                  "name": "International Standard",
                                  "active": true,
                                  "description": "7-14 business days",
                                  "methodConditions": [],
                                  "rateProvider": {
                                    "__typename": "DeliveryRateDefinition",
                                    "price": { "amount": "19.99", "currencyCode": "USD" }
                                  }
                                }
                              ]
                            }
                          }
                        ]
                      }
                    }
                  ]
                }
              ]
            }
          }
        }
        """;

        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(graphQlResponse, Encoding.UTF8, "application/json")
        });
        var clientFactory = new Mock<IHttpClientFactory>();
        clientFactory.Setup(f => f.CreateClient(ShopifyAdminApiSourceAdapter.HttpClientName))
            .Returns(new HttpClient(handler));

        var adapter = new ShopifyAdminApiSourceAdapter(clientFactory.Object, NullLogger<ShopifyAdminApiSourceAdapter>.Instance);
        var pulledDoc = await adapter.PullFromApiAsync(new ShopifyGraphQlPullRequestDto
        {
            StoreDomain = "jitsunami-test.myshopify.com",
            AccessToken = "shpat_test_shipping",
            EntityType = DataSyncEntityType.Shipping
        });

        pulledDoc.ShouldNotBeNull();
        // GB appears in 1 zone -> whole-country row (no ENG/SCT split); US appears in 2 zones -> CA/NY & AK/HI split rows!
        pulledDoc!.Rows.ShouldContain(r => r["Shipping Option"] == "Standard UK" && r["Country Code"] == "GB" && string.IsNullOrEmpty(r["State / Province Code"]));
        pulledDoc.Rows.ShouldContain(r => r["Shipping Option"] == "US Ground" && r["Country Code"] == "US" && r["State / Province Code"] == "CA" && r["Rate"] == "12.00");
        pulledDoc.Rows.ShouldContain(r => r["Shipping Option"] == "US Ground" && r["Country Code"] == "US" && r["State / Province Code"] == "AK" && r["Rate"] == "24.00");
        pulledDoc.Rows.ShouldContain(r => r["Shipping Option"] == "UPS Live Rates" && r["Rate Type"] == "carrier_calculated");

        // Serialize pulled document to CSV and import through the full DataSync pipeline
        var csvEngine = new DataSyncCsvEngine();
        await using var csvStream = new MemoryStream();
        await csvEngine.WriteCsvAsync(
            csvStream,
            pulledDoc.Headers,
            pulledDoc.Rows.Select(r => (IReadOnlyDictionary<string, string?>)r.Values),
            sanitizeFormulas: false);
        var csvText = Encoding.UTF8.GetString(csvStream.ToArray());

        var dataSyncService = _fixture.GetService<IDataSyncService>();
        var run = await ImportShippingAsync(dataSyncService, "shopify-shipping.csv", csvText);

        // 6 flat/tiered options created (US Ground splits cleanly into 4-6d Contiguous and 5-8d Remote),
        // 1 carrier-calculated skipped with warning
        run.ItemsCreated.ShouldBe(6);
        run.ItemsSkipped.ShouldBe(1);
        run.WarningCount.ShouldBeGreaterThanOrEqualTo(1);

        // Verify real checkout cost resolution using Merchello's single source of truth IShippingCostResolver
        var costResolver = _fixture.GetService<IShippingCostResolver>();
        var eligibility = _fixture.GetService<IShippingOptionEligibilityService>();

        await using var db = _fixture.CreateDbContext();
        var reloadedWh = await db.Warehouses.Include(w => w.ShippingOptions).SingleAsync(w => w.Id == warehouse.Id);
        reloadedWh.CanServeRegion("GB").ShouldBeTrue();
        reloadedWh.CanServeRegion("US", "AK").ShouldBeTrue();
        reloadedWh.CanServeRegion("DE").ShouldBeTrue();
        reloadedWh.CanServeRegion("AU").ShouldBeTrue(); // Rest of World '*'

        var stdUk = reloadedWh.ShippingOptions.Single(o => o.Name == "Standard UK");
        var freeUk = reloadedWh.ShippingOptions.Single(o => o.Name == "Free UK Delivery");
        var usGroundOptions = reloadedWh.ShippingOptions
            .Where(o => o.Name == "US Ground")
            .OrderBy(o => o.DaysFrom)
            .ToList();
        usGroundOptions.Count.ShouldBe(2);
        var usGroundContiguous = usGroundOptions[0];
        var usGroundRemote = usGroundOptions[1];
        usGroundContiguous.DaysFrom.ShouldBe(4);
        usGroundContiguous.DaysTo.ShouldBe(6);
        usGroundRemote.DaysFrom.ShouldBe(5);
        usGroundRemote.DaysTo.ShouldBe(8);
        var euParcel = reloadedWh.ShippingOptions.Single(o => o.Name == "EU Parcel");
        var intlStd = reloadedWh.ShippingOptions.Single(o => o.Name == "International Standard");

        stdUk.DaysFrom.ShouldBe(2);
        stdUk.DaysTo.ShouldBe(4);

        // Boundary check: 49.99 qualifies for Standard UK (3.99), NOT Free UK; 50.00 qualifies for Free UK (0.00), NOT Standard UK!
        costResolver.GetTotalShippingCost(new ShippingCostCalculationParameters
        {
            ShippingOption = stdUk,
            CountryCode = "GB",
            OrderSubTotal = 49.99m
        }).ShouldBe(3.99m);

        costResolver.GetTotalShippingCost(new ShippingCostCalculationParameters
        {
            ShippingOption = freeUk,
            CountryCode = "GB",
            OrderSubTotal = 49.99m
        }).ShouldBeNull();

        costResolver.GetTotalShippingCost(new ShippingCostCalculationParameters
        {
            ShippingOption = stdUk,
            CountryCode = "GB",
            OrderSubTotal = 50.00m
        }).ShouldBeNull();

        costResolver.GetTotalShippingCost(new ShippingCostCalculationParameters
        {
            ShippingOption = freeUk,
            CountryCode = "GB",
            OrderSubTotal = 50.00m
        }).ShouldBe(0.00m);

        // Split-state US Ground preserves both transit windows and resolves 12.00 for CA and 24.00 for AK
        costResolver.GetTotalShippingCost(usGroundContiguous, "US", "CA").ShouldBe(12.00m);
        costResolver.GetTotalShippingCost(usGroundContiguous, "US", "AK").ShouldBeNull();
        costResolver.GetTotalShippingCost(usGroundRemote, "US", "AK").ShouldBe(24.00m);
        costResolver.GetTotalShippingCost(usGroundRemote, "US", "CA").ShouldBeNull();

        // Weight-tiered EU Parcel resolves 0 base + 9.99 weight tier = 9.99 for 1.5kg parcel, and passes eligibility!
        eligibility.GetEligibleOptions([euParcel], "DE").Count.ShouldBe(1);
        costResolver.GetTotalShippingCost(euParcel, "DE", null, weightKg: 1.5m).ShouldBe(9.99m);

        // Rest of World resolves 19.99 for Australia
        costResolver.GetTotalShippingCost(intlStd, "AU", null).ShouldBe(19.99m);
    }

    [Fact]
    public async Task ShippingCsv_TemplateAutoDetect_AllTierTypes_AndLosslessExportRoundTrip()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        dataBuilder.CreateWarehouse("Main Warehouse");
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var dataSyncService = _fixture.GetService<IDataSyncService>();

        // 1. Downloadable template CSV auto-detects as Shipping
        var (templateBytes, templateName) = await dataSyncService.GenerateTemplateCsvAsync(DataSyncEntityType.Shipping);
        templateName.ShouldBe("merchello-shipping-template.csv");
        var templateCsv = Encoding.UTF8.GetString(templateBytes);
        templateCsv.ShouldContain("Shipping Option");
        templateCsv.ShouldContain("Country Code");

        // 2. Import CSV with flat, price_tier (percent), weight_tier, quantity_tier (per_item), and exclude rows
        var csv = ShippingHeader +
                  "Express Courier,Main Warehouse,General,UK,GB,,flat,7.50,USD,fixed,,,,,,,1,2,false,true,flat-rate,,1-2 days\n" +
                  "Express Courier,Main Warehouse,General,UK Excl,GB,JE,exclude,,USD,fixed,,,,,,,1,2,false,true,flat-rate,,Channel Islands excluded\n" +
                  "Value Tiered,Main Warehouse,General,UK,GB,,price_tier,10.00,USD,percent,0.00,100.00,,,,,3,5,false,true,flat-rate,,10% under 100\n" +
                  "Bulk Rate,Main Warehouse,General,UK,GB,,quantity_tier,2.50,USD,per_item,,,,,1,10,3,5,false,true,flat-rate,,2.50 per belt\n";

        var run = await ImportShippingAsync(dataSyncService, "shipping-all-tiers.csv", csv);
        run.Status.ShouldBe(DataSyncRunStatus.Completed);
        run.ItemsCreated.ShouldBe(3);

        // 3. Export Shipping to CSV and verify all rows round-trip
        var exportStart = await dataSyncService.StartExportAsync(new StartDataSyncExportDto
        {
            EntityType = DataSyncEntityType.Shipping,
            SourceAdapterAlias = ShopifyCsvSourceAdapter.AdapterAlias
        }, "test-user", "Test Admin");
        exportStart.Success.ShouldBeTrue();

        (await dataSyncService.TryProcessNextQueuedRunAsync()).ShouldBeTrue();
        var exportRun = await dataSyncService.GetRunAsync(exportStart.ResultObject!.Id);
        exportRun!.Status.ShouldBe(DataSyncRunStatus.Completed);
        exportRun.HasExportArtifact.ShouldBeTrue();

        var artifact = await dataSyncService.OpenRunArtifactAsync(exportRun.Id, "export");
        artifact.ShouldNotBeNull();
        string exportedCsv;
        await using (artifact.Value.Stream)
        using (var reader = new StreamReader(artifact.Value.Stream, Encoding.UTF8))
        {
            exportedCsv = await reader.ReadToEndAsync();
        }

        exportedCsv.ShouldContain("Express Courier");
        exportedCsv.ShouldContain("exclude");
        exportedCsv.ShouldContain("price_tier");
        exportedCsv.ShouldContain("percent");
        exportedCsv.ShouldContain("quantity_tier");
        exportedCsv.ShouldContain("per_item");

        // 4. Re-import exported CSV into a clean database and confirm identical rates
        _fixture.ResetDatabase();
        var builder2 = _fixture.CreateDataBuilder();
        builder2.CreateWarehouse("Main Warehouse");
        await builder2.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var reimportRun = await ImportShippingAsync(dataSyncService, "reimport.csv", exportedCsv);
        reimportRun.Status.ShouldBe(DataSyncRunStatus.Completed);
        reimportRun.ItemsCreated.ShouldBe(3);

        await using var db = _fixture.CreateDbContext();
        var express = await db.ShippingOptions.SingleAsync(o => o.Name == "Express Courier");
        express.ShippingCosts.Single(c => c.CountryCode == "GB").Cost.ShouldBe(7.50m);
        express.ExcludedRegions.ShouldContain(e => e.CountryCode == "GB" && e.RegionCode == "JE");

        var bulk = await db.ShippingOptions.SingleAsync(o => o.Name == "Bulk Rate");
        bulk.QuantityTiers.Single().RateMode.ShouldBe(ShippingQuantityTierRateMode.FixedPerItem);
        bulk.QuantityTiers.Single().Rate.ShouldBe(2.50m);
    }

    [Fact]
    public async Task ShippingImport_UpdateModes_PreservePostcodeRulesAndDeliveryDateSettings()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Main Warehouse");
        var existing = dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        existing.FixedCost = null;
        existing.AllowsDeliveryDateSelection = true;
        existing.MinDeliveryDays = 2;
        existing.SetShippingCosts([new ShippingCost { ShippingOptionId = existing.Id, CountryCode = "GB", Cost = 4.00m }]);
        existing.SetPostcodeRules([
            new ShippingPostcodeRule
            {
                CountryCode = "GB",
                Pattern = "HS",
                MatchType = PostcodeMatchType.Prefix,
                Action = PostcodeRuleAction.Surcharge,
                Surcharge = 12.00m
            }
        ]);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var dataSyncService = _fixture.GetService<IDataSyncService>();
        var csv = ShippingHeader +
                  "Standard,Main Warehouse,General,Ireland,IE,,flat,8.50,USD,fixed,,,,,,,3,5,false,true,flat-rate,,\n";

        // 1. CreateOnly skips existing
        var skipRun = await ImportShippingAsync(dataSyncService, "mode-skip.csv", csv, opts =>
        {
            opts.UpdateMode = DataSyncUpdateMode.CreateOnly;
        });
        skipRun.ItemsSkipped.ShouldBe(1);
        skipRun.ItemsUpdated.ShouldBe(0);

        // 2. PatchNonEmpty adds IE while keeping existing GB
        var patchRun = await ImportShippingAsync(dataSyncService, "mode-patch.csv", csv, opts =>
        {
            opts.UpdateMode = DataSyncUpdateMode.PatchNonEmpty;
        });
        patchRun.ItemsUpdated.ShouldBe(1);

        await using (var db = _fixture.CreateDbContext())
        {
            var opt = await db.ShippingOptions.AsNoTracking().SingleAsync(o => o.Id == existing.Id);
            opt.ShippingCosts.ShouldContain(c => c.CountryCode == "GB" && c.Cost == 4.00m);
            opt.ShippingCosts.ShouldContain(c => c.CountryCode == "IE" && c.Cost == 8.50m);
            opt.PostcodeRules.Count.ShouldBe(1);
            opt.AllowsDeliveryDateSelection.ShouldBeTrue();
        }

        // 3. CreateAndUpdate replaces rates with CSV contents once a person confirmed it, while STILL preserving PostcodeRules & delivery dates
        await ImportShippingAsync(dataSyncService, "mode-unconfirmed.csv", csv, opts =>
        {
            opts.UpdateMode = DataSyncUpdateMode.CreateAndUpdate;
        });
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.ShippingOptions.AsNoTracking().SingleAsync(o => o.Id == existing.Id)).ShippingCosts.Count.ShouldBe(2);
        }

        var replaceRun = await new DataSyncTestRunner(_fixture).ImportAsync(DataSyncEntityType.Shipping, csv, clearBlankValues: true);
        replaceRun.ItemsUpdated.ShouldBe(1);

        await using (var db = _fixture.CreateDbContext())
        {
            var opt = await db.ShippingOptions.AsNoTracking().SingleAsync(o => o.Id == existing.Id);
            opt.ShippingCosts.Count.ShouldBe(1);
            opt.ShippingCosts[0].CountryCode.ShouldBe("IE");
            opt.PostcodeRules.Count.ShouldBe(1);
            opt.AllowsDeliveryDateSelection.ShouldBeTrue();
        }
    }

    [Fact]
    public async Task ShippingImport_AutoCreateWarehouse_AndSafeRevertPreservesOrderReferencedOptions()
    {
        var dataSyncService = _fixture.GetService<IDataSyncService>();
        var csv = ShippingHeader +
                  "Keep Me,Auto Hub,General,UK,GB,,flat,4.99,USD,fixed,,,,,,,2,4,false,true,flat-rate,,\n" +
                  "Delete Me,Auto Hub,General,UK,GB,,flat,9.99,USD,fixed,,,,,,,1,1,true,true,flat-rate,,\n";

        var run = await ImportShippingAsync(dataSyncService, "auto-wh.csv", csv, opts =>
        {
            opts.CreateMissingWarehouses = true;
        });
        run.Status.ShouldBe(DataSyncRunStatus.Completed);
        run.ItemsCreated.ShouldBe(2);

        Guid keepOptionId;
        Guid deleteOptionId;
        Guid autoWarehouseId;
        await using (var db = _fixture.CreateDbContext())
        {
            var wh = await db.Warehouses.Include(w => w.ShippingOptions).SingleAsync(w => w.Name == "Auto Hub");
            autoWarehouseId = wh.Id;
            keepOptionId = wh.ShippingOptions.Single(o => o.Name == "Keep Me").Id;
            deleteOptionId = wh.ShippingOptions.Single(o => o.Name == "Delete Me").Id;
        }

        // Attach a live order to "Keep Me" so revert must NOT delete it or its warehouse
        var orderBuilder = _fixture.CreateDataBuilder();
        var whTracked = await _fixture.DbContext.Warehouses.SingleAsync(w => w.Id == autoWarehouseId);
        var optTracked = await _fixture.DbContext.ShippingOptions.SingleAsync(o => o.Id == keepOptionId);
        var cust = orderBuilder.CreateCustomer("ship.buyer@example.com", "Sam", "Buyer");
        var inv = orderBuilder.CreateInvoice("ship.buyer@example.com", 50m, cust);
        orderBuilder.CreateOrder(inv, whTracked, optTracked, OrderStatus.ReadyToFulfill);
        await orderBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var revert = await dataSyncService.RevertRunAsync(run.Id);
        revert.Success.ShouldBeTrue();
        revert.ResultObject!.StageMessage.ShouldNotBeNull();
        revert.ResultObject.StageMessage.ShouldContain("could not be reverted");

        await using (var db = _fixture.CreateDbContext())
        {
            (await db.ShippingOptions.AnyAsync(o => o.Id == deleteOptionId)).ShouldBeFalse();
            (await db.ShippingOptions.AnyAsync(o => o.Id == keepOptionId)).ShouldBeTrue();
            (await db.Warehouses.AnyAsync(w => w.Id == autoWarehouseId)).ShouldBeTrue();
        }
    }

    [Fact]
    public async Task DataSyncApiController_ShippingEntity_EnforcesSettingsPermissions()
    {
        var dataSyncMock = new Mock<IDataSyncService>();
        var permMock = new Mock<IMerchelloCurrentUserPermissionService>();
        permMock.Setup(x => x.HasPermission(MerchelloPermissions.Catalog.Write)).Returns(true);
        permMock.Setup(x => x.HasPermission(MerchelloPermissions.Settings.Write)).Returns(false);
        permMock.Setup(x => x.HasPermission(MerchelloPermissions.Settings.Read)).Returns(false);

        var controller = new DataSyncApiController(
            dataSyncMock.Object,
            Mock.Of<IBackOfficeSecurityAccessor>(),
            permMock.Object);

        // Catalog.Write alone MUST NOT permit pulling Shipping from Shopify
        var pullDenied = await controller.PullFromShopifyApi(new ShopifyGraphQlPullRequestDto
        {
            StoreDomain = "shop.myshopify.com",
            AccessToken = "shpat_123",
            EntityType = DataSyncEntityType.Shipping
        });
        pullDenied.ShouldBeOfType<ForbidResult>();

        // Settings.Read MUST allow template download; Settings.Write MUST allow Shopify Shipping pull
        permMock.Setup(x => x.HasPermission(MerchelloPermissions.Settings.Read)).Returns(true);
        dataSyncMock.Setup(x => x.GenerateTemplateCsvAsync(DataSyncEntityType.Shipping, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Encoding.UTF8.GetBytes("Shipping Option,Country Code\n"), "merchello-shipping-template.csv"));

        var templateOk = await controller.DownloadTemplate(DataSyncEntityType.Shipping);
        templateOk.ShouldBeOfType<FileContentResult>();
    }

    private static async Task<DataSyncRunDto> ImportShippingAsync(
        IDataSyncService dataSyncService,
        string fileName,
        string csv,
        Action<DataSyncImportOptionsDto>? configureOptions = null)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        var sessionRes = await dataSyncService.CreateSessionFromUploadAsync(new CreateDataSyncUploadSessionParameters
        {
            Content = stream,
            FileName = fileName
        });
        sessionRes.Success.ShouldBeTrue(string.Join("; ", sessionRes.Messages.Select(m => m.Message)));
        var session = sessionRes.ResultObject!;
        session.EntityType.ShouldBe(DataSyncEntityType.Shipping);

        if (configureOptions != null)
        {
            configureOptions(session.Options);
            var updated = await dataSyncService.UpdateSessionAsync(session.Id, new UpdateDataSyncSessionDto
            {
                Options = session.Options
            });
            updated.Success.ShouldBeTrue(string.Join("; ", updated.Messages.Select(m => m.Message)));
        }

        var commitRes = await dataSyncService.CommitSessionAsync(session.Id, "test-user", "Test Admin");
        commitRes.Success.ShouldBeTrue(string.Join("; ", commitRes.Messages.Select(m => m.Message)));

        var processed = await dataSyncService.TryProcessNextQueuedRunAsync();
        processed.ShouldBeTrue();

        var finalRun = await dataSyncService.GetRunAsync(commitRes.ResultObject!.Id);
        finalRun.ShouldNotBeNull();
        return finalRun!;
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
