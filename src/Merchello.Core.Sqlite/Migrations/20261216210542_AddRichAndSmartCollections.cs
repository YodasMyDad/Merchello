using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AddRichAndSmartCollections : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsAutomatic",
                table: "merchelloProductRootCollections",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "SortOrder",
                table: "merchelloProductRootCollections",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "CollectionType",
                table: "merchelloProductCollections",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "DateCreatedUtc",
                table: "merchelloProductCollections",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "DateUpdatedUtc",
                table: "merchelloProductCollections",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "DefaultSortOrder",
                table: "merchelloProductCollections",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "Description",
                table: "merchelloProductCollections",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ImageMediaKey",
                table: "merchelloProductCollections",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastEvaluatedAtUtc",
                table: "merchelloProductCollections",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MetaDescription",
                table: "merchelloProductCollections",
                type: "TEXT",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "NoIndex",
                table: "merchelloProductCollections",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "PageTitle",
                table: "merchelloProductCollections",
                type: "TEXT",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RuleMatchMode",
                table: "merchelloProductCollections",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "RulesJson",
                table: "merchelloProductCollections",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Slug",
                table: "merchelloProductCollections",
                type: "TEXT",
                maxLength: 500,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductRootCollections_CollectionId_SortOrder",
                table: "merchelloProductRootCollections",
                columns: new[] { "CollectionId", "SortOrder" });

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductCollections_CollectionType",
                table: "merchelloProductCollections",
                column: "CollectionType");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductCollections_Slug",
                table: "merchelloProductCollections",
                column: "Slug",
                unique: true,
                filter: "[Slug] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_merchelloProductRootCollections_CollectionId_SortOrder",
                table: "merchelloProductRootCollections");

            migrationBuilder.DropIndex(
                name: "IX_merchelloProductCollections_CollectionType",
                table: "merchelloProductCollections");

            migrationBuilder.DropIndex(
                name: "IX_merchelloProductCollections_Slug",
                table: "merchelloProductCollections");

            migrationBuilder.DropColumn(
                name: "IsAutomatic",
                table: "merchelloProductRootCollections");

            migrationBuilder.DropColumn(
                name: "SortOrder",
                table: "merchelloProductRootCollections");

            migrationBuilder.DropColumn(
                name: "CollectionType",
                table: "merchelloProductCollections");

            migrationBuilder.DropColumn(
                name: "DateCreatedUtc",
                table: "merchelloProductCollections");

            migrationBuilder.DropColumn(
                name: "DateUpdatedUtc",
                table: "merchelloProductCollections");

            migrationBuilder.DropColumn(
                name: "DefaultSortOrder",
                table: "merchelloProductCollections");

            migrationBuilder.DropColumn(
                name: "Description",
                table: "merchelloProductCollections");

            migrationBuilder.DropColumn(
                name: "ImageMediaKey",
                table: "merchelloProductCollections");

            migrationBuilder.DropColumn(
                name: "LastEvaluatedAtUtc",
                table: "merchelloProductCollections");

            migrationBuilder.DropColumn(
                name: "MetaDescription",
                table: "merchelloProductCollections");

            migrationBuilder.DropColumn(
                name: "NoIndex",
                table: "merchelloProductCollections");

            migrationBuilder.DropColumn(
                name: "PageTitle",
                table: "merchelloProductCollections");

            migrationBuilder.DropColumn(
                name: "RuleMatchMode",
                table: "merchelloProductCollections");

            migrationBuilder.DropColumn(
                name: "RulesJson",
                table: "merchelloProductCollections");

            migrationBuilder.DropColumn(
                name: "Slug",
                table: "merchelloProductCollections");
        }
    }
}
