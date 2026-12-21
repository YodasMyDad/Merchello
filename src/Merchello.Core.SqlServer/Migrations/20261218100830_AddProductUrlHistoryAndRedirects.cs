using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class AddProductUrlHistoryAndRedirects : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "merchelloUrlRedirects",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    StoreId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Culture = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: true),
                    CultureKey = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false, defaultValue: ""),
                    SourcePath = table.Column<string>(type: "nvarchar(800)", maxLength: 800, nullable: false),
                    TargetPath = table.Column<string>(type: "nvarchar(800)", maxLength: 800, nullable: false),
                    StatusCode = table.Column<int>(type: "int", nullable: false, defaultValue: 301),
                    ProductRootId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    IsFromHistory = table.Column<bool>(type: "bit", nullable: false, defaultValue: false),
                    CreatedBy = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: true),
                    DateCreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    DateUpdatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloUrlRedirects", x => x.Id);
                    table.ForeignKey(
                        name: "FK_merchelloUrlRedirects_merchelloProductRoots_ProductRootId",
                        column: x => x.ProductRootId,
                        principalTable: "merchelloProductRoots",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "merchelloProductUrlHistory",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProductRootId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProductId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Culture = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: true),
                    PreviousPath = table.Column<string>(type: "nvarchar(800)", maxLength: 800, nullable: false),
                    NewPath = table.Column<string>(type: "nvarchar(800)", maxLength: 800, nullable: false),
                    ChangeKind = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    Resolution = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    UrlRedirectId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ChangedBy = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: true),
                    DateChangedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ResolvedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ResolvedBy = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloProductUrlHistory", x => x.Id);
                    table.ForeignKey(
                        name: "FK_merchelloProductUrlHistory_merchelloProductRoots_ProductRootId",
                        column: x => x.ProductRootId,
                        principalTable: "merchelloProductRoots",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_merchelloProductUrlHistory_merchelloUrlRedirects_UrlRedirectId",
                        column: x => x.UrlRedirectId,
                        principalTable: "merchelloUrlRedirects",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductUrlHistory_DateChangedUtc",
                table: "merchelloProductUrlHistory",
                column: "DateChangedUtc");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductUrlHistory_ProductRootId",
                table: "merchelloProductUrlHistory",
                column: "ProductRootId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductUrlHistory_ProductRootId_Resolution",
                table: "merchelloProductUrlHistory",
                columns: new[] { "ProductRootId", "Resolution" });

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductUrlHistory_Resolution",
                table: "merchelloProductUrlHistory",
                column: "Resolution");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductUrlHistory_UrlRedirectId",
                table: "merchelloProductUrlHistory",
                column: "UrlRedirectId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloUrlRedirects_CultureKey_SourcePath_Global",
                table: "merchelloUrlRedirects",
                columns: new[] { "CultureKey", "SourcePath" },
                unique: true,
                filter: "[StoreId] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloUrlRedirects_ProductRootId",
                table: "merchelloUrlRedirects",
                column: "ProductRootId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloUrlRedirects_StoreId",
                table: "merchelloUrlRedirects",
                column: "StoreId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloUrlRedirects_StoreId_CultureKey_SourcePath",
                table: "merchelloUrlRedirects",
                columns: new[] { "StoreId", "CultureKey", "SourcePath" },
                unique: true,
                filter: "[StoreId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloUrlRedirects_TargetPath",
                table: "merchelloUrlRedirects",
                column: "TargetPath");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "merchelloProductUrlHistory");

            migrationBuilder.DropTable(
                name: "merchelloUrlRedirects");
        }
    }
}
