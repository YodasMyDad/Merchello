using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.SqlServer.Migrations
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
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<byte[]>(
                name: "RowVersion",
                table: "merchelloShipments",
                type: "varbinary(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "StoreId",
                table: "merchelloSavedPaymentMethods",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "Sku",
                table: "merchelloReturnLineItems",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(100)",
                oldMaxLength: 100,
                oldNullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "StoreId",
                table: "merchelloProtocolIdempotencyRecords",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "OpenGraphImage",
                table: "merchelloProductRoots",
                type: "nvarchar(255)",
                maxLength: 255,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(50)",
                oldMaxLength: 50,
                oldNullable: true);

            migrationBuilder.DropIndex(
                name: "IX_merchelloPayments_IdempotencyKey",
                table: "merchelloPayments");

            migrationBuilder.AlterColumn<string>(
                name: "IdempotencyKey",
                table: "merchelloPayments",
                type: "nvarchar(256)",
                maxLength: 256,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(100)",
                oldMaxLength: 100,
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloPayments_IdempotencyKey",
                table: "merchelloPayments",
                column: "IdempotencyKey",
                unique: true,
                filter: "[IdempotencyKey] IS NOT NULL");

            migrationBuilder.AlterColumn<string>(
                name: "Sku",
                table: "merchelloLineItems",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(100)",
                oldMaxLength: 100,
                oldNullable: true);

            migrationBuilder.DropIndex(
                name: "IX_merchelloLineItems_DependantLineItemSku",
                table: "merchelloLineItems");

            migrationBuilder.AlterColumn<string>(
                name: "DependantLineItemSku",
                table: "merchelloLineItems",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(150)",
                oldMaxLength: 150,
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloLineItems_DependantLineItemSku",
                table: "merchelloLineItems",
                column: "DependantLineItemSku");

            migrationBuilder.AlterColumn<string>(
                name: "ShippingCountyStateCode",
                table: "merchelloInvoices",
                type: "nvarchar(20)",
                maxLength: 20,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(10)",
                oldMaxLength: 10,
                oldNullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "BillingCountyStateCode",
                table: "merchelloInvoices",
                type: "nvarchar(20)",
                maxLength: 20,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(10)",
                oldMaxLength: 10,
                oldNullable: true);

            migrationBuilder.AddColumn<int>(
                name: "IssuanceIndex",
                table: "merchelloGiftCards",
                type: "int",
                nullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "CurrencySymbol",
                table: "merchelloAbandonedCheckouts",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(5)",
                oldMaxLength: 5,
                oldNullable: true);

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

            migrationBuilder.AlterColumn<string>(
                name: "Sku",
                table: "merchelloReturnLineItems",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(200)",
                oldMaxLength: 200,
                oldNullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "OpenGraphImage",
                table: "merchelloProductRoots",
                type: "nvarchar(50)",
                maxLength: 50,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(255)",
                oldMaxLength: 255,
                oldNullable: true);

            migrationBuilder.DropIndex(
                name: "IX_merchelloPayments_IdempotencyKey",
                table: "merchelloPayments");

            migrationBuilder.AlterColumn<string>(
                name: "IdempotencyKey",
                table: "merchelloPayments",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(256)",
                oldMaxLength: 256,
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloPayments_IdempotencyKey",
                table: "merchelloPayments",
                column: "IdempotencyKey",
                unique: true,
                filter: "[IdempotencyKey] IS NOT NULL");

            migrationBuilder.AlterColumn<string>(
                name: "Sku",
                table: "merchelloLineItems",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(200)",
                oldMaxLength: 200,
                oldNullable: true);

            migrationBuilder.DropIndex(
                name: "IX_merchelloLineItems_DependantLineItemSku",
                table: "merchelloLineItems");

            migrationBuilder.AlterColumn<string>(
                name: "DependantLineItemSku",
                table: "merchelloLineItems",
                type: "nvarchar(150)",
                maxLength: 150,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(200)",
                oldMaxLength: 200,
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloLineItems_DependantLineItemSku",
                table: "merchelloLineItems",
                column: "DependantLineItemSku");

            migrationBuilder.AlterColumn<string>(
                name: "ShippingCountyStateCode",
                table: "merchelloInvoices",
                type: "nvarchar(10)",
                maxLength: 10,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(20)",
                oldMaxLength: 20,
                oldNullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "BillingCountyStateCode",
                table: "merchelloInvoices",
                type: "nvarchar(10)",
                maxLength: 10,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(20)",
                oldMaxLength: 20,
                oldNullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "CurrencySymbol",
                table: "merchelloAbandonedCheckouts",
                type: "nvarchar(5)",
                maxLength: 5,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(16)",
                oldMaxLength: 16,
                oldNullable: true);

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
