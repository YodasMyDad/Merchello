using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class AddDiscountUsageCouponCodeId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "DiscountCouponCodeId",
                table: "merchelloDiscountUsages",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDiscountUsages_DiscountCouponCodeId",
                table: "merchelloDiscountUsages",
                column: "DiscountCouponCodeId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_merchelloDiscountUsages_DiscountCouponCodeId",
                table: "merchelloDiscountUsages");

            migrationBuilder.DropColumn(
                name: "DiscountCouponCodeId",
                table: "merchelloDiscountUsages");
        }
    }
}
