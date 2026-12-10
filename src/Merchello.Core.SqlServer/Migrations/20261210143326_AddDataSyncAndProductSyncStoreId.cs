using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class AddDataSyncAndProductSyncStoreId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "StoreId",
                table: "merchelloProductSyncRuns",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "StoreId",
                table: "merchelloDataSyncSessions",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "StoreId",
                table: "merchelloDataSyncRuns",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductSyncRuns_StoreId",
                table: "merchelloProductSyncRuns",
                column: "StoreId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDataSyncSessions_StoreId",
                table: "merchelloDataSyncSessions",
                column: "StoreId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDataSyncRuns_StoreId",
                table: "merchelloDataSyncRuns",
                column: "StoreId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_merchelloProductSyncRuns_StoreId",
                table: "merchelloProductSyncRuns");

            migrationBuilder.DropIndex(
                name: "IX_merchelloDataSyncSessions_StoreId",
                table: "merchelloDataSyncSessions");

            migrationBuilder.DropIndex(
                name: "IX_merchelloDataSyncRuns_StoreId",
                table: "merchelloDataSyncRuns");

            migrationBuilder.DropColumn(
                name: "StoreId",
                table: "merchelloProductSyncRuns");

            migrationBuilder.DropColumn(
                name: "StoreId",
                table: "merchelloDataSyncSessions");

            migrationBuilder.DropColumn(
                name: "StoreId",
                table: "merchelloDataSyncRuns");
        }
    }
}
