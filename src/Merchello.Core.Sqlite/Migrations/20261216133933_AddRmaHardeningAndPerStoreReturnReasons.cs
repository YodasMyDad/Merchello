using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AddRmaHardeningAndPerStoreReturnReasons : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ReturnsJson",
                table: "merchelloStores",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "ConcurrencyStamp",
                table: "merchelloReturns",
                type: "TEXT",
                maxLength: 64,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<DateTime>(
                name: "DateInTransit",
                table: "merchelloReturns",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "StoreId",
                table: "merchelloReturnReasons",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloReturnReasons_IsActive_SortOrder",
                table: "merchelloReturnReasons",
                columns: new[] { "IsActive", "SortOrder" });

            migrationBuilder.CreateIndex(
                name: "IX_merchelloReturnReasons_Name_Global",
                table: "merchelloReturnReasons",
                column: "Name",
                unique: true,
                filter: "[StoreId] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloReturnReasons_StoreId",
                table: "merchelloReturnReasons",
                column: "StoreId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloReturnReasons_StoreId_Name",
                table: "merchelloReturnReasons",
                columns: new[] { "StoreId", "Name" },
                unique: true,
                filter: "[StoreId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloGiftCardTransactions_Card_Type_Ref",
                table: "merchelloGiftCardTransactions",
                columns: new[] { "GiftCardId", "TransactionType", "TransactionReference" },
                unique: true,
                filter: "[TransactionReference] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloGiftCardTransactions_ReturnId",
                table: "merchelloGiftCardTransactions",
                column: "ReturnId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloGiftCardTransactions_ReturnId_Type",
                table: "merchelloGiftCardTransactions",
                columns: new[] { "ReturnId", "TransactionType" },
                unique: true,
                filter: "[ReturnId] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_merchelloReturnReasons_IsActive_SortOrder",
                table: "merchelloReturnReasons");

            migrationBuilder.DropIndex(
                name: "IX_merchelloReturnReasons_Name_Global",
                table: "merchelloReturnReasons");

            migrationBuilder.DropIndex(
                name: "IX_merchelloReturnReasons_StoreId",
                table: "merchelloReturnReasons");

            migrationBuilder.DropIndex(
                name: "IX_merchelloReturnReasons_StoreId_Name",
                table: "merchelloReturnReasons");

            migrationBuilder.DropIndex(
                name: "IX_merchelloGiftCardTransactions_Card_Type_Ref",
                table: "merchelloGiftCardTransactions");

            migrationBuilder.DropIndex(
                name: "IX_merchelloGiftCardTransactions_ReturnId",
                table: "merchelloGiftCardTransactions");

            migrationBuilder.DropIndex(
                name: "IX_merchelloGiftCardTransactions_ReturnId_Type",
                table: "merchelloGiftCardTransactions");

            migrationBuilder.DropColumn(
                name: "ReturnsJson",
                table: "merchelloStores");

            migrationBuilder.DropColumn(
                name: "ConcurrencyStamp",
                table: "merchelloReturns");

            migrationBuilder.DropColumn(
                name: "DateInTransit",
                table: "merchelloReturns");

            migrationBuilder.DropColumn(
                name: "StoreId",
                table: "merchelloReturnReasons");
        }
    }
}
