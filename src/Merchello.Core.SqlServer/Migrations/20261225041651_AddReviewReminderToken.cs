using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class AddReviewReminderToken : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ReminderTokenHash",
                table: "merchelloReviewInvitations",
                type: "nvarchar(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloReviewInvitations_ReminderTokenHash",
                table: "merchelloReviewInvitations",
                column: "ReminderTokenHash");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_merchelloReviewInvitations_ReminderTokenHash",
                table: "merchelloReviewInvitations");

            migrationBuilder.DropColumn(
                name: "ReminderTokenHash",
                table: "merchelloReviewInvitations");
        }
    }
}
