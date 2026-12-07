using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class AddCustomerPrivacyAndIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AnonymizedBy",
                table: "merchelloCustomers",
                type: "nvarchar(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "DateAnonymizedUtc",
                table: "merchelloCustomers",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsAnonymized",
                table: "merchelloCustomers",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloUpsellEvents_CustomerId",
                table: "merchelloUpsellEvents",
                column: "CustomerId",
                filter: "[CustomerId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloOutboundDeliveries_EntityType_EntityId",
                table: "merchelloOutboundDeliveries",
                columns: new[] { "EntityType", "EntityId" },
                filter: "[EntityId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloCustomers_IsAnonymized",
                table: "merchelloCustomers",
                column: "IsAnonymized");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloBaskets_CustomerId",
                table: "merchelloBaskets",
                column: "CustomerId",
                filter: "[CustomerId] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_merchelloUpsellEvents_CustomerId",
                table: "merchelloUpsellEvents");

            migrationBuilder.DropIndex(
                name: "IX_merchelloOutboundDeliveries_EntityType_EntityId",
                table: "merchelloOutboundDeliveries");

            migrationBuilder.DropIndex(
                name: "IX_merchelloCustomers_IsAnonymized",
                table: "merchelloCustomers");

            migrationBuilder.DropIndex(
                name: "IX_merchelloBaskets_CustomerId",
                table: "merchelloBaskets");

            migrationBuilder.DropColumn(
                name: "AnonymizedBy",
                table: "merchelloCustomers");

            migrationBuilder.DropColumn(
                name: "DateAnonymizedUtc",
                table: "merchelloCustomers");

            migrationBuilder.DropColumn(
                name: "IsAnonymized",
                table: "merchelloCustomers");
        }
    }
}
