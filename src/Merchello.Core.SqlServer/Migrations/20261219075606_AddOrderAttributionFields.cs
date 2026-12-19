using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class AddOrderAttributionFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ClickId",
                table: "merchelloInvoices",
                type: "nvarchar(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LandingPage",
                table: "merchelloInvoices",
                type: "nvarchar(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReferringSite",
                table: "merchelloInvoices",
                type: "nvarchar(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "UtmCampaign",
                table: "merchelloInvoices",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "UtmContent",
                table: "merchelloInvoices",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "UtmMedium",
                table: "merchelloInvoices",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "UtmSource",
                table: "merchelloInvoices",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "UtmTerm",
                table: "merchelloInvoices",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ClickId",
                table: "merchelloBaskets",
                type: "nvarchar(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LandingPage",
                table: "merchelloBaskets",
                type: "nvarchar(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReferringSite",
                table: "merchelloBaskets",
                type: "nvarchar(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "UtmCampaign",
                table: "merchelloBaskets",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "UtmContent",
                table: "merchelloBaskets",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "UtmMedium",
                table: "merchelloBaskets",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "UtmSource",
                table: "merchelloBaskets",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "UtmTerm",
                table: "merchelloBaskets",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloInvoices_UtmCampaign",
                table: "merchelloInvoices",
                column: "UtmCampaign",
                filter: "[UtmCampaign] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloInvoices_UtmSource",
                table: "merchelloInvoices",
                column: "UtmSource",
                filter: "[UtmSource] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_merchelloInvoices_UtmCampaign",
                table: "merchelloInvoices");

            migrationBuilder.DropIndex(
                name: "IX_merchelloInvoices_UtmSource",
                table: "merchelloInvoices");

            migrationBuilder.DropColumn(
                name: "ClickId",
                table: "merchelloInvoices");

            migrationBuilder.DropColumn(
                name: "LandingPage",
                table: "merchelloInvoices");

            migrationBuilder.DropColumn(
                name: "ReferringSite",
                table: "merchelloInvoices");

            migrationBuilder.DropColumn(
                name: "UtmCampaign",
                table: "merchelloInvoices");

            migrationBuilder.DropColumn(
                name: "UtmContent",
                table: "merchelloInvoices");

            migrationBuilder.DropColumn(
                name: "UtmMedium",
                table: "merchelloInvoices");

            migrationBuilder.DropColumn(
                name: "UtmSource",
                table: "merchelloInvoices");

            migrationBuilder.DropColumn(
                name: "UtmTerm",
                table: "merchelloInvoices");

            migrationBuilder.DropColumn(
                name: "ClickId",
                table: "merchelloBaskets");

            migrationBuilder.DropColumn(
                name: "LandingPage",
                table: "merchelloBaskets");

            migrationBuilder.DropColumn(
                name: "ReferringSite",
                table: "merchelloBaskets");

            migrationBuilder.DropColumn(
                name: "UtmCampaign",
                table: "merchelloBaskets");

            migrationBuilder.DropColumn(
                name: "UtmContent",
                table: "merchelloBaskets");

            migrationBuilder.DropColumn(
                name: "UtmMedium",
                table: "merchelloBaskets");

            migrationBuilder.DropColumn(
                name: "UtmSource",
                table: "merchelloBaskets");

            migrationBuilder.DropColumn(
                name: "UtmTerm",
                table: "merchelloBaskets");
        }
    }
}
