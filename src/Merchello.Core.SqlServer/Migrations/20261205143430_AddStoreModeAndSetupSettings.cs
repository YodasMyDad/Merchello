using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class AddStoreModeAndSetupSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DefaultShippingCountry",
                table: "merchelloStores",
                type: "nvarchar(2)",
                maxLength: 2,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "DefaultWarehouseId",
                table: "merchelloStores",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "GettingStartedDismissed",
                table: "merchelloStores",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "SetupCompleted",
                table: "merchelloStores",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "SetupCompletedUtc",
                table: "merchelloStores",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "StoreCurrencyCode",
                table: "merchelloStores",
                type: "nvarchar(3)",
                maxLength: 3,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "StoreMode",
                table: "merchelloStores",
                type: "int",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DefaultShippingCountry",
                table: "merchelloStores");

            migrationBuilder.DropColumn(
                name: "DefaultWarehouseId",
                table: "merchelloStores");

            migrationBuilder.DropColumn(
                name: "GettingStartedDismissed",
                table: "merchelloStores");

            migrationBuilder.DropColumn(
                name: "SetupCompleted",
                table: "merchelloStores");

            migrationBuilder.DropColumn(
                name: "SetupCompletedUtc",
                table: "merchelloStores");

            migrationBuilder.DropColumn(
                name: "StoreCurrencyCode",
                table: "merchelloStores");

            migrationBuilder.DropColumn(
                name: "StoreMode",
                table: "merchelloStores");
        }
    }
}
