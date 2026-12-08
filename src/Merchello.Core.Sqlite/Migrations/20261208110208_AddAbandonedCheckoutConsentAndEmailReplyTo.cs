using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.Sqlite.Migrations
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
                type: "TEXT",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "AcceptsMarketing",
                table: "merchelloAbandonedCheckouts",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "DateUnsubscribedUtc",
                table: "merchelloAbandonedCheckouts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsUnsubscribed",
                table: "merchelloAbandonedCheckouts",
                type: "INTEGER",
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
