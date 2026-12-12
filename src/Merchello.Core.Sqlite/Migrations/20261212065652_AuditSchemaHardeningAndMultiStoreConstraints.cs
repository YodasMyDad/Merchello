using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AuditSchemaHardeningAndMultiStoreConstraints : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_merchelloSavedPaymentMethods_CustomerId_ProviderAlias_ProviderMethodId",
                table: "merchelloSavedPaymentMethods");

            migrationBuilder.DropIndex(
                name: "IX_merchelloProtocolIdempotencyRecords_CompositeKeyHash",
                table: "merchelloProtocolIdempotencyRecords");

            migrationBuilder.AddColumn<string>(
                name: "ProviderShipmentId",
                table: "merchelloShipments",
                type: "TEXT",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<byte[]>(
                name: "RowVersion",
                table: "merchelloShipments",
                type: "BLOB",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "StoreId",
                table: "merchelloSavedPaymentMethods",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "StoreId",
                table: "merchelloProtocolIdempotencyRecords",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "IssuanceIndex",
                table: "merchelloGiftCards",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloShipments_OrderId_ProviderShipmentId",
                table: "merchelloShipments",
                columns: new[] { "OrderId", "ProviderShipmentId" },
                unique: true,
                filter: "[ProviderShipmentId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloSavedPaymentMethods_Customer_Provider_Method_Global",
                table: "merchelloSavedPaymentMethods",
                columns: new[] { "CustomerId", "ProviderAlias", "ProviderMethodId" },
                unique: true,
                filter: "[StoreId] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloSavedPaymentMethods_Customer_Store_Provider_Method",
                table: "merchelloSavedPaymentMethods",
                columns: new[] { "CustomerId", "StoreId", "ProviderAlias", "ProviderMethodId" },
                unique: true,
                filter: "[StoreId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloSavedPaymentMethods_StoreId",
                table: "merchelloSavedPaymentMethods",
                column: "StoreId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProtocolIdempotencyRecords_CompositeKeyHash_Global",
                table: "merchelloProtocolIdempotencyRecords",
                column: "CompositeKeyHash",
                unique: true,
                filter: "[StoreId] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProtocolIdempotencyRecords_StoreId",
                table: "merchelloProtocolIdempotencyRecords",
                column: "StoreId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProtocolIdempotencyRecords_StoreId_CompositeKeyHash",
                table: "merchelloProtocolIdempotencyRecords",
                columns: new[] { "StoreId", "CompositeKeyHash" },
                unique: true,
                filter: "[StoreId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloGiftCards_SourceInvoice_LineItem_IssuanceIndex",
                table: "merchelloGiftCards",
                columns: new[] { "SourceInvoiceId", "SourceLineItemId", "IssuanceIndex" },
                unique: true,
                filter: "[SourceInvoiceId] IS NOT NULL AND [SourceLineItemId] IS NOT NULL AND [IssuanceIndex] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloGiftCards_SourceInvoiceId",
                table: "merchelloGiftCards",
                column: "SourceInvoiceId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_merchelloShipments_OrderId_ProviderShipmentId",
                table: "merchelloShipments");

            migrationBuilder.DropIndex(
                name: "IX_merchelloSavedPaymentMethods_Customer_Provider_Method_Global",
                table: "merchelloSavedPaymentMethods");

            migrationBuilder.DropIndex(
                name: "IX_merchelloSavedPaymentMethods_Customer_Store_Provider_Method",
                table: "merchelloSavedPaymentMethods");

            migrationBuilder.DropIndex(
                name: "IX_merchelloSavedPaymentMethods_StoreId",
                table: "merchelloSavedPaymentMethods");

            migrationBuilder.DropIndex(
                name: "IX_merchelloProtocolIdempotencyRecords_CompositeKeyHash_Global",
                table: "merchelloProtocolIdempotencyRecords");

            migrationBuilder.DropIndex(
                name: "IX_merchelloProtocolIdempotencyRecords_StoreId",
                table: "merchelloProtocolIdempotencyRecords");

            migrationBuilder.DropIndex(
                name: "IX_merchelloProtocolIdempotencyRecords_StoreId_CompositeKeyHash",
                table: "merchelloProtocolIdempotencyRecords");

            migrationBuilder.DropIndex(
                name: "IX_merchelloGiftCards_SourceInvoice_LineItem_IssuanceIndex",
                table: "merchelloGiftCards");

            migrationBuilder.DropIndex(
                name: "IX_merchelloGiftCards_SourceInvoiceId",
                table: "merchelloGiftCards");

            migrationBuilder.DropColumn(
                name: "ProviderShipmentId",
                table: "merchelloShipments");

            migrationBuilder.DropColumn(
                name: "RowVersion",
                table: "merchelloShipments");

            migrationBuilder.DropColumn(
                name: "StoreId",
                table: "merchelloSavedPaymentMethods");

            migrationBuilder.DropColumn(
                name: "StoreId",
                table: "merchelloProtocolIdempotencyRecords");

            migrationBuilder.DropColumn(
                name: "IssuanceIndex",
                table: "merchelloGiftCards");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloSavedPaymentMethods_CustomerId_ProviderAlias_ProviderMethodId",
                table: "merchelloSavedPaymentMethods",
                columns: new[] { "CustomerId", "ProviderAlias", "ProviderMethodId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProtocolIdempotencyRecords_CompositeKeyHash",
                table: "merchelloProtocolIdempotencyRecords",
                column: "CompositeKeyHash",
                unique: true);
        }
    }
}
