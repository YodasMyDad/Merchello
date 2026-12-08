using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class AddMilestoneP3MultiStore : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_merchelloShippingTaxOverrides_CountryCode_CountryOnly",
                table: "merchelloShippingTaxOverrides");

            migrationBuilder.DropIndex(
                name: "IX_merchelloShippingTaxOverrides_CountryCode_StateOrProvinceCode",
                table: "merchelloShippingTaxOverrides");

            migrationBuilder.DropIndex(
                name: "IX_merchelloProviderConfigurations_ProviderType_ProviderKey",
                table: "merchelloProviderConfigurations");

            migrationBuilder.DropIndex(
                name: "IX_merchelloProductFeeds_Slug",
                table: "merchelloProductFeeds");

            migrationBuilder.DropIndex(
                name: "IX_merchelloInvoices_InvoiceNumber",
                table: "merchelloInvoices");

            migrationBuilder.DropIndex(
                name: "IX_merchelloGiftCards_Code",
                table: "merchelloGiftCards");

            migrationBuilder.DropIndex(
                name: "IX_merchelloDraftOrders_DraftNumber",
                table: "merchelloDraftOrders");

            migrationBuilder.DropIndex(
                name: "IX_merchelloDocumentTemplates_Alias",
                table: "merchelloDocumentTemplates");

            migrationBuilder.DropIndex(
                name: "IX_merchelloDiscounts_Code",
                table: "merchelloDiscounts");

            migrationBuilder.DropIndex(
                name: "IX_merchelloDiscountCouponCodes_Code",
                table: "merchelloDiscountCouponCodes");

            migrationBuilder.DropIndex(
                name: "IX_merchelloCustomOrderStatuses_Alias",
                table: "merchelloCustomOrderStatuses");

            migrationBuilder.AddColumn<Guid>(
                name: "StoreId",
                table: "merchelloWebhookSubscriptions",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "StoreId",
                table: "merchelloUpsellRules",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AllowedUserGroupKeysJson",
                table: "merchelloStores",
                type: "nvarchar(max)",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "DisplayName",
                table: "merchelloStores",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<bool>(
                name: "IsActive",
                table: "merchelloStores",
                type: "bit",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsDefault",
                table: "merchelloStores",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "RestrictCatalogToAssignedProducts",
                table: "merchelloStores",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "RestrictWarehousesToAssigned",
                table: "merchelloStores",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "SortOrder",
                table: "merchelloStores",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<Guid>(
                name: "StoreId",
                table: "merchelloShippingTaxOverrides",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "StoreId",
                table: "merchelloProviderConfigurations",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "StoreId",
                table: "merchelloProductFeeds",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "StoreId",
                table: "merchelloOutboundDeliveries",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "StoreId",
                table: "merchelloOrders",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "StoreId",
                table: "merchelloMcpOAuthGrants",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "StoreId",
                table: "merchelloMcpApiKeys",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "StoreId",
                table: "merchelloMcpActionProposals",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "StoreId",
                table: "merchelloInvoices",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "StoreId",
                table: "merchelloGiftCards",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "StoreId",
                table: "merchelloEmailConfigurations",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "StoreId",
                table: "merchelloDraftOrders",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "StoreId",
                table: "merchelloDiscounts",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "StoreId",
                table: "merchelloDiscountCouponCodes",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "StoreId",
                table: "merchelloCustomOrderStatuses",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "StoreId",
                table: "merchelloBaskets",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "StoreId",
                table: "merchelloAbandonedCheckouts",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "merchelloStoreDomains",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    StoreId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    UmbracoRootKey = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Hostname = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: true),
                    PathPrefix = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: true),
                    Culture = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: true),
                    IsPrimary = table.Column<bool>(type: "bit", nullable: false, defaultValue: false),
                    DateCreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    DateUpdatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloStoreDomains", x => x.Id);
                    table.ForeignKey(
                        name: "FK_merchelloStoreDomains_merchelloStores_StoreId",
                        column: x => x.StoreId,
                        principalTable: "merchelloStores",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "merchelloStoreProducts",
                columns: table => new
                {
                    StoreId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProductRootId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DateCreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloStoreProducts", x => new { x.StoreId, x.ProductRootId });
                    table.ForeignKey(
                        name: "FK_merchelloStoreProducts_merchelloProductRoots_ProductRootId",
                        column: x => x.ProductRootId,
                        principalTable: "merchelloProductRoots",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_merchelloStoreProducts_merchelloStores_StoreId",
                        column: x => x.StoreId,
                        principalTable: "merchelloStores",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "merchelloStoreWarehouses",
                columns: table => new
                {
                    StoreId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    WarehouseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SortOrder = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    DateCreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloStoreWarehouses", x => new { x.StoreId, x.WarehouseId });
                    table.ForeignKey(
                        name: "FK_merchelloStoreWarehouses_merchelloStores_StoreId",
                        column: x => x.StoreId,
                        principalTable: "merchelloStores",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_merchelloStoreWarehouses_merchelloWarehouses_WarehouseId",
                        column: x => x.WarehouseId,
                        principalTable: "merchelloWarehouses",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_merchelloWebhookSubscriptions_StoreId",
                table: "merchelloWebhookSubscriptions",
                column: "StoreId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloUpsellRules_StoreId",
                table: "merchelloUpsellRules",
                column: "StoreId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloStores_IsActive_SortOrder",
                table: "merchelloStores",
                columns: new[] { "IsActive", "SortOrder" });

            migrationBuilder.CreateIndex(
                name: "IX_merchelloStores_IsDefault",
                table: "merchelloStores",
                column: "IsDefault");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloShippingTaxOverrides_Global_Country_State",
                table: "merchelloShippingTaxOverrides",
                columns: new[] { "CountryCode", "StateOrProvinceCode" },
                unique: true,
                filter: "[StoreId] IS NULL AND [StateOrProvinceCode] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloShippingTaxOverrides_Global_CountryOnly",
                table: "merchelloShippingTaxOverrides",
                column: "CountryCode",
                unique: true,
                filter: "[StoreId] IS NULL AND [StateOrProvinceCode] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloShippingTaxOverrides_Store_Country_State",
                table: "merchelloShippingTaxOverrides",
                columns: new[] { "StoreId", "CountryCode", "StateOrProvinceCode" },
                unique: true,
                filter: "[StoreId] IS NOT NULL AND [StateOrProvinceCode] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloShippingTaxOverrides_Store_CountryOnly",
                table: "merchelloShippingTaxOverrides",
                columns: new[] { "StoreId", "CountryCode" },
                unique: true,
                filter: "[StoreId] IS NOT NULL AND [StateOrProvinceCode] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloShippingTaxOverrides_StoreId",
                table: "merchelloShippingTaxOverrides",
                column: "StoreId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProviderConfigurations_ProviderType_ProviderKey_Global",
                table: "merchelloProviderConfigurations",
                columns: new[] { "ProviderType", "ProviderKey" },
                unique: true,
                filter: "[StoreId] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProviderConfigurations_StoreId",
                table: "merchelloProviderConfigurations",
                column: "StoreId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProviderConfigurations_StoreId_ProviderType_ProviderKey",
                table: "merchelloProviderConfigurations",
                columns: new[] { "StoreId", "ProviderType", "ProviderKey" },
                unique: true,
                filter: "[StoreId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductFeeds_Slug_Global",
                table: "merchelloProductFeeds",
                column: "Slug",
                unique: true,
                filter: "[StoreId] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductFeeds_StoreId",
                table: "merchelloProductFeeds",
                column: "StoreId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductFeeds_StoreId_Slug",
                table: "merchelloProductFeeds",
                columns: new[] { "StoreId", "Slug" },
                unique: true,
                filter: "[StoreId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloOutboundDeliveries_StoreId",
                table: "merchelloOutboundDeliveries",
                column: "StoreId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloOrders_StoreId",
                table: "merchelloOrders",
                column: "StoreId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloMcpOAuthGrants_StoreId",
                table: "merchelloMcpOAuthGrants",
                column: "StoreId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloMcpApiKeys_StoreId",
                table: "merchelloMcpApiKeys",
                column: "StoreId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloMcpActionProposals_StoreId",
                table: "merchelloMcpActionProposals",
                column: "StoreId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloInvoices_InvoiceNumber_Global",
                table: "merchelloInvoices",
                column: "InvoiceNumber",
                unique: true,
                filter: "[StoreId] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloInvoices_StoreId",
                table: "merchelloInvoices",
                column: "StoreId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloInvoices_StoreId_InvoiceNumber",
                table: "merchelloInvoices",
                columns: new[] { "StoreId", "InvoiceNumber" },
                unique: true,
                filter: "[StoreId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloGiftCards_Code_Global",
                table: "merchelloGiftCards",
                column: "Code",
                unique: true,
                filter: "[StoreId] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloGiftCards_StoreId",
                table: "merchelloGiftCards",
                column: "StoreId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloGiftCards_StoreId_Code",
                table: "merchelloGiftCards",
                columns: new[] { "StoreId", "Code" },
                unique: true,
                filter: "[StoreId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloEmailConfigurations_StoreId",
                table: "merchelloEmailConfigurations",
                column: "StoreId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDraftOrders_DraftNumber_Global",
                table: "merchelloDraftOrders",
                column: "DraftNumber",
                unique: true,
                filter: "[StoreId] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDraftOrders_StoreId",
                table: "merchelloDraftOrders",
                column: "StoreId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDraftOrders_StoreId_DraftNumber",
                table: "merchelloDraftOrders",
                columns: new[] { "StoreId", "DraftNumber" },
                unique: true,
                filter: "[StoreId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDocumentTemplates_Alias_Global",
                table: "merchelloDocumentTemplates",
                column: "Alias",
                unique: true,
                filter: "[StoreId] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDocumentTemplates_StoreId_Alias",
                table: "merchelloDocumentTemplates",
                columns: new[] { "StoreId", "Alias" },
                unique: true,
                filter: "[StoreId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDiscounts_Code_Global",
                table: "merchelloDiscounts",
                column: "Code",
                unique: true,
                filter: "[Code] IS NOT NULL AND [StoreId] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDiscounts_StoreId",
                table: "merchelloDiscounts",
                column: "StoreId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDiscounts_StoreId_Code",
                table: "merchelloDiscounts",
                columns: new[] { "StoreId", "Code" },
                unique: true,
                filter: "[Code] IS NOT NULL AND [StoreId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDiscountCouponCodes_Code_Global",
                table: "merchelloDiscountCouponCodes",
                column: "Code",
                unique: true,
                filter: "[StoreId] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDiscountCouponCodes_StoreId",
                table: "merchelloDiscountCouponCodes",
                column: "StoreId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDiscountCouponCodes_StoreId_Code",
                table: "merchelloDiscountCouponCodes",
                columns: new[] { "StoreId", "Code" },
                unique: true,
                filter: "[StoreId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloCustomOrderStatuses_Alias_Global",
                table: "merchelloCustomOrderStatuses",
                column: "Alias",
                unique: true,
                filter: "[StoreId] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloCustomOrderStatuses_StoreId",
                table: "merchelloCustomOrderStatuses",
                column: "StoreId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloCustomOrderStatuses_StoreId_Alias",
                table: "merchelloCustomOrderStatuses",
                columns: new[] { "StoreId", "Alias" },
                unique: true,
                filter: "[StoreId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloBaskets_StoreId",
                table: "merchelloBaskets",
                column: "StoreId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloAbandonedCheckouts_StoreId",
                table: "merchelloAbandonedCheckouts",
                column: "StoreId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloStoreDomains_Hostname",
                table: "merchelloStoreDomains",
                column: "Hostname",
                filter: "[Hostname] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloStoreDomains_StoreId",
                table: "merchelloStoreDomains",
                column: "StoreId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloStoreDomains_UmbracoRootKey",
                table: "merchelloStoreDomains",
                column: "UmbracoRootKey",
                filter: "[UmbracoRootKey] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloStoreProducts_ProductRootId",
                table: "merchelloStoreProducts",
                column: "ProductRootId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloStoreWarehouses_WarehouseId",
                table: "merchelloStoreWarehouses",
                column: "WarehouseId");

            migrationBuilder.Sql(
                """
                UPDATE [merchelloStores]
                SET [IsDefault] = 1
                WHERE [StoreKey] = 'default';
                UPDATE [merchelloStores]
                SET [DisplayName] = CASE WHEN [StoreName] <> '' THEN [StoreName] ELSE 'Default Store' END
                WHERE [DisplayName] = '';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "merchelloStoreDomains");

            migrationBuilder.DropTable(
                name: "merchelloStoreProducts");

            migrationBuilder.DropTable(
                name: "merchelloStoreWarehouses");

            migrationBuilder.DropIndex(
                name: "IX_merchelloWebhookSubscriptions_StoreId",
                table: "merchelloWebhookSubscriptions");

            migrationBuilder.DropIndex(
                name: "IX_merchelloUpsellRules_StoreId",
                table: "merchelloUpsellRules");

            migrationBuilder.DropIndex(
                name: "IX_merchelloStores_IsActive_SortOrder",
                table: "merchelloStores");

            migrationBuilder.DropIndex(
                name: "IX_merchelloStores_IsDefault",
                table: "merchelloStores");

            migrationBuilder.DropIndex(
                name: "IX_merchelloShippingTaxOverrides_Global_Country_State",
                table: "merchelloShippingTaxOverrides");

            migrationBuilder.DropIndex(
                name: "IX_merchelloShippingTaxOverrides_Global_CountryOnly",
                table: "merchelloShippingTaxOverrides");

            migrationBuilder.DropIndex(
                name: "IX_merchelloShippingTaxOverrides_Store_Country_State",
                table: "merchelloShippingTaxOverrides");

            migrationBuilder.DropIndex(
                name: "IX_merchelloShippingTaxOverrides_Store_CountryOnly",
                table: "merchelloShippingTaxOverrides");

            migrationBuilder.DropIndex(
                name: "IX_merchelloShippingTaxOverrides_StoreId",
                table: "merchelloShippingTaxOverrides");

            migrationBuilder.DropIndex(
                name: "IX_merchelloProviderConfigurations_ProviderType_ProviderKey_Global",
                table: "merchelloProviderConfigurations");

            migrationBuilder.DropIndex(
                name: "IX_merchelloProviderConfigurations_StoreId",
                table: "merchelloProviderConfigurations");

            migrationBuilder.DropIndex(
                name: "IX_merchelloProviderConfigurations_StoreId_ProviderType_ProviderKey",
                table: "merchelloProviderConfigurations");

            migrationBuilder.DropIndex(
                name: "IX_merchelloProductFeeds_Slug_Global",
                table: "merchelloProductFeeds");

            migrationBuilder.DropIndex(
                name: "IX_merchelloProductFeeds_StoreId",
                table: "merchelloProductFeeds");

            migrationBuilder.DropIndex(
                name: "IX_merchelloProductFeeds_StoreId_Slug",
                table: "merchelloProductFeeds");

            migrationBuilder.DropIndex(
                name: "IX_merchelloOutboundDeliveries_StoreId",
                table: "merchelloOutboundDeliveries");

            migrationBuilder.DropIndex(
                name: "IX_merchelloOrders_StoreId",
                table: "merchelloOrders");

            migrationBuilder.DropIndex(
                name: "IX_merchelloMcpOAuthGrants_StoreId",
                table: "merchelloMcpOAuthGrants");

            migrationBuilder.DropIndex(
                name: "IX_merchelloMcpApiKeys_StoreId",
                table: "merchelloMcpApiKeys");

            migrationBuilder.DropIndex(
                name: "IX_merchelloMcpActionProposals_StoreId",
                table: "merchelloMcpActionProposals");

            migrationBuilder.DropIndex(
                name: "IX_merchelloInvoices_InvoiceNumber_Global",
                table: "merchelloInvoices");

            migrationBuilder.DropIndex(
                name: "IX_merchelloInvoices_StoreId",
                table: "merchelloInvoices");

            migrationBuilder.DropIndex(
                name: "IX_merchelloInvoices_StoreId_InvoiceNumber",
                table: "merchelloInvoices");

            migrationBuilder.DropIndex(
                name: "IX_merchelloGiftCards_Code_Global",
                table: "merchelloGiftCards");

            migrationBuilder.DropIndex(
                name: "IX_merchelloGiftCards_StoreId",
                table: "merchelloGiftCards");

            migrationBuilder.DropIndex(
                name: "IX_merchelloGiftCards_StoreId_Code",
                table: "merchelloGiftCards");

            migrationBuilder.DropIndex(
                name: "IX_merchelloEmailConfigurations_StoreId",
                table: "merchelloEmailConfigurations");

            migrationBuilder.DropIndex(
                name: "IX_merchelloDraftOrders_DraftNumber_Global",
                table: "merchelloDraftOrders");

            migrationBuilder.DropIndex(
                name: "IX_merchelloDraftOrders_StoreId",
                table: "merchelloDraftOrders");

            migrationBuilder.DropIndex(
                name: "IX_merchelloDraftOrders_StoreId_DraftNumber",
                table: "merchelloDraftOrders");

            migrationBuilder.DropIndex(
                name: "IX_merchelloDocumentTemplates_Alias_Global",
                table: "merchelloDocumentTemplates");

            migrationBuilder.DropIndex(
                name: "IX_merchelloDocumentTemplates_StoreId_Alias",
                table: "merchelloDocumentTemplates");

            migrationBuilder.DropIndex(
                name: "IX_merchelloDiscounts_Code_Global",
                table: "merchelloDiscounts");

            migrationBuilder.DropIndex(
                name: "IX_merchelloDiscounts_StoreId",
                table: "merchelloDiscounts");

            migrationBuilder.DropIndex(
                name: "IX_merchelloDiscounts_StoreId_Code",
                table: "merchelloDiscounts");

            migrationBuilder.DropIndex(
                name: "IX_merchelloDiscountCouponCodes_Code_Global",
                table: "merchelloDiscountCouponCodes");

            migrationBuilder.DropIndex(
                name: "IX_merchelloDiscountCouponCodes_StoreId",
                table: "merchelloDiscountCouponCodes");

            migrationBuilder.DropIndex(
                name: "IX_merchelloDiscountCouponCodes_StoreId_Code",
                table: "merchelloDiscountCouponCodes");

            migrationBuilder.DropIndex(
                name: "IX_merchelloCustomOrderStatuses_Alias_Global",
                table: "merchelloCustomOrderStatuses");

            migrationBuilder.DropIndex(
                name: "IX_merchelloCustomOrderStatuses_StoreId",
                table: "merchelloCustomOrderStatuses");

            migrationBuilder.DropIndex(
                name: "IX_merchelloCustomOrderStatuses_StoreId_Alias",
                table: "merchelloCustomOrderStatuses");

            migrationBuilder.DropIndex(
                name: "IX_merchelloBaskets_StoreId",
                table: "merchelloBaskets");

            migrationBuilder.DropIndex(
                name: "IX_merchelloAbandonedCheckouts_StoreId",
                table: "merchelloAbandonedCheckouts");

            migrationBuilder.DropColumn(
                name: "StoreId",
                table: "merchelloWebhookSubscriptions");

            migrationBuilder.DropColumn(
                name: "StoreId",
                table: "merchelloUpsellRules");

            migrationBuilder.DropColumn(
                name: "AllowedUserGroupKeysJson",
                table: "merchelloStores");

            migrationBuilder.DropColumn(
                name: "DisplayName",
                table: "merchelloStores");

            migrationBuilder.DropColumn(
                name: "IsActive",
                table: "merchelloStores");

            migrationBuilder.DropColumn(
                name: "IsDefault",
                table: "merchelloStores");

            migrationBuilder.DropColumn(
                name: "RestrictCatalogToAssignedProducts",
                table: "merchelloStores");

            migrationBuilder.DropColumn(
                name: "RestrictWarehousesToAssigned",
                table: "merchelloStores");

            migrationBuilder.DropColumn(
                name: "SortOrder",
                table: "merchelloStores");

            migrationBuilder.DropColumn(
                name: "StoreId",
                table: "merchelloShippingTaxOverrides");

            migrationBuilder.DropColumn(
                name: "StoreId",
                table: "merchelloProviderConfigurations");

            migrationBuilder.DropColumn(
                name: "StoreId",
                table: "merchelloProductFeeds");

            migrationBuilder.DropColumn(
                name: "StoreId",
                table: "merchelloOutboundDeliveries");

            migrationBuilder.DropColumn(
                name: "StoreId",
                table: "merchelloOrders");

            migrationBuilder.DropColumn(
                name: "StoreId",
                table: "merchelloMcpOAuthGrants");

            migrationBuilder.DropColumn(
                name: "StoreId",
                table: "merchelloMcpApiKeys");

            migrationBuilder.DropColumn(
                name: "StoreId",
                table: "merchelloMcpActionProposals");

            migrationBuilder.DropColumn(
                name: "StoreId",
                table: "merchelloInvoices");

            migrationBuilder.DropColumn(
                name: "StoreId",
                table: "merchelloGiftCards");

            migrationBuilder.DropColumn(
                name: "StoreId",
                table: "merchelloEmailConfigurations");

            migrationBuilder.DropColumn(
                name: "StoreId",
                table: "merchelloDraftOrders");

            migrationBuilder.DropColumn(
                name: "StoreId",
                table: "merchelloDiscounts");

            migrationBuilder.DropColumn(
                name: "StoreId",
                table: "merchelloDiscountCouponCodes");

            migrationBuilder.DropColumn(
                name: "StoreId",
                table: "merchelloCustomOrderStatuses");

            migrationBuilder.DropColumn(
                name: "StoreId",
                table: "merchelloBaskets");

            migrationBuilder.DropColumn(
                name: "StoreId",
                table: "merchelloAbandonedCheckouts");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloShippingTaxOverrides_CountryCode_CountryOnly",
                table: "merchelloShippingTaxOverrides",
                column: "CountryCode",
                unique: true,
                filter: "[StateOrProvinceCode] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloShippingTaxOverrides_CountryCode_StateOrProvinceCode",
                table: "merchelloShippingTaxOverrides",
                columns: new[] { "CountryCode", "StateOrProvinceCode" },
                unique: true,
                filter: "[StateOrProvinceCode] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProviderConfigurations_ProviderType_ProviderKey",
                table: "merchelloProviderConfigurations",
                columns: new[] { "ProviderType", "ProviderKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductFeeds_Slug",
                table: "merchelloProductFeeds",
                column: "Slug",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloInvoices_InvoiceNumber",
                table: "merchelloInvoices",
                column: "InvoiceNumber",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloGiftCards_Code",
                table: "merchelloGiftCards",
                column: "Code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDraftOrders_DraftNumber",
                table: "merchelloDraftOrders",
                column: "DraftNumber",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDocumentTemplates_Alias",
                table: "merchelloDocumentTemplates",
                column: "Alias",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDiscounts_Code",
                table: "merchelloDiscounts",
                column: "Code",
                unique: true,
                filter: "[Code] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDiscountCouponCodes_Code",
                table: "merchelloDiscountCouponCodes",
                column: "Code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloCustomOrderStatuses_Alias",
                table: "merchelloCustomOrderStatuses",
                column: "Alias",
                unique: true);
        }
    }
}
