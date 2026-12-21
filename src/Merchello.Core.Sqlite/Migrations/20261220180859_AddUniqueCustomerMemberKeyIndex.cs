using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AddUniqueCustomerMemberKeyIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Clear duplicate non-null MemberKey links before enforcing filtered uniqueness,
            // preserving the earliest non-anonymized customer record for each member.
            migrationBuilder.Sql(
                """
                UPDATE "merchelloCustomers"
                SET "MemberKey" = NULL
                WHERE "MemberKey" IS NOT NULL
                  AND "Id" IN (
                      SELECT "Id" FROM (
                          SELECT
                              "Id",
                              ROW_NUMBER() OVER (
                                  PARTITION BY "MemberKey"
                                  ORDER BY "IsAnonymized" ASC, "DateCreated" ASC, "Id" ASC
                              ) AS "RowNum"
                          FROM "merchelloCustomers"
                          WHERE "MemberKey" IS NOT NULL
                      )
                      WHERE "RowNum" > 1
                  );
                """);

            migrationBuilder.DropIndex(
                name: "IX_merchelloCustomers_MemberKey",
                table: "merchelloCustomers");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloCustomers_MemberKey",
                table: "merchelloCustomers",
                column: "MemberKey",
                unique: true,
                filter: "[MemberKey] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_merchelloCustomers_MemberKey",
                table: "merchelloCustomers");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloCustomers_MemberKey",
                table: "merchelloCustomers",
                column: "MemberKey",
                filter: "[MemberKey] IS NOT NULL");
        }
    }
}
