using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class AddAbandonedCheckoutConsentAndEmailReplyTo : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ReplyToExpression",
                table: "merchelloEmailConfigurations",
                type: "nvarchar(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "AcceptsMarketing",
                table: "merchelloAbandonedCheckouts",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "DateUnsubscribedUtc",
                table: "merchelloAbandonedCheckouts",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsUnsubscribed",
                table: "merchelloAbandonedCheckouts",
                type: "bit",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ReplyToExpression",
                table: "merchelloEmailConfigurations");

            migrationBuilder.DropColumn(
                name: "AcceptsMarketing",
                table: "merchelloAbandonedCheckouts");

            migrationBuilder.DropColumn(
                name: "DateUnsubscribedUtc",
                table: "merchelloAbandonedCheckouts");

            migrationBuilder.DropColumn(
                name: "IsUnsubscribed",
                table: "merchelloAbandonedCheckouts");
        }
    }
}
