using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class AddOrderOpsAndCheckoutNoteFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "ArchivedAtUtc",
                table: "merchelloInvoices",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CustomerNote",
                table: "merchelloInvoices",
                type: "nvarchar(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DeliveryInstructions",
                table: "merchelloInvoices",
                type: "nvarchar(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "GiftMessage",
                table: "merchelloInvoices",
                type: "nvarchar(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsArchived",
                table: "merchelloInvoices",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "IsGift",
                table: "merchelloInvoices",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "TagsJson",
                table: "merchelloInvoices",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CustomerNote",
                table: "merchelloBaskets",
                type: "nvarchar(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DeliveryInstructions",
                table: "merchelloBaskets",
                type: "nvarchar(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "GiftMessage",
                table: "merchelloBaskets",
                type: "nvarchar(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsGift",
                table: "merchelloBaskets",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloInvoices_IsArchived",
                table: "merchelloInvoices",
                column: "IsArchived");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_merchelloInvoices_IsArchived",
                table: "merchelloInvoices");

            migrationBuilder.DropColumn(
                name: "ArchivedAtUtc",
                table: "merchelloInvoices");

            migrationBuilder.DropColumn(
                name: "CustomerNote",
                table: "merchelloInvoices");

            migrationBuilder.DropColumn(
                name: "DeliveryInstructions",
                table: "merchelloInvoices");

            migrationBuilder.DropColumn(
                name: "GiftMessage",
                table: "merchelloInvoices");

            migrationBuilder.DropColumn(
                name: "IsArchived",
                table: "merchelloInvoices");

            migrationBuilder.DropColumn(
                name: "IsGift",
                table: "merchelloInvoices");

            migrationBuilder.DropColumn(
                name: "TagsJson",
                table: "merchelloInvoices");

            migrationBuilder.DropColumn(
                name: "CustomerNote",
                table: "merchelloBaskets");

            migrationBuilder.DropColumn(
                name: "DeliveryInstructions",
                table: "merchelloBaskets");

            migrationBuilder.DropColumn(
                name: "GiftMessage",
                table: "merchelloBaskets");

            migrationBuilder.DropColumn(
                name: "IsGift",
                table: "merchelloBaskets");
        }
    }
}
