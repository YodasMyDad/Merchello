using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class HardenSchemaConstraintsAndIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_merchelloShipments_merchelloWarehouses_WarehouseId",
                table: "merchelloShipments");

            migrationBuilder.DropIndex(
                name: "IX_merchelloTaxGroupRates_TaxGroupId_CountryCode_StateOrProvinceCode",
                table: "merchelloTaxGroupRates");

            migrationBuilder.DropIndex(
                name: "IX_merchelloShippingTaxOverrides_CountryCode_StateOrProvinceCode",
                table: "merchelloShippingTaxOverrides");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloTaxGroupRates_TaxGroupId_CountryCode_CountryOnly",
                table: "merchelloTaxGroupRates",
                columns: new[] { "TaxGroupId", "CountryCode" },
                unique: true,
                filter: "[StateOrProvinceCode] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloTaxGroupRates_TaxGroupId_CountryCode_StateOrProvinceCode",
                table: "merchelloTaxGroupRates",
                columns: new[] { "TaxGroupId", "CountryCode", "StateOrProvinceCode" },
                unique: true,
                filter: "[StateOrProvinceCode] IS NOT NULL");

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
                name: "IX_merchelloInvoices_BasketId",
                table: "merchelloInvoices",
                column: "BasketId",
                filter: "[BasketId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloBaskets_DateUpdated",
                table: "merchelloBaskets",
                column: "DateUpdated");

            migrationBuilder.AddForeignKey(
                name: "FK_merchelloShipments_merchelloWarehouses_WarehouseId",
                table: "merchelloShipments",
                column: "WarehouseId",
                principalTable: "merchelloWarehouses",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_merchelloShipments_merchelloWarehouses_WarehouseId",
                table: "merchelloShipments");

            migrationBuilder.DropIndex(
                name: "IX_merchelloTaxGroupRates_TaxGroupId_CountryCode_CountryOnly",
                table: "merchelloTaxGroupRates");

            migrationBuilder.DropIndex(
                name: "IX_merchelloTaxGroupRates_TaxGroupId_CountryCode_StateOrProvinceCode",
                table: "merchelloTaxGroupRates");

            migrationBuilder.DropIndex(
                name: "IX_merchelloShippingTaxOverrides_CountryCode_CountryOnly",
                table: "merchelloShippingTaxOverrides");

            migrationBuilder.DropIndex(
                name: "IX_merchelloShippingTaxOverrides_CountryCode_StateOrProvinceCode",
                table: "merchelloShippingTaxOverrides");

            migrationBuilder.DropIndex(
                name: "IX_merchelloInvoices_BasketId",
                table: "merchelloInvoices");

            migrationBuilder.DropIndex(
                name: "IX_merchelloBaskets_DateUpdated",
                table: "merchelloBaskets");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloTaxGroupRates_TaxGroupId_CountryCode_StateOrProvinceCode",
                table: "merchelloTaxGroupRates",
                columns: new[] { "TaxGroupId", "CountryCode", "StateOrProvinceCode" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloShippingTaxOverrides_CountryCode_StateOrProvinceCode",
                table: "merchelloShippingTaxOverrides",
                columns: new[] { "CountryCode", "StateOrProvinceCode" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_merchelloShipments_merchelloWarehouses_WarehouseId",
                table: "merchelloShipments",
                column: "WarehouseId",
                principalTable: "merchelloWarehouses",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }
    }
}
