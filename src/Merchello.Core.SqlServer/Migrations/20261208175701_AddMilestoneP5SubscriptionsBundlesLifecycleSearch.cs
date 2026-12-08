using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class AddMilestoneP5SubscriptionsBundlesLifecycleSearch : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "CancelAtPeriodEnd",
                table: "merchelloSubscriptions",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<Guid>(
                name: "SavedPaymentMethodId",
                table: "merchelloSubscriptions",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "StoreId",
                table: "merchelloSubscriptions",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "HeadlessCatalogRequireApiKey",
                table: "merchelloStores",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "BundleFulfilmentMode",
                table: "merchelloProducts",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "IsBundle",
                table: "merchelloProducts",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "PublishAtUtc",
                table: "merchelloProductRoots",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Status",
                table: "merchelloProductRoots",
                type: "int",
                nullable: false,
                defaultValue: 10);

            migrationBuilder.AddColumn<DateTime>(
                name: "UnpublishAtUtc",
                table: "merchelloProductRoots",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CustomPropertiesJson",
                table: "merchelloOrders",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProtectedExtendedDataJson",
                table: "merchelloOrders",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CustomPropertiesJson",
                table: "merchelloLineItems",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProtectedExtendedDataJson",
                table: "merchelloLineItems",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CustomPropertiesJson",
                table: "merchelloBaskets",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProtectedExtendedDataJson",
                table: "merchelloBaskets",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "merchelloProductBundleComponents",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    BundleProductId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ComponentProductId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Quantity = table.Column<int>(type: "int", nullable: false, defaultValue: 1),
                    IsOptional = table.Column<bool>(type: "bit", nullable: false, defaultValue: false),
                    PriceAdjustment = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: true),
                    SortOrder = table.Column<int>(type: "int", nullable: false, defaultValue: 0)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloProductBundleComponents", x => x.Id);
                    table.ForeignKey(
                        name: "FK_merchelloProductBundleComponents_merchelloProducts_BundleProductId",
                        column: x => x.BundleProductId,
                        principalTable: "merchelloProducts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_merchelloProductBundleComponents_merchelloProducts_ComponentProductId",
                        column: x => x.ComponentProductId,
                        principalTable: "merchelloProducts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_merchelloSubscriptions_StoreId",
                table: "merchelloSubscriptions",
                column: "StoreId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloSubscriptionInvoices_SubscriptionId_ProviderInvoiceId",
                table: "merchelloSubscriptionInvoices",
                columns: new[] { "SubscriptionId", "ProviderInvoiceId" },
                unique: true,
                filter: "[ProviderInvoiceId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductRoots_Status",
                table: "merchelloProductRoots",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductBundleComponents_BundleProductId",
                table: "merchelloProductBundleComponents",
                column: "BundleProductId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductBundleComponents_BundleProductId_ComponentProductId",
                table: "merchelloProductBundleComponents",
                columns: new[] { "BundleProductId", "ComponentProductId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductBundleComponents_ComponentProductId",
                table: "merchelloProductBundleComponents",
                column: "ComponentProductId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "merchelloProductBundleComponents");

            migrationBuilder.DropIndex(
                name: "IX_merchelloSubscriptions_StoreId",
                table: "merchelloSubscriptions");

            migrationBuilder.DropIndex(
                name: "IX_merchelloSubscriptionInvoices_SubscriptionId_ProviderInvoiceId",
                table: "merchelloSubscriptionInvoices");

            migrationBuilder.DropIndex(
                name: "IX_merchelloProductRoots_Status",
                table: "merchelloProductRoots");

            migrationBuilder.DropColumn(
                name: "CancelAtPeriodEnd",
                table: "merchelloSubscriptions");

            migrationBuilder.DropColumn(
                name: "SavedPaymentMethodId",
                table: "merchelloSubscriptions");

            migrationBuilder.DropColumn(
                name: "StoreId",
                table: "merchelloSubscriptions");

            migrationBuilder.DropColumn(
                name: "HeadlessCatalogRequireApiKey",
                table: "merchelloStores");

            migrationBuilder.DropColumn(
                name: "BundleFulfilmentMode",
                table: "merchelloProducts");

            migrationBuilder.DropColumn(
                name: "IsBundle",
                table: "merchelloProducts");

            migrationBuilder.DropColumn(
                name: "PublishAtUtc",
                table: "merchelloProductRoots");

            migrationBuilder.DropColumn(
                name: "Status",
                table: "merchelloProductRoots");

            migrationBuilder.DropColumn(
                name: "UnpublishAtUtc",
                table: "merchelloProductRoots");

            migrationBuilder.DropColumn(
                name: "CustomPropertiesJson",
                table: "merchelloOrders");

            migrationBuilder.DropColumn(
                name: "ProtectedExtendedDataJson",
                table: "merchelloOrders");

            migrationBuilder.DropColumn(
                name: "CustomPropertiesJson",
                table: "merchelloLineItems");

            migrationBuilder.DropColumn(
                name: "ProtectedExtendedDataJson",
                table: "merchelloLineItems");

            migrationBuilder.DropColumn(
                name: "CustomPropertiesJson",
                table: "merchelloBaskets");

            migrationBuilder.DropColumn(
                name: "ProtectedExtendedDataJson",
                table: "merchelloBaskets");
        }
    }
}
