using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AddTaxExemptionPaymentCaptureAndInventoryLedger : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "AuthorizedAmount",
                table: "merchelloPayments",
                type: "TEXT",
                precision: 18,
                scale: 4,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "CaptureStatus",
                table: "merchelloPayments",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "DateCapturedUtc",
                table: "merchelloPayments",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "DateDisputedUtc",
                table: "merchelloPayments",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DisputeReason",
                table: "merchelloPayments",
                type: "TEXT",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DisputeStatus",
                table: "merchelloPayments",
                type: "TEXT",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsDisputed",
                table: "merchelloPayments",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "TaxExemptionNumber",
                table: "merchelloCustomers",
                type: "TEXT",
                maxLength: 100,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "merchelloInventoryMovements",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ProductId = table.Column<Guid>(type: "TEXT", nullable: false),
                    WarehouseId = table.Column<Guid>(type: "TEXT", nullable: false),
                    MovementType = table.Column<int>(type: "INTEGER", nullable: false),
                    QuantityDelta = table.Column<int>(type: "INTEGER", nullable: false),
                    ReservedDelta = table.Column<int>(type: "INTEGER", nullable: false),
                    StockBefore = table.Column<int>(type: "INTEGER", nullable: false),
                    StockAfter = table.Column<int>(type: "INTEGER", nullable: false),
                    ReservedBefore = table.Column<int>(type: "INTEGER", nullable: false),
                    ReservedAfter = table.Column<int>(type: "INTEGER", nullable: false),
                    Reason = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    ReferenceId = table.Column<Guid>(type: "TEXT", nullable: true),
                    ReferenceType = table.Column<string>(type: "TEXT", maxLength: 50, nullable: true),
                    ActorName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    DateCreatedUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloInventoryMovements", x => x.Id);
                    table.ForeignKey(
                        name: "FK_merchelloInventoryMovements_merchelloProducts_ProductId",
                        column: x => x.ProductId,
                        principalTable: "merchelloProducts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_merchelloInventoryMovements_merchelloWarehouses_WarehouseId",
                        column: x => x.WarehouseId,
                        principalTable: "merchelloWarehouses",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_merchelloInventoryMovements_ProductId_WarehouseId_DateCreatedUtc",
                table: "merchelloInventoryMovements",
                columns: new[] { "ProductId", "WarehouseId", "DateCreatedUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_merchelloInventoryMovements_ReferenceId",
                table: "merchelloInventoryMovements",
                column: "ReferenceId",
                filter: "[ReferenceId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloInventoryMovements_WarehouseId_DateCreatedUtc",
                table: "merchelloInventoryMovements",
                columns: new[] { "WarehouseId", "DateCreatedUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "merchelloInventoryMovements");

            migrationBuilder.DropColumn(
                name: "AuthorizedAmount",
                table: "merchelloPayments");

            migrationBuilder.DropColumn(
                name: "CaptureStatus",
                table: "merchelloPayments");

            migrationBuilder.DropColumn(
                name: "DateCapturedUtc",
                table: "merchelloPayments");

            migrationBuilder.DropColumn(
                name: "DateDisputedUtc",
                table: "merchelloPayments");

            migrationBuilder.DropColumn(
                name: "DisputeReason",
                table: "merchelloPayments");

            migrationBuilder.DropColumn(
                name: "DisputeStatus",
                table: "merchelloPayments");

            migrationBuilder.DropColumn(
                name: "IsDisputed",
                table: "merchelloPayments");

            migrationBuilder.DropColumn(
                name: "TaxExemptionNumber",
                table: "merchelloCustomers");
        }
    }
}
