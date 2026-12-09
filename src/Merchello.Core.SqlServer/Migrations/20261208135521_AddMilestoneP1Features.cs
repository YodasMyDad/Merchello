using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class AddMilestoneP1Features : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "FreezeBasketPrices",
                table: "merchelloStores",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "InvoiceNumberTemplate",
                table: "merchelloStores",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "MeasurementSystem",
                table: "merchelloStores",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "OrderRoundingMode",
                table: "merchelloStores",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "PriceFreezeDurationMinutes",
                table: "merchelloStores",
                type: "int",
                nullable: false,
                defaultValue: 1440);

            migrationBuilder.AddColumn<int>(
                name: "TaxCalculationSource",
                table: "merchelloStores",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "ShippingPriceTiersJson",
                table: "merchelloShippingOptions",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ShippingQuantityTiersJson",
                table: "merchelloShippingOptions",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "CustomOrderStatusId",
                table: "merchelloOrders",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "FrozenUnitPrice",
                table: "merchelloLineItems",
                type: "decimal(18,4)",
                precision: 18,
                scale: 4,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "PriceFrozenAtUtc",
                table: "merchelloLineItems",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "PaymentFee",
                table: "merchelloInvoices",
                type: "decimal(18,4)",
                precision: 18,
                scale: 4,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "PaymentFeeInStoreCurrency",
                table: "merchelloInvoices",
                type: "decimal(18,4)",
                precision: 18,
                scale: 4,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "PaymentFee",
                table: "merchelloBaskets",
                type: "decimal(18,4)",
                precision: 18,
                scale: 4,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "merchelloCustomOrderStatuses",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Alias = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    ColorHex = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false, defaultValue: "#3544B1"),
                    MappedOrderStatus = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    SortOrder = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    IsActive = table.Column<bool>(type: "bit", nullable: false, defaultValue: true),
                    TriggerEmailTopic = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    TriggerWebhookTopic = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    DateCreated = table.Column<DateTime>(type: "datetime2", nullable: false),
                    DateUpdated = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloCustomOrderStatuses", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "merchelloDocumentTemplates",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    StoreId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    TemplateType = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    EntityType = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    Alias = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Description = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    ViewPath = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    TemplateContent = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    OutputFormat = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    IsDefault = table.Column<bool>(type: "bit", nullable: false, defaultValue: false),
                    IsEnabled = table.Column<bool>(type: "bit", nullable: false, defaultValue: true),
                    SortOrder = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    DateCreated = table.Column<DateTime>(type: "datetime2", nullable: false),
                    DateUpdated = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloDocumentTemplates", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_merchelloOrders_CustomOrderStatusId",
                table: "merchelloOrders",
                column: "CustomOrderStatusId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloCustomOrderStatuses_Alias",
                table: "merchelloCustomOrderStatuses",
                column: "Alias",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloCustomOrderStatuses_IsActive_SortOrder",
                table: "merchelloCustomOrderStatuses",
                columns: new[] { "IsActive", "SortOrder" });

            migrationBuilder.CreateIndex(
                name: "IX_merchelloCustomOrderStatuses_MappedOrderStatus",
                table: "merchelloCustomOrderStatuses",
                column: "MappedOrderStatus");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDocumentTemplates_Alias",
                table: "merchelloDocumentTemplates",
                column: "Alias",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDocumentTemplates_StoreId",
                table: "merchelloDocumentTemplates",
                column: "StoreId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDocumentTemplates_TemplateType_EntityType_IsEnabled_SortOrder",
                table: "merchelloDocumentTemplates",
                columns: new[] { "TemplateType", "EntityType", "IsEnabled", "SortOrder" });

            migrationBuilder.AddForeignKey(
                name: "FK_merchelloOrders_merchelloCustomOrderStatuses_CustomOrderStatusId",
                table: "merchelloOrders",
                column: "CustomOrderStatusId",
                principalTable: "merchelloCustomOrderStatuses",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_merchelloOrders_merchelloCustomOrderStatuses_CustomOrderStatusId",
                table: "merchelloOrders");

            migrationBuilder.DropTable(
                name: "merchelloCustomOrderStatuses");

            migrationBuilder.DropTable(
                name: "merchelloDocumentTemplates");

            migrationBuilder.DropIndex(
                name: "IX_merchelloOrders_CustomOrderStatusId",
                table: "merchelloOrders");

            migrationBuilder.DropColumn(
                name: "FreezeBasketPrices",
                table: "merchelloStores");

            migrationBuilder.DropColumn(
                name: "InvoiceNumberTemplate",
                table: "merchelloStores");

            migrationBuilder.DropColumn(
                name: "MeasurementSystem",
                table: "merchelloStores");

            migrationBuilder.DropColumn(
                name: "OrderRoundingMode",
                table: "merchelloStores");

            migrationBuilder.DropColumn(
                name: "PriceFreezeDurationMinutes",
                table: "merchelloStores");

            migrationBuilder.DropColumn(
                name: "TaxCalculationSource",
                table: "merchelloStores");

            migrationBuilder.DropColumn(
                name: "ShippingPriceTiersJson",
                table: "merchelloShippingOptions");

            migrationBuilder.DropColumn(
                name: "ShippingQuantityTiersJson",
                table: "merchelloShippingOptions");

            migrationBuilder.DropColumn(
                name: "CustomOrderStatusId",
                table: "merchelloOrders");

            migrationBuilder.DropColumn(
                name: "FrozenUnitPrice",
                table: "merchelloLineItems");

            migrationBuilder.DropColumn(
                name: "PriceFrozenAtUtc",
                table: "merchelloLineItems");

            migrationBuilder.DropColumn(
                name: "PaymentFee",
                table: "merchelloInvoices");

            migrationBuilder.DropColumn(
                name: "PaymentFeeInStoreCurrency",
                table: "merchelloInvoices");

            migrationBuilder.DropColumn(
                name: "PaymentFee",
                table: "merchelloBaskets");
        }
    }
}
