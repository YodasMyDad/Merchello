using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class AddMultiChannelProductFeeds : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Channel",
                table: "merchelloProductFeeds",
                type: "nvarchar(50)",
                maxLength: 50,
                nullable: false,
                defaultValue: "google-shopping");

            migrationBuilder.AddColumn<string>(
                name: "Format",
                table: "merchelloProductFeeds",
                type: "nvarchar(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "xml");

            migrationBuilder.AddColumn<string>(
                name: "OptionsJson",
                table: "merchelloProductFeeds",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductFeeds_Channel",
                table: "merchelloProductFeeds",
                column: "Channel");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_merchelloProductFeeds_Channel",
                table: "merchelloProductFeeds");

            migrationBuilder.DropColumn(
                name: "Channel",
                table: "merchelloProductFeeds");

            migrationBuilder.DropColumn(
                name: "Format",
                table: "merchelloProductFeeds");

            migrationBuilder.DropColumn(
                name: "OptionsJson",
                table: "merchelloProductFeeds");
        }
    }
}
