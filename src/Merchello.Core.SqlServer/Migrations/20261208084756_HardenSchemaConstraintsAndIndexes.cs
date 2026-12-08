using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.SqlServer.Migrations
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
                name: "IX_merchelloProducts_Url",
                table: "merchelloProducts");

            migrationBuilder.DropIndex(
                name: "IX_merchelloProductRoots_RootUrl",
                table: "merchelloProductRoots");

            migrationBuilder.DropIndex(
                name: "IX_merchelloLineItems_DependantLineItemSku",
                table: "merchelloLineItems");

            // Guard against SQL Server Error 8152 (truncation) on upgraded databases with existing rows
            // that exceed narrowed index/concurrency column limits (DATALENGTH checks full byte length,
            // including trailing spaces that LEN() ignores).
            migrationBuilder.Sql(
                """
                UPDATE [merchelloProducts]
                SET [Url] = LEFT([Url], 850)
                WHERE [Url] IS NOT NULL AND DATALENGTH([Url]) > 1700;

                UPDATE [merchelloProductRoots]
                SET [RootUrl] = LEFT([RootUrl], 850)
                WHERE [RootUrl] IS NOT NULL AND DATALENGTH([RootUrl]) > 1700;

                UPDATE [merchelloLineItems]
                SET [DependantLineItemSku] = LEFT([DependantLineItemSku], 150)
                WHERE [DependantLineItemSku] IS NOT NULL AND DATALENGTH([DependantLineItemSku]) > 300;

                UPDATE [merchelloProductWarehouse]
                SET [RowVersion] = SUBSTRING([RowVersion], 1, 16)
                WHERE DATALENGTH([RowVersion]) > 16;
                """);

            migrationBuilder.AlterColumn<string>(
                name: "Address",
                table: "merchelloWarehouses",
                type: "nvarchar(max)",
                nullable: false,
                oldClrType: typeof(string),
                oldType: "nvarchar(500)",
                oldMaxLength: 500);

            migrationBuilder.AlterColumn<string>(
                name: "Address",
                table: "merchelloSuppliers",
                type: "nvarchar(max)",
                nullable: false,
                oldClrType: typeof(string),
                oldType: "nvarchar(500)",
                oldMaxLength: 500);

            migrationBuilder.AlterColumn<byte[]>(
                name: "RowVersion",
                table: "merchelloProductWarehouse",
                type: "varbinary(16)",
                maxLength: 16,
                nullable: false,
                oldClrType: typeof(byte[]),
                oldType: "varbinary(max)");

            migrationBuilder.AlterColumn<string>(
                name: "Url",
                table: "merchelloProducts",
                type: "nvarchar(850)",
                maxLength: 850,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(1000)",
                oldMaxLength: 1000,
                oldNullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "RootUrl",
                table: "merchelloProductRoots",
                type: "nvarchar(850)",
                maxLength: 850,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(1000)",
                oldMaxLength: 1000,
                oldNullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "DependantLineItemSku",
                table: "merchelloLineItems",
                type: "nvarchar(150)",
                maxLength: 150,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(450)",
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProducts_Url",
                table: "merchelloProducts",
                column: "Url");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductRoots_RootUrl",
                table: "merchelloProductRoots",
                column: "RootUrl");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloLineItems_DependantLineItemSku",
                table: "merchelloLineItems",
                column: "DependantLineItemSku");

            // Deduplicate any legacy country-level (StateOrProvinceCode IS NULL) rows before enforcing
            // filtered uniqueness, preserving the most recently updated row for each key.
            migrationBuilder.Sql(
                """
                WITH RankedTaxGroupRates AS (
                    SELECT
                        [Id],
                        ROW_NUMBER() OVER (
                            PARTITION BY [TaxGroupId], LOWER([CountryCode])
                            ORDER BY [DateUpdated] DESC, [DateCreated] DESC, [Id] DESC
                        ) AS [RowNum]
                    FROM [merchelloTaxGroupRates]
                    WHERE [StateOrProvinceCode] IS NULL
                )
                DELETE r
                FROM [merchelloTaxGroupRates] r
                INNER JOIN RankedTaxGroupRates ranked ON r.[Id] = ranked.[Id]
                WHERE ranked.[RowNum] > 1;
                """);

            migrationBuilder.Sql(
                """
                WITH RankedShippingTaxOverrides AS (
                    SELECT
                        [Id],
                        ROW_NUMBER() OVER (
                            PARTITION BY LOWER([CountryCode])
                            ORDER BY [DateUpdated] DESC, [DateCreated] DESC, [Id] DESC
                        ) AS [RowNum]
                    FROM [merchelloShippingTaxOverrides]
                    WHERE [StateOrProvinceCode] IS NULL
                )
                DELETE o
                FROM [merchelloShippingTaxOverrides] o
                INNER JOIN RankedShippingTaxOverrides ranked ON o.[Id] = ranked.[Id]
                WHERE ranked.[RowNum] > 1;
                """);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloTaxGroupRates_TaxGroupId_CountryCode_CountryOnly",
                table: "merchelloTaxGroupRates",
                columns: new[] { "TaxGroupId", "CountryCode" },
                unique: true,
                filter: "[StateOrProvinceCode] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloShippingTaxOverrides_CountryCode_CountryOnly",
                table: "merchelloShippingTaxOverrides",
                column: "CountryCode",
                unique: true,
                filter: "[StateOrProvinceCode] IS NULL");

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
                name: "IX_merchelloProducts_Url",
                table: "merchelloProducts");

            migrationBuilder.DropIndex(
                name: "IX_merchelloProductRoots_RootUrl",
                table: "merchelloProductRoots");

            migrationBuilder.DropIndex(
                name: "IX_merchelloLineItems_DependantLineItemSku",
                table: "merchelloLineItems");

            migrationBuilder.DropIndex(
                name: "IX_merchelloTaxGroupRates_TaxGroupId_CountryCode_CountryOnly",
                table: "merchelloTaxGroupRates");

            migrationBuilder.DropIndex(
                name: "IX_merchelloShippingTaxOverrides_CountryCode_CountryOnly",
                table: "merchelloShippingTaxOverrides");

            migrationBuilder.DropIndex(
                name: "IX_merchelloInvoices_BasketId",
                table: "merchelloInvoices");

            migrationBuilder.DropIndex(
                name: "IX_merchelloBaskets_DateUpdated",
                table: "merchelloBaskets");

            migrationBuilder.AlterColumn<string>(
                name: "Address",
                table: "merchelloWarehouses",
                type: "nvarchar(500)",
                maxLength: 500,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "nvarchar(max)");

            migrationBuilder.AlterColumn<string>(
                name: "Address",
                table: "merchelloSuppliers",
                type: "nvarchar(500)",
                maxLength: 500,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "nvarchar(max)");

            migrationBuilder.AlterColumn<byte[]>(
                name: "RowVersion",
                table: "merchelloProductWarehouse",
                type: "varbinary(max)",
                nullable: false,
                oldClrType: typeof(byte[]),
                oldType: "varbinary(16)",
                oldMaxLength: 16);

            migrationBuilder.AlterColumn<string>(
                name: "Url",
                table: "merchelloProducts",
                type: "nvarchar(1000)",
                maxLength: 1000,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(850)",
                oldMaxLength: 850,
                oldNullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "RootUrl",
                table: "merchelloProductRoots",
                type: "nvarchar(1000)",
                maxLength: 1000,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(850)",
                oldMaxLength: 850,
                oldNullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "DependantLineItemSku",
                table: "merchelloLineItems",
                type: "nvarchar(450)",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(150)",
                oldMaxLength: 150,
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProducts_Url",
                table: "merchelloProducts",
                column: "Url");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductRoots_RootUrl",
                table: "merchelloProductRoots",
                column: "RootUrl");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloLineItems_DependantLineItemSku",
                table: "merchelloLineItems",
                column: "DependantLineItemSku");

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
