using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class AddReturnMultiStoreAndLifecycleFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_merchelloReturns_RmaNumber",
                table: "merchelloReturns");

            migrationBuilder.AddColumn<string>(
                name: "CancellationReason",
                table: "merchelloReturns",
                type: "nvarchar(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "DateCancelled",
                table: "merchelloReturns",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ExchangeInvoiceId",
                table: "merchelloReturns",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "StoreId",
                table: "merchelloReturns",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloReturns_ExchangeInvoiceId",
                table: "merchelloReturns",
                column: "ExchangeInvoiceId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloReturns_RmaNumber_Global",
                table: "merchelloReturns",
                column: "RmaNumber",
                unique: true,
                filter: "[StoreId] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloReturns_StoreId",
                table: "merchelloReturns",
                column: "StoreId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloReturns_StoreId_RmaNumber",
                table: "merchelloReturns",
                columns: new[] { "StoreId", "RmaNumber" },
                unique: true,
                filter: "[StoreId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloReturnLineItems_OriginalLineItemId",
                table: "merchelloReturnLineItems",
                column: "OriginalLineItemId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_merchelloReturns_ExchangeInvoiceId",
                table: "merchelloReturns");

            migrationBuilder.DropIndex(
                name: "IX_merchelloReturns_RmaNumber_Global",
                table: "merchelloReturns");

            migrationBuilder.DropIndex(
                name: "IX_merchelloReturns_StoreId",
                table: "merchelloReturns");

            migrationBuilder.DropIndex(
                name: "IX_merchelloReturns_StoreId_RmaNumber",
                table: "merchelloReturns");

            migrationBuilder.DropIndex(
                name: "IX_merchelloReturnLineItems_OriginalLineItemId",
                table: "merchelloReturnLineItems");

            migrationBuilder.DropColumn(
                name: "CancellationReason",
                table: "merchelloReturns");

            migrationBuilder.DropColumn(
                name: "DateCancelled",
                table: "merchelloReturns");

            migrationBuilder.DropColumn(
                name: "ExchangeInvoiceId",
                table: "merchelloReturns");

            migrationBuilder.DropColumn(
                name: "StoreId",
                table: "merchelloReturns");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloReturns_RmaNumber",
                table: "merchelloReturns",
                column: "RmaNumber",
                unique: true);
        }
    }
}
