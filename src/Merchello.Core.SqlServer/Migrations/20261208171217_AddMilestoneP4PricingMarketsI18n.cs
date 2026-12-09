using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class AddMilestoneP4PricingMarketsI18n : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "EnableCrossBorderDynamicVat",
                table: "merchelloStores",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "HomeTaxCountryCode",
                table: "merchelloStores",
                type: "nvarchar(2)",
                maxLength: 2,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "PricesIncludeTax",
                table: "merchelloStores",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "ShippingPricesIncludeTax",
                table: "merchelloStores",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<decimal>(
                name: "PresentmentUnitPriceOverride",
                table: "merchelloLineItems",
                type: "decimal(18,4)",
                precision: 18,
                scale: 4,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "PriceListId",
                table: "merchelloLineItems",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Culture",
                table: "merchelloInvoices",
                type: "nvarchar(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "MarketId",
                table: "merchelloInvoices",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "PricesIncludeTax",
                table: "merchelloInvoices",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "PreferredCulture",
                table: "merchelloCustomers",
                type: "nvarchar(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Culture",
                table: "merchelloBaskets",
                type: "nvarchar(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "MarketId",
                table: "merchelloBaskets",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "PricesIncludeTax",
                table: "merchelloBaskets",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "Culture",
                table: "merchelloAbandonedCheckouts",
                type: "nvarchar(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "merchelloEmailConfigurationTranslations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    EmailConfigurationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Culture = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    SubjectExpression = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    TemplatePath = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    BodyTemplate = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    DateUpdatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloEmailConfigurationTranslations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_merchelloEmailConfigurationTranslations_merchelloEmailConfigurations_EmailConfigurationId",
                        column: x => x.EmailConfigurationId,
                        principalTable: "merchelloEmailConfigurations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "merchelloMarkets",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    StoreId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Name = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Alias = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    CurrencyCode = table.Column<string>(type: "nvarchar(3)", maxLength: 3, nullable: false, defaultValue: "USD"),
                    DefaultCulture = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: true),
                    PricesIncludeTax = table.Column<bool>(type: "bit", nullable: true),
                    ShippingPricesIncludeTax = table.Column<bool>(type: "bit", nullable: true),
                    PercentageAdjustment = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false, defaultValue: 0m),
                    RoundingRule = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    IsDefault = table.Column<bool>(type: "bit", nullable: false, defaultValue: false),
                    IsActive = table.Column<bool>(type: "bit", nullable: false, defaultValue: true),
                    SortOrder = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    DateCreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    DateUpdatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloMarkets", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "merchelloPriceLists",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    StoreId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Name = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Alias = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    CurrencyCode = table.Column<string>(type: "nvarchar(3)", maxLength: 3, nullable: false, defaultValue: "USD"),
                    PricesIncludeTax = table.Column<bool>(type: "bit", nullable: true),
                    Priority = table.Column<int>(type: "int", nullable: false, defaultValue: 1000),
                    IsActive = table.Column<bool>(type: "bit", nullable: false, defaultValue: true),
                    StartsAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    EndsAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    DateCreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    DateUpdatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloPriceLists", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "merchelloProductCollectionTranslations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProductCollectionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Culture = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    DateUpdatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloProductCollectionTranslations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_merchelloProductCollectionTranslations_merchelloProductCollections_ProductCollectionId",
                        column: x => x.ProductCollectionId,
                        principalTable: "merchelloProductCollections",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "merchelloProductFilterTranslations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProductFilterId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Culture = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    DateUpdatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloProductFilterTranslations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_merchelloProductFilterTranslations_merchelloProductFilters_ProductFilterId",
                        column: x => x.ProductFilterId,
                        principalTable: "merchelloProductFilters",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "merchelloProductOptionTranslations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProductRootId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProductOptionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Culture = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    DateUpdatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloProductOptionTranslations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_merchelloProductOptionTranslations_merchelloProductRoots_ProductRootId",
                        column: x => x.ProductRootId,
                        principalTable: "merchelloProductRoots",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "merchelloProductOptionValueTranslations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProductRootId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProductOptionValueId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Culture = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    FullName = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    DateUpdatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloProductOptionValueTranslations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_merchelloProductOptionValueTranslations_merchelloProductRoots_ProductRootId",
                        column: x => x.ProductRootId,
                        principalTable: "merchelloProductRoots",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "merchelloProductRootTranslations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProductRootId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Culture = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    RootName = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    RootUrl = table.Column<string>(type: "nvarchar(850)", maxLength: 850, nullable: true),
                    PageTitle = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    MetaDescription = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    Description = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    ElementPropertyDataJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    DateUpdatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloProductRootTranslations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_merchelloProductRootTranslations_merchelloProductRoots_ProductRootId",
                        column: x => x.ProductRootId,
                        principalTable: "merchelloProductRoots",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "merchelloShippingOptionTranslations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ShippingOptionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Culture = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(350)", maxLength: 350, nullable: true),
                    DateUpdatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloShippingOptionTranslations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_merchelloShippingOptionTranslations_merchelloShippingOptions_ShippingOptionId",
                        column: x => x.ShippingOptionId,
                        principalTable: "merchelloShippingOptions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "merchelloMarketCountries",
                columns: table => new
                {
                    MarketId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CountryCode = table.Column<string>(type: "nvarchar(2)", maxLength: 2, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloMarketCountries", x => new { x.MarketId, x.CountryCode });
                    table.ForeignKey(
                        name: "FK_merchelloMarketCountries_merchelloMarkets_MarketId",
                        column: x => x.MarketId,
                        principalTable: "merchelloMarkets",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "merchelloPriceListAssignments",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PriceListId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AssignmentType = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    MarketId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    CustomerSegmentId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    MemberGroupKey = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    MemberGroupName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloPriceListAssignments", x => x.Id);
                    table.ForeignKey(
                        name: "FK_merchelloPriceListAssignments_merchelloPriceLists_PriceListId",
                        column: x => x.PriceListId,
                        principalTable: "merchelloPriceLists",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "merchelloPriceListEntries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PriceListId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProductId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CurrencyCode = table.Column<string>(type: "nvarchar(3)", maxLength: 3, nullable: false),
                    Price = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    CompareAtPrice = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: true),
                    MinQuantity = table.Column<int>(type: "int", nullable: false, defaultValue: 1),
                    PricesIncludeTax = table.Column<bool>(type: "bit", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloPriceListEntries", x => x.Id);
                    table.ForeignKey(
                        name: "FK_merchelloPriceListEntries_merchelloPriceLists_PriceListId",
                        column: x => x.PriceListId,
                        principalTable: "merchelloPriceLists",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_merchelloEmailConfigurationTranslations_EmailConfigurationId_Culture",
                table: "merchelloEmailConfigurationTranslations",
                columns: new[] { "EmailConfigurationId", "Culture" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloMarketCountries_CountryCode",
                table: "merchelloMarketCountries",
                column: "CountryCode");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloMarkets_Alias_Global",
                table: "merchelloMarkets",
                column: "Alias",
                unique: true,
                filter: "[StoreId] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloMarkets_IsActive_SortOrder",
                table: "merchelloMarkets",
                columns: new[] { "IsActive", "SortOrder" });

            migrationBuilder.CreateIndex(
                name: "IX_merchelloMarkets_StoreId",
                table: "merchelloMarkets",
                column: "StoreId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloMarkets_StoreId_Alias",
                table: "merchelloMarkets",
                columns: new[] { "StoreId", "Alias" },
                unique: true,
                filter: "[StoreId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloPriceListAssignments_CustomerSegmentId",
                table: "merchelloPriceListAssignments",
                column: "CustomerSegmentId",
                filter: "[CustomerSegmentId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloPriceListAssignments_MarketId",
                table: "merchelloPriceListAssignments",
                column: "MarketId",
                filter: "[MarketId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloPriceListAssignments_MemberGroupKey",
                table: "merchelloPriceListAssignments",
                column: "MemberGroupKey",
                filter: "[MemberGroupKey] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloPriceListAssignments_PriceListId",
                table: "merchelloPriceListAssignments",
                column: "PriceListId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloPriceListEntries_List_Product_Currency_MinQty",
                table: "merchelloPriceListEntries",
                columns: new[] { "PriceListId", "ProductId", "CurrencyCode", "MinQuantity" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloPriceListEntries_ProductId_CurrencyCode",
                table: "merchelloPriceListEntries",
                columns: new[] { "ProductId", "CurrencyCode" });

            migrationBuilder.CreateIndex(
                name: "IX_merchelloPriceLists_Alias_Global",
                table: "merchelloPriceLists",
                column: "Alias",
                unique: true,
                filter: "[StoreId] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloPriceLists_IsActive_Priority",
                table: "merchelloPriceLists",
                columns: new[] { "IsActive", "Priority" });

            migrationBuilder.CreateIndex(
                name: "IX_merchelloPriceLists_StoreId",
                table: "merchelloPriceLists",
                column: "StoreId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloPriceLists_StoreId_Alias",
                table: "merchelloPriceLists",
                columns: new[] { "StoreId", "Alias" },
                unique: true,
                filter: "[StoreId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductCollectionTranslations_ProductCollectionId_Culture",
                table: "merchelloProductCollectionTranslations",
                columns: new[] { "ProductCollectionId", "Culture" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductFilterTranslations_ProductFilterId_Culture",
                table: "merchelloProductFilterTranslations",
                columns: new[] { "ProductFilterId", "Culture" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductOptionTranslations_ProductOptionId_Culture",
                table: "merchelloProductOptionTranslations",
                columns: new[] { "ProductOptionId", "Culture" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductOptionTranslations_ProductRootId",
                table: "merchelloProductOptionTranslations",
                column: "ProductRootId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductOptionValueTranslations_ProductOptionValueId_Culture",
                table: "merchelloProductOptionValueTranslations",
                columns: new[] { "ProductOptionValueId", "Culture" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductOptionValueTranslations_ProductRootId",
                table: "merchelloProductOptionValueTranslations",
                column: "ProductRootId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductRootTranslations_Culture_RootUrl",
                table: "merchelloProductRootTranslations",
                columns: new[] { "Culture", "RootUrl" },
                filter: "[RootUrl] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductRootTranslations_ProductRootId_Culture",
                table: "merchelloProductRootTranslations",
                columns: new[] { "ProductRootId", "Culture" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloShippingOptionTranslations_ShippingOptionId_Culture",
                table: "merchelloShippingOptionTranslations",
                columns: new[] { "ShippingOptionId", "Culture" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "merchelloEmailConfigurationTranslations");

            migrationBuilder.DropTable(
                name: "merchelloMarketCountries");

            migrationBuilder.DropTable(
                name: "merchelloPriceListAssignments");

            migrationBuilder.DropTable(
                name: "merchelloPriceListEntries");

            migrationBuilder.DropTable(
                name: "merchelloProductCollectionTranslations");

            migrationBuilder.DropTable(
                name: "merchelloProductFilterTranslations");

            migrationBuilder.DropTable(
                name: "merchelloProductOptionTranslations");

            migrationBuilder.DropTable(
                name: "merchelloProductOptionValueTranslations");

            migrationBuilder.DropTable(
                name: "merchelloProductRootTranslations");

            migrationBuilder.DropTable(
                name: "merchelloShippingOptionTranslations");

            migrationBuilder.DropTable(
                name: "merchelloMarkets");

            migrationBuilder.DropTable(
                name: "merchelloPriceLists");

            migrationBuilder.DropColumn(
                name: "EnableCrossBorderDynamicVat",
                table: "merchelloStores");

            migrationBuilder.DropColumn(
                name: "HomeTaxCountryCode",
                table: "merchelloStores");

            migrationBuilder.DropColumn(
                name: "PricesIncludeTax",
                table: "merchelloStores");

            migrationBuilder.DropColumn(
                name: "ShippingPricesIncludeTax",
                table: "merchelloStores");

            migrationBuilder.DropColumn(
                name: "PresentmentUnitPriceOverride",
                table: "merchelloLineItems");

            migrationBuilder.DropColumn(
                name: "PriceListId",
                table: "merchelloLineItems");

            migrationBuilder.DropColumn(
                name: "Culture",
                table: "merchelloInvoices");

            migrationBuilder.DropColumn(
                name: "MarketId",
                table: "merchelloInvoices");

            migrationBuilder.DropColumn(
                name: "PricesIncludeTax",
                table: "merchelloInvoices");

            migrationBuilder.DropColumn(
                name: "PreferredCulture",
                table: "merchelloCustomers");

            migrationBuilder.DropColumn(
                name: "Culture",
                table: "merchelloBaskets");

            migrationBuilder.DropColumn(
                name: "MarketId",
                table: "merchelloBaskets");

            migrationBuilder.DropColumn(
                name: "PricesIncludeTax",
                table: "merchelloBaskets");

            migrationBuilder.DropColumn(
                name: "Culture",
                table: "merchelloAbandonedCheckouts");
        }
    }
}
