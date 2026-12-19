using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.Sqlite.Migrations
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
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AutoDisabledReason",
                table: "merchelloWebhookSubscriptions",
                type: "TEXT",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ConsecutiveFailures",
                table: "merchelloWebhookSubscriptions",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<Guid>(
                name: "StoreId",
                table: "merchelloAuditTrailEntries",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "merchelloCommerceApiKeys",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    StoreId = table.Column<Guid>(type: "TEXT", nullable: true),
                    Name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Description = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    KeyPrefix = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    KeySalt = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    KeyHash = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    PermissionsJson = table.Column<string>(type: "TEXT", nullable: false),
                    RateLimitPerMinute = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 120),
                    AllowedIpCidrsJson = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true),
                    ExpiresAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    LastUsedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    LastUsedIpHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    IsRevoked = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    RevokedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    RevokedByUserKey = table.Column<Guid>(type: "TEXT", nullable: true),
                    RevokedByUserName = table.Column<string>(type: "TEXT", maxLength: 255, nullable: true),
                    CreatedByUserKey = table.Column<Guid>(type: "TEXT", nullable: true),
                    CreatedByUserName = table.Column<string>(type: "TEXT", maxLength: 255, nullable: true),
                    DateCreatedUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    DateUpdatedUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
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
