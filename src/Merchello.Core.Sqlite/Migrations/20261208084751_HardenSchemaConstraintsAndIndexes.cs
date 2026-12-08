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
            // Deduplicate any legacy country-level (StateOrProvinceCode IS NULL) rows before enforcing
            // filtered uniqueness, preserving the most recently updated row for each key.
            // Run before DropForeignKey so no SQLite table rebuild is pending during SqlOperation.
            migrationBuilder.Sql(
                """
                DELETE FROM "merchelloTaxGroupRates"
                WHERE "StateOrProvinceCode" IS NULL
                  AND "Id" IN (
                      SELECT "Id" FROM (
                          SELECT
                              "Id",
                              ROW_NUMBER() OVER (
                                  PARTITION BY "TaxGroupId", "CountryCode"
                                  ORDER BY "DateUpdated" DESC, "DateCreated" DESC, "Id" DESC
                              ) AS "RowNum"
                          FROM "merchelloTaxGroupRates"
                          WHERE "StateOrProvinceCode" IS NULL
                      )
                      WHERE "RowNum" > 1
                  );

                DELETE FROM "merchelloShippingTaxOverrides"
                WHERE "StateOrProvinceCode" IS NULL
                  AND "Id" IN (
                      SELECT "Id" FROM (
                          SELECT
                              "Id",
                              ROW_NUMBER() OVER (
                                  PARTITION BY "CountryCode"
                                  ORDER BY "DateUpdated" DESC, "DateCreated" DESC, "Id" DESC
                              ) AS "RowNum"
                          FROM "merchelloShippingTaxOverrides"
                          WHERE "StateOrProvinceCode" IS NULL
                      )
                      WHERE "RowNum" > 1
                  );
                """);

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
