using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class AddPhase21ApiKeysWebhookBreakerAndAuditStore : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "AutoDisabledAtUtc",
                table: "merchelloWebhookSubscriptions",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AutoDisabledReason",
                table: "merchelloWebhookSubscriptions",
                type: "nvarchar(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ConsecutiveFailures",
                table: "merchelloWebhookSubscriptions",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<Guid>(
                name: "StoreId",
                table: "merchelloAuditTrailEntries",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "merchelloCommerceApiKeys",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    StoreId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Name = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Description = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    KeyPrefix = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    KeySalt = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    KeyHash = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    PermissionsJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    RateLimitPerMinute = table.Column<int>(type: "int", nullable: false, defaultValue: 120),
                    AllowedIpCidrsJson = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    ExpiresAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    LastUsedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    LastUsedIpHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    IsRevoked = table.Column<bool>(type: "bit", nullable: false, defaultValue: false),
                    RevokedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    RevokedByUserKey = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RevokedByUserName = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: true),
                    CreatedByUserKey = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    CreatedByUserName = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: true),
                    DateCreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    DateUpdatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloCommerceApiKeys", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_merchelloAuditTrailEntries_StoreId",
                table: "merchelloAuditTrailEntries",
                column: "StoreId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloAuditTrailEntries_StoreId_DateCreated",
                table: "merchelloAuditTrailEntries",
                columns: new[] { "StoreId", "DateCreated" });

            migrationBuilder.CreateIndex(
                name: "IX_merchelloCommerceApiKeys_IsRevoked_ExpiresAtUtc",
                table: "merchelloCommerceApiKeys",
                columns: new[] { "IsRevoked", "ExpiresAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_merchelloCommerceApiKeys_KeyHash",
                table: "merchelloCommerceApiKeys",
                column: "KeyHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloCommerceApiKeys_KeyPrefix",
                table: "merchelloCommerceApiKeys",
                column: "KeyPrefix",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloCommerceApiKeys_StoreId",
                table: "merchelloCommerceApiKeys",
                column: "StoreId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "merchelloCommerceApiKeys");

            migrationBuilder.DropIndex(
                name: "IX_merchelloAuditTrailEntries_StoreId",
                table: "merchelloAuditTrailEntries");

            migrationBuilder.DropIndex(
                name: "IX_merchelloAuditTrailEntries_StoreId_DateCreated",
                table: "merchelloAuditTrailEntries");

            migrationBuilder.DropColumn(
                name: "AutoDisabledAtUtc",
                table: "merchelloWebhookSubscriptions");

            migrationBuilder.DropColumn(
                name: "AutoDisabledReason",
                table: "merchelloWebhookSubscriptions");

            migrationBuilder.DropColumn(
                name: "ConsecutiveFailures",
                table: "merchelloWebhookSubscriptions");

            migrationBuilder.DropColumn(
                name: "StoreId",
                table: "merchelloAuditTrailEntries");
        }
    }
}
