using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class AddUniqueProductReviewCustomerIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Detach duplicate CustomerId links on legacy rows before creating the paired filtered unique indexes
            // so upgrades on existing databases never fail (retaining Approved -> Verified -> newest review).
            migrationBuilder.Sql("""
                ;WITH RankedReviews AS (
                    SELECT [Id],
                           ROW_NUMBER() OVER (
                               PARTITION BY [StoreId], [ProductRootId], [CustomerId]
                               ORDER BY CASE WHEN [Status] = 1 THEN 0 ELSE 1 END,
                                        CASE WHEN [IsVerifiedBuyer] = 1 THEN 0 ELSE 1 END,
                                        [DateReviewedUtc] DESC,
                                        [Id] ASC
                           ) AS [RowNum]
                    FROM [merchelloProductReviews]
                    WHERE [CustomerId] IS NOT NULL
                )
                UPDATE r
                SET r.[CustomerId] = NULL
                FROM [merchelloProductReviews] r
                INNER JOIN RankedReviews rr ON r.[Id] = rr.[Id]
                WHERE rr.[RowNum] > 1;
                """);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductReviews_ProductRootId_CustomerId_Global",
                table: "merchelloProductReviews",
                columns: new[] { "ProductRootId", "CustomerId" },
                unique: true,
                filter: "[StoreId] IS NULL AND [CustomerId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductReviews_StoreId_ProductRootId_CustomerId",
                table: "merchelloProductReviews",
                columns: new[] { "StoreId", "ProductRootId", "CustomerId" },
                unique: true,
                filter: "[StoreId] IS NOT NULL AND [CustomerId] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_merchelloProductReviews_ProductRootId_CustomerId_Global",
                table: "merchelloProductReviews");

            migrationBuilder.DropIndex(
                name: "IX_merchelloProductReviews_StoreId_ProductRootId_CustomerId",
                table: "merchelloProductReviews");
        }
    }
}
