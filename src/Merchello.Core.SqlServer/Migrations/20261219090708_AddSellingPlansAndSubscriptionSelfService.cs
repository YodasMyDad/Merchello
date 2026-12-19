using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class AddSellingPlansAndSubscriptionSelfService : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "NextDeliverySkippedUntilUtc",
                table: "merchelloSubscriptions",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "SellingPlanId",
                table: "merchelloSubscriptions",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ShippingAddress",
                table: "merchelloSubscriptions",
                type: "nvarchar(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SkippedBillingCyclesCount",
                table: "merchelloSubscriptions",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateTable(
                name: "merchelloSellingPlanGroups",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    StoreId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Name = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    MerchantCode = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    Description = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    AllowOneTimePurchase = table.Column<bool>(type: "bit", nullable: false, defaultValue: true),
                    IsActive = table.Column<bool>(type: "bit", nullable: false, defaultValue: true),
                    SortOrder = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    DateCreated = table.Column<DateTime>(type: "datetime2", nullable: false),
                    DateUpdated = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloSellingPlanGroups", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "merchelloProductRootSellingPlanGroups",
                columns: table => new
                {
                    ProductRootId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SellingPlanGroupId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SortOrder = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    DateCreated = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloProductRootSellingPlanGroups", x => new { x.ProductRootId, x.SellingPlanGroupId });
                    table.ForeignKey(
                        name: "FK_merchelloProductRootSellingPlanGroups_merchelloProductRoots_ProductRootId",
                        column: x => x.ProductRootId,
                        principalTable: "merchelloProductRoots",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_merchelloProductRootSellingPlanGroups_merchelloSellingPlanGroups_SellingPlanGroupId",
                        column: x => x.SellingPlanGroupId,
                        principalTable: "merchelloSellingPlanGroups",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "merchelloSellingPlans",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SellingPlanGroupId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Description = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    BillingInterval = table.Column<int>(type: "int", nullable: false),
                    BillingIntervalCount = table.Column<int>(type: "int", nullable: false, defaultValue: 1),
                    PricingAdjustmentType = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    PricingAdjustmentValue = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false, defaultValue: 0m),
                    TrialDays = table.Column<int>(type: "int", nullable: true),
                    IsZeroUpfrontTrial = table.Column<bool>(type: "bit", nullable: false, defaultValue: false),
                    StripePriceId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    PayPalPlanId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    BraintreePlanId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    IsActive = table.Column<bool>(type: "bit", nullable: false, defaultValue: true),
                    SortOrder = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    DateCreated = table.Column<DateTime>(type: "datetime2", nullable: false),
                    DateUpdated = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloSellingPlans", x => x.Id);
                    table.ForeignKey(
                        name: "FK_merchelloSellingPlans_merchelloSellingPlanGroups_SellingPlanGroupId",
                        column: x => x.SellingPlanGroupId,
                        principalTable: "merchelloSellingPlanGroups",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_merchelloSubscriptions_SellingPlanId",
                table: "merchelloSubscriptions",
                column: "SellingPlanId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductRootSellingPlanGroups_SellingPlanGroupId",
                table: "merchelloProductRootSellingPlanGroups",
                column: "SellingPlanGroupId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloSellingPlanGroups_IsActive",
                table: "merchelloSellingPlanGroups",
                column: "IsActive");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloSellingPlanGroups_MerchantCode_Global",
                table: "merchelloSellingPlanGroups",
                column: "MerchantCode",
                unique: true,
                filter: "[StoreId] IS NULL AND [MerchantCode] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloSellingPlanGroups_StoreId",
                table: "merchelloSellingPlanGroups",
                column: "StoreId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloSellingPlanGroups_StoreId_MerchantCode",
                table: "merchelloSellingPlanGroups",
                columns: new[] { "StoreId", "MerchantCode" },
                unique: true,
                filter: "[StoreId] IS NOT NULL AND [MerchantCode] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloSellingPlans_IsActive",
                table: "merchelloSellingPlans",
                column: "IsActive");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloSellingPlans_SellingPlanGroupId",
                table: "merchelloSellingPlans",
                column: "SellingPlanGroupId");

            migrationBuilder.AddForeignKey(
                name: "FK_merchelloSubscriptions_merchelloSellingPlans_SellingPlanId",
                table: "merchelloSubscriptions",
                column: "SellingPlanId",
                principalTable: "merchelloSellingPlans",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_merchelloSubscriptions_merchelloSellingPlans_SellingPlanId",
                table: "merchelloSubscriptions");

            migrationBuilder.DropTable(
                name: "merchelloProductRootSellingPlanGroups");

            migrationBuilder.DropTable(
                name: "merchelloSellingPlans");

            migrationBuilder.DropTable(
                name: "merchelloSellingPlanGroups");

            migrationBuilder.DropIndex(
                name: "IX_merchelloSubscriptions_SellingPlanId",
                table: "merchelloSubscriptions");

            migrationBuilder.DropColumn(
                name: "NextDeliverySkippedUntilUtc",
                table: "merchelloSubscriptions");

            migrationBuilder.DropColumn(
                name: "SellingPlanId",
                table: "merchelloSubscriptions");

            migrationBuilder.DropColumn(
                name: "ShippingAddress",
                table: "merchelloSubscriptions");

            migrationBuilder.DropColumn(
                name: "SkippedBillingCyclesCount",
                table: "merchelloSubscriptions");
        }
    }
}
