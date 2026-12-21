using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AddCustomerMarketingConsentAuditFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "AcceptsMarketingUpdatedAtUtc",
                table: "merchelloCustomers",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MarketingConsentSource",
                table: "merchelloCustomers",
                type: "TEXT",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "MarketingOptInLevel",
                table: "merchelloCustomers",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AcceptsMarketingUpdatedAtUtc",
                table: "merchelloCustomers");

            migrationBuilder.DropColumn(
                name: "MarketingConsentSource",
                table: "merchelloCustomers");

            migrationBuilder.DropColumn(
                name: "MarketingOptInLevel",
                table: "merchelloCustomers");
        }
    }
}
