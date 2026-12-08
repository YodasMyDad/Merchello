using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class AddMcpServerAndActionProposals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "McpJson",
                table: "merchelloStores",
                type: "nvarchar(max)",
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateTable(
                name: "merchelloMcpActionProposals",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ActionKind = table.Column<int>(type: "int", nullable: false),
                    Mode = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    Status = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    Title = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: false),
                    Summary = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
                    PayloadJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    PreviewJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    TargetIdsJson = table.Column<string>(type: "nvarchar(max)", nullable: false, defaultValue: "[]"),
                    AffectedCount = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    SnapshotHash = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    ConfirmationPhrase = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    RequiresTypedConfirm = table.Column<bool>(type: "bit", nullable: false, defaultValue: false),
                    RequiredPermissionsJson = table.Column<string>(type: "nvarchar(max)", nullable: false, defaultValue: "[]"),
                    ReviewPath = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    CredentialKind = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    CredentialId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    CreatedByUserKey = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    CreatedByUserName = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: true),
                    ConfirmedByUserKey = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ConfirmedByUserName = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: true),
                    ConfirmedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ExecutedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ResultJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    ErrorCode = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    ExpiresAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    DateCreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    DateUpdatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloMcpActionProposals", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "merchelloMcpApiKeys",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    KeyPrefix = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    KeyHash = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    UserKey = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    UserName = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                    ScopesJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    RateLimitPerMinute = table.Column<int>(type: "int", nullable: false, defaultValue: 60),
                    ExpiresAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    LastUsedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    LastUsedIpHash = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: true),
                    RevokedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    RevokedByUserKey = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    DateCreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloMcpApiKeys", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "merchelloMcpOAuthAuthorizationCodes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CodeHash = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    ClientId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    UserKey = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    UserName = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                    RedirectUri = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
                    CodeChallenge = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    CodeChallengeMethod = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false, defaultValue: "S256"),
                    ScopesJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ConsumedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    DateCreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloMcpOAuthAuthorizationCodes", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "merchelloMcpOAuthAuthorizeRequests",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ClientId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    ClientName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    RedirectUri = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
                    CodeChallenge = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    CodeChallengeMethod = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false, defaultValue: "S256"),
                    State = table.Column<string>(type: "nvarchar(1024)", maxLength: 1024, nullable: true),
                    RequestedScopesJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    IncludeWriteProposals = table.Column<bool>(type: "bit", nullable: false, defaultValue: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ConsumedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    DateCreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloMcpOAuthAuthorizeRequests", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "merchelloMcpOAuthClients",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ClientId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    ClientSecretHash = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: true),
                    ClientName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    RedirectUrisJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    TokenEndpointAuthMethod = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false, defaultValue: "none"),
                    RegisteredIpHash = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: true),
                    DateCreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloMcpOAuthClients", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "merchelloMcpOAuthGrants",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ClientId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    ClientName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    UserKey = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    UserName = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                    ScopesJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    AccessTokenPrefix = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    AccessTokenHash = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    AccessTokenExpiresAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    RefreshTokenHash = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    PreviousRefreshTokenHash = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: true),
                    RefreshTokenExpiresAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    RateLimitPerMinute = table.Column<int>(type: "int", nullable: false, defaultValue: 60),
                    LastUsedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    LastUsedIpHash = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: true),
                    RevokedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    RevokedByUserKey = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RevokedReason = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true),
                    DateCreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    DateUpdatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloMcpOAuthGrants", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_merchelloMcpActionProposals_ActionKind",
                table: "merchelloMcpActionProposals",
                column: "ActionKind");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloMcpActionProposals_DateCreatedUtc",
                table: "merchelloMcpActionProposals",
                column: "DateCreatedUtc");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloMcpActionProposals_ExecutedAtUtc",
                table: "merchelloMcpActionProposals",
                column: "ExecutedAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloMcpActionProposals_ExpiresAtUtc",
                table: "merchelloMcpActionProposals",
                column: "ExpiresAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloMcpActionProposals_Status",
                table: "merchelloMcpActionProposals",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloMcpActionProposals_Status_ExpiresAtUtc",
                table: "merchelloMcpActionProposals",
                columns: new[] { "Status", "ExpiresAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_merchelloMcpApiKeys_KeyHash",
                table: "merchelloMcpApiKeys",
                column: "KeyHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloMcpApiKeys_RevokedAtUtc",
                table: "merchelloMcpApiKeys",
                column: "RevokedAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloMcpApiKeys_UserKey",
                table: "merchelloMcpApiKeys",
                column: "UserKey");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloMcpOAuthAuthorizationCodes_ClientId",
                table: "merchelloMcpOAuthAuthorizationCodes",
                column: "ClientId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloMcpOAuthAuthorizationCodes_CodeHash",
                table: "merchelloMcpOAuthAuthorizationCodes",
                column: "CodeHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloMcpOAuthAuthorizationCodes_ExpiresAtUtc",
                table: "merchelloMcpOAuthAuthorizationCodes",
                column: "ExpiresAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloMcpOAuthAuthorizeRequests_ClientId",
                table: "merchelloMcpOAuthAuthorizeRequests",
                column: "ClientId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloMcpOAuthAuthorizeRequests_ExpiresAtUtc",
                table: "merchelloMcpOAuthAuthorizeRequests",
                column: "ExpiresAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloMcpOAuthClients_ClientId",
                table: "merchelloMcpOAuthClients",
                column: "ClientId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloMcpOAuthGrants_AccessTokenHash",
                table: "merchelloMcpOAuthGrants",
                column: "AccessTokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloMcpOAuthGrants_ClientId",
                table: "merchelloMcpOAuthGrants",
                column: "ClientId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloMcpOAuthGrants_PreviousRefreshTokenHash",
                table: "merchelloMcpOAuthGrants",
                column: "PreviousRefreshTokenHash");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloMcpOAuthGrants_RefreshTokenHash",
                table: "merchelloMcpOAuthGrants",
                column: "RefreshTokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloMcpOAuthGrants_RevokedAtUtc",
                table: "merchelloMcpOAuthGrants",
                column: "RevokedAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloMcpOAuthGrants_UserKey",
                table: "merchelloMcpOAuthGrants",
                column: "UserKey");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "merchelloMcpActionProposals");

            migrationBuilder.DropTable(
                name: "merchelloMcpApiKeys");

            migrationBuilder.DropTable(
                name: "merchelloMcpOAuthAuthorizationCodes");

            migrationBuilder.DropTable(
                name: "merchelloMcpOAuthAuthorizeRequests");

            migrationBuilder.DropTable(
                name: "merchelloMcpOAuthClients");

            migrationBuilder.DropTable(
                name: "merchelloMcpOAuthGrants");

            migrationBuilder.DropColumn(
                name: "McpJson",
                table: "merchelloStores");
        }
    }
}
