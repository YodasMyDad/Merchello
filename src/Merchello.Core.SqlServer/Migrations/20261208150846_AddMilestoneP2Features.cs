using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class AddMilestoneP2Features : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ConcurrencyStamp",
                table: "merchelloGiftCards",
                type: "nvarchar(40)",
                maxLength: 40,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PinHash",
                table: "merchelloGiftCards",
                type: "nvarchar(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CurrencyValuesJson",
                table: "merchelloDiscounts",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsBulkCodePool",
                table: "merchelloDiscounts",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "RewardType",
                table: "merchelloDiscounts",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "RuleTreeJson",
                table: "merchelloDiscounts",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TieredConfigJson",
                table: "merchelloDiscounts",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "merchelloDiscountCouponCodes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DiscountId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Code = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    BatchName = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    MaxRedemptions = table.Column<int>(type: "int", nullable: false, defaultValue: 1),
                    RedemptionCount = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    RedeemedByCustomerId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RedeemedInvoiceId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RedeemedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ExpiresAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    IsRevoked = table.Column<bool>(type: "bit", nullable: false, defaultValue: false),
                    DateCreated = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloDiscountCouponCodes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_merchelloDiscountCouponCodes_merchelloDiscounts_DiscountId",
                        column: x => x.DiscountId,
                        principalTable: "merchelloDiscounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "merchelloDraftOrders",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DraftNumber = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: false),
                    Status = table.Column<int>(type: "int", nullable: false),
                    CustomerId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    CustomerEmail = table.Column<string>(type: "nvarchar(254)", maxLength: 254, nullable: true),
                    BillingName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    BillingCompany = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    BillingAddressOne = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    BillingAddressTwo = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    BillingTownCity = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    BillingCountyStateName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    BillingCountyStateCode = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: true),
                    BillingPostalCode = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: true),
                    BillingCountry = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    BillingCountryCode = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: true),
                    BillingEmail = table.Column<string>(type: "nvarchar(254)", maxLength: 254, nullable: true),
                    BillingPhone = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: true),
                    ShippingName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    ShippingCompany = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    ShippingAddressOne = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    ShippingAddressTwo = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    ShippingTownCity = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    ShippingCountyStateName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    ShippingCountyStateCode = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: true),
                    ShippingPostalCode = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: true),
                    ShippingCountry = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    ShippingCountryCode = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: true),
                    ShippingEmail = table.Column<string>(type: "nvarchar(254)", maxLength: 254, nullable: true),
                    ShippingPhone = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: true),
                    ShippingSameAsBilling = table.Column<bool>(type: "bit", nullable: false),
                    CurrencyCode = table.Column<string>(type: "nvarchar(3)", maxLength: 3, nullable: false),
                    CurrencySymbol = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: false),
                    StoreCurrencyCode = table.Column<string>(type: "nvarchar(3)", maxLength: 3, nullable: false),
                    TaxExempt = table.Column<bool>(type: "bit", nullable: false),
                    SelectedShippingOptionId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    DraftOrder_ShippingName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    ShippingAmount = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    DiscountAmount = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    DiscountDescription = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    SubTotal = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    Tax = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    Total = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    ReserveInventory = table.Column<bool>(type: "bit", nullable: false),
                    ReserveInventoryUntilUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    PaymentLinkToken = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: true),
                    PaymentLinkUrl = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    PaymentLinkExpiresAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    PaymentLinkLandingUrl = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    ConvertedInvoiceId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    PurchaseOrder = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    Notes = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    CreatedBy = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: true),
                    ExtendedData = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    DateCreated = table.Column<DateTime>(type: "datetime2", nullable: false),
                    DateUpdated = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloDraftOrders", x => x.Id);
                    table.ForeignKey(
                        name: "FK_merchelloDraftOrders_merchelloCustomers_CustomerId",
                        column: x => x.CustomerId,
                        principalTable: "merchelloCustomers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "merchelloDraftOrderLineItems",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DraftOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProductId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    WarehouseId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Sku = table.Column<string>(type: "nvarchar(150)", maxLength: 150, nullable: true),
                    Name = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    Quantity = table.Column<int>(type: "int", nullable: false),
                    UnitPrice = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    Cost = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    IsTaxable = table.Column<bool>(type: "bit", nullable: false),
                    TaxGroupId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    TaxRate = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    LineItemType = table.Column<int>(type: "int", nullable: false),
                    SortOrder = table.Column<int>(type: "int", nullable: false),
                    ExtendedData = table.Column<string>(type: "nvarchar(max)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloDraftOrderLineItems", x => x.Id);
                    table.ForeignKey(
                        name: "FK_merchelloDraftOrderLineItems_merchelloDraftOrders_DraftOrderId",
                        column: x => x.DraftOrderId,
                        principalTable: "merchelloDraftOrders",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDiscountCouponCodes_Code",
                table: "merchelloDiscountCouponCodes",
                column: "Code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDiscountCouponCodes_DiscountId",
                table: "merchelloDiscountCouponCodes",
                column: "DiscountId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDiscountCouponCodes_DiscountId_IsRevoked",
                table: "merchelloDiscountCouponCodes",
                columns: new[] { "DiscountId", "IsRevoked" });

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDraftOrderLineItems_DraftOrderId",
                table: "merchelloDraftOrderLineItems",
                column: "DraftOrderId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDraftOrders_CustomerId",
                table: "merchelloDraftOrders",
                column: "CustomerId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDraftOrders_DateCreated",
                table: "merchelloDraftOrders",
                column: "DateCreated");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDraftOrders_DraftNumber",
                table: "merchelloDraftOrders",
                column: "DraftNumber",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDraftOrders_PaymentLinkExpiresAtUtc",
                table: "merchelloDraftOrders",
                column: "PaymentLinkExpiresAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDraftOrders_PaymentLinkToken",
                table: "merchelloDraftOrders",
                column: "PaymentLinkToken",
                unique: true,
                filter: "[PaymentLinkToken] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDraftOrders_ReserveInventoryUntilUtc",
                table: "merchelloDraftOrders",
                column: "ReserveInventoryUntilUtc");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDraftOrders_Status",
                table: "merchelloDraftOrders",
                column: "Status");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "merchelloDiscountCouponCodes");

            migrationBuilder.DropTable(
                name: "merchelloDraftOrderLineItems");

            migrationBuilder.DropTable(
                name: "merchelloDraftOrders");

            migrationBuilder.DropColumn(
                name: "ConcurrencyStamp",
                table: "merchelloGiftCards");

            migrationBuilder.DropColumn(
                name: "PinHash",
                table: "merchelloGiftCards");

            migrationBuilder.DropColumn(
                name: "CurrencyValuesJson",
                table: "merchelloDiscounts");

            migrationBuilder.DropColumn(
                name: "IsBulkCodePool",
                table: "merchelloDiscounts");

            migrationBuilder.DropColumn(
                name: "RewardType",
                table: "merchelloDiscounts");

            migrationBuilder.DropColumn(
                name: "RuleTreeJson",
                table: "merchelloDiscounts");

            migrationBuilder.DropColumn(
                name: "TieredConfigJson",
                table: "merchelloDiscounts");
        }
    }
}
