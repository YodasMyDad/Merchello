using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class AddAuditHardeningFixes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_merchelloProductRootTranslations_Culture_RootUrl",
                table: "merchelloProductRootTranslations");

            migrationBuilder.AlterColumn<string>(
                name: "RootUrl",
                table: "merchelloProductRootTranslations",
                type: "nvarchar(450)",
                maxLength: 450,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(850)",
                oldMaxLength: 850,
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductRootTranslations_Culture_RootUrl",
                table: "merchelloProductRootTranslations",
                columns: new[] { "Culture", "RootUrl" },
                filter: "[RootUrl] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_merchelloProductRootTranslations_Culture_RootUrl",
                table: "merchelloProductRootTranslations");

            migrationBuilder.AlterColumn<string>(
                name: "RootUrl",
                table: "merchelloProductRootTranslations",
                type: "nvarchar(850)",
                maxLength: 850,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(450)",
                oldMaxLength: 450,
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductRootTranslations_Culture_RootUrl",
                table: "merchelloProductRootTranslations",
                columns: new[] { "Culture", "RootUrl" },
                filter: "[RootUrl] IS NOT NULL");
        }
    }
}
