using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class AddCatalogOpsTagsVendorAndBackorders : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "AllowBackorder",
                table: "merchelloProductWarehouse",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "BackorderLimit",
                table: "merchelloProductWarehouse",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ExpectedReleaseDateUtc",
                table: "merchelloProducts",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsPreOrder",
                table: "merchelloProducts",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "Vendor",
                table: "merchelloProductRoots",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "merchelloProductTags",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    NormalizedName = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    DateCreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloProductTags", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "merchelloProductRootTags",
                columns: table => new
                {
                    ProductRootId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProductTagId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloProductRootTags", x => new { x.ProductRootId, x.ProductTagId });
                    table.ForeignKey(
                        name: "FK_merchelloProductRootTags_merchelloProductRoots_ProductRootId",
                        column: x => x.ProductRootId,
                        principalTable: "merchelloProductRoots",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_merchelloProductRootTags_merchelloProductTags_ProductTagId",
                        column: x => x.ProductTagId,
                        principalTable: "merchelloProductTags",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductRoots_Vendor",
                table: "merchelloProductRoots",
                column: "Vendor");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductRootTags_ProductTagId",
                table: "merchelloProductRootTags",
                column: "ProductTagId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductTags_NormalizedName",
                table: "merchelloProductTags",
                column: "NormalizedName",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "merchelloProductRootTags");

            migrationBuilder.DropTable(
                name: "merchelloProductTags");

            migrationBuilder.DropIndex(
                name: "IX_merchelloProductRoots_Vendor",
                table: "merchelloProductRoots");

            migrationBuilder.DropColumn(
                name: "AllowBackorder",
                table: "merchelloProductWarehouse");

            migrationBuilder.DropColumn(
                name: "BackorderLimit",
                table: "merchelloProductWarehouse");

            migrationBuilder.DropColumn(
                name: "ExpectedReleaseDateUtc",
                table: "merchelloProducts");

            migrationBuilder.DropColumn(
                name: "IsPreOrder",
                table: "merchelloProducts");

            migrationBuilder.DropColumn(
                name: "Vendor",
                table: "merchelloProductRoots");
        }
    }
}
