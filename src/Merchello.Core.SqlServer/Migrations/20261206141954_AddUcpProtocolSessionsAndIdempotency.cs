using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class AddUcpProtocolSessionsAndIdempotency : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "merchelloProtocolIdempotencyRecords",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CompositeKeyHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Protocol = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    AgentId = table.Column<string>(type: "nvarchar(512)", maxLength: 512, nullable: false),
                    HttpMethod = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    RequestPath = table.Column<string>(type: "nvarchar(512)", maxLength: 512, nullable: false),
                    IdempotencyKey = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    RequestBodyHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    State = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    StatusCode = table.Column<int>(type: "int", nullable: false),
                    ResponseContentType = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: true),
                    ResponseBody = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ExpiresAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloProtocolIdempotencyRecords", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "merchelloProtocolSessions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Protocol = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    SessionType = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    AgentId = table.Column<string>(type: "nvarchar(512)", maxLength: 512, nullable: false),
                    ProfileUri = table.Column<string>(type: "nvarchar(2048)", maxLength: 2048, nullable: true),
                    Status = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    LinkedCartId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    InvoiceId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    StateJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ExpiresAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ConcurrencyStamp = table.Column<string>(type: "nvarchar(36)", maxLength: 36, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloProtocolSessions", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProtocolIdempotencyRecords_CompositeKeyHash",
                table: "merchelloProtocolIdempotencyRecords",
                column: "CompositeKeyHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProtocolIdempotencyRecords_ExpiresAtUtc",
                table: "merchelloProtocolIdempotencyRecords",
                column: "ExpiresAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProtocolSessions_AgentId",
                table: "merchelloProtocolSessions",
                column: "AgentId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProtocolSessions_ExpiresAtUtc",
                table: "merchelloProtocolSessions",
                column: "ExpiresAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProtocolSessions_InvoiceId",
                table: "merchelloProtocolSessions",
                column: "InvoiceId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProtocolSessions_LinkedCartId",
                table: "merchelloProtocolSessions",
                column: "LinkedCartId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "merchelloProtocolIdempotencyRecords");

            migrationBuilder.DropTable(
                name: "merchelloProtocolSessions");
        }
    }
}
