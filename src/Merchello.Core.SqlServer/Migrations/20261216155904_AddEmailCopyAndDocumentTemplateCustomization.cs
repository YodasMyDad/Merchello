using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class AddEmailCopyAndDocumentTemplateCustomization : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "BodyContent",
                table: "merchelloEmailConfigurations",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CtaLabelExpression",
                table: "merchelloEmailConfigurations",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CtaUrlExpression",
                table: "merchelloEmailConfigurations",
                type: "nvarchar(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FooterCopyExpression",
                table: "merchelloEmailConfigurations",
                type: "nvarchar(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "HeadingExpression",
                table: "merchelloEmailConfigurations",
                type: "nvarchar(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IncludeOrderSummary",
                table: "merchelloEmailConfigurations",
                type: "bit",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<bool>(
                name: "UseCustomCopy",
                table: "merchelloEmailConfigurations",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "PdfSettingsJson",
                table: "merchelloDocumentTemplates",
                type: "nvarchar(max)",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "BodyContent",
                table: "merchelloEmailConfigurations");

            migrationBuilder.DropColumn(
                name: "CtaLabelExpression",
                table: "merchelloEmailConfigurations");

            migrationBuilder.DropColumn(
                name: "CtaUrlExpression",
                table: "merchelloEmailConfigurations");

            migrationBuilder.DropColumn(
                name: "FooterCopyExpression",
                table: "merchelloEmailConfigurations");

            migrationBuilder.DropColumn(
                name: "HeadingExpression",
                table: "merchelloEmailConfigurations");

            migrationBuilder.DropColumn(
                name: "IncludeOrderSummary",
                table: "merchelloEmailConfigurations");

            migrationBuilder.DropColumn(
                name: "UseCustomCopy",
                table: "merchelloEmailConfigurations");

            migrationBuilder.DropColumn(
                name: "PdfSettingsJson",
                table: "merchelloDocumentTemplates");
        }
    }
}
