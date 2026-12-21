using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class AddPhase19ConversionBoosters : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "BackInStockJson",
                table: "merchelloStores",
                type: "nvarchar(max)",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<int>(
                name: "DiscountSelectionMode",
                table: "merchelloStores",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "SaleEndUtc",
                table: "merchelloProducts",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "SaleStartUtc",
                table: "merchelloProducts",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AllowedChannelsJson",
                table: "merchelloDiscounts",
                type: "nvarchar(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AllowedMarketIdsJson",
                table: "merchelloDiscounts",
                type: "nvarchar(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "FirstOrderOnly",
                table: "merchelloDiscounts",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<decimal>(
                name: "MaxDiscountAmount",
                table: "merchelloDiscounts",
                type: "decimal(18,4)",
                precision: 18,
                scale: 4,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "merchelloBackInStockSubscriptions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    StoreId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ProductRootId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProductId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CustomerId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Email = table.Column<string>(type: "nvarchar(254)", maxLength: 254, nullable: false),
                    NormalizedEmail = table.Column<string>(type: "nvarchar(254)", maxLength: 254, nullable: false),
                    Culture = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: true),
                    Status = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    UnsubscribeNonce = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    DateCreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    NotifiedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    UnsubscribedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ExpiredAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    NotificationAttempts = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    LastError = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloBackInStockSubscriptions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_merchelloBackInStockSubscriptions_merchelloProductRoots_ProductRootId",
                        column: x => x.ProductRootId,
                        principalTable: "merchelloProductRoots",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_merchelloBackInStockSubscriptions_merchelloProducts_ProductId",
                        column: x => x.ProductId,
                        principalTable: "merchelloProducts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProducts_OnSale_SaleWindow",
                table: "merchelloProducts",
                columns: new[] { "OnSale", "SaleStartUtc", "SaleEndUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_merchelloBackInStockSubscriptions_CustomerId",
                table: "merchelloBackInStockSubscriptions",
                column: "CustomerId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloBackInStockSubscriptions_Product_Email_Global",
                table: "merchelloBackInStockSubscriptions",
                columns: new[] { "ProductId", "NormalizedEmail" },
                unique: true,
                filter: "[StoreId] IS NULL AND [Status] = 0");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloBackInStockSubscriptions_ProductId",
                table: "merchelloBackInStockSubscriptions",
                column: "ProductId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloBackInStockSubscriptions_ProductRootId",
                table: "merchelloBackInStockSubscriptions",
                column: "ProductRootId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloBackInStockSubscriptions_Status_Product_Date",
                table: "merchelloBackInStockSubscriptions",
                columns: new[] { "Status", "ProductId", "DateCreatedUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_merchelloBackInStockSubscriptions_Store_Product_Email",
                table: "merchelloBackInStockSubscriptions",
                columns: new[] { "StoreId", "ProductId", "NormalizedEmail" },
                unique: true,
                filter: "[StoreId] IS NOT NULL AND [Status] = 0");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloBackInStockSubscriptions_StoreId",
                table: "merchelloBackInStockSubscriptions",
                column: "StoreId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "merchelloBackInStockSubscriptions");

            migrationBuilder.DropIndex(
                name: "IX_merchelloProducts_OnSale_SaleWindow",
                table: "merchelloProducts");

            migrationBuilder.DropColumn(
                name: "BackInStockJson",
                table: "merchelloStores");

            migrationBuilder.DropColumn(
                name: "DiscountSelectionMode",
                table: "merchelloStores");

            migrationBuilder.DropColumn(
                name: "SaleEndUtc",
                table: "merchelloProducts");

            migrationBuilder.DropColumn(
                name: "SaleStartUtc",
                table: "merchelloProducts");

            migrationBuilder.DropColumn(
                name: "AllowedChannelsJson",
                table: "merchelloDiscounts");

            migrationBuilder.DropColumn(
                name: "AllowedMarketIdsJson",
                table: "merchelloDiscounts");

            migrationBuilder.DropColumn(
                name: "FirstOrderOnly",
                table: "merchelloDiscounts");

            migrationBuilder.DropColumn(
                name: "MaxDiscountAmount",
                table: "merchelloDiscounts");
        }
    }
}
