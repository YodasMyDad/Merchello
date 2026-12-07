using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class AddDataSyncAndCustomerProfileFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ExtendedData",
                table: "merchelloCustomers",
                type: "nvarchar(max)",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "Notes",
                table: "merchelloCustomers",
                type: "nvarchar(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Phone",
                table: "merchelloCustomers",
                type: "nvarchar(50)",
                maxLength: 50,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "TaxExempt",
                table: "merchelloCustomers",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "merchelloDataSyncMappingPresets",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    EntityType = table.Column<int>(type: "int", nullable: false),
                    SourceAdapterAlias = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    ColumnMappingsJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    OptionsJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    DateCreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    DateUpdatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloDataSyncMappingPresets", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "merchelloDataSyncRuns",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SessionId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Direction = table.Column<int>(type: "int", nullable: false),
                    EntityType = table.Column<int>(type: "int", nullable: false),
                    SourceAdapterAlias = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Status = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    RequestedByUserId = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    RequestedByUserName = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true),
                    InputFileName = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    InputFilePath = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    OutputFileName = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    OutputFilePath = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    ErrorReportFilePath = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    RedirectMapFilePath = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    OptionsJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    SummaryJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    CurrentStage = table.Column<int>(type: "int", nullable: false),
                    StageMessage = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    TotalItems = table.Column<int>(type: "int", nullable: false),
                    ItemsProcessed = table.Column<int>(type: "int", nullable: false),
                    ItemsCreated = table.Column<int>(type: "int", nullable: false),
                    ItemsUpdated = table.Column<int>(type: "int", nullable: false),
                    ItemsSkipped = table.Column<int>(type: "int", nullable: false),
                    ItemsFailed = table.Column<int>(type: "int", nullable: false),
                    WarningCount = table.Column<int>(type: "int", nullable: false),
                    ErrorCount = table.Column<int>(type: "int", nullable: false),
                    CancelRequested = table.Column<bool>(type: "bit", nullable: false),
                    StartedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    CompletedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    RevertedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    DateCreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ErrorMessage = table.Column<string>(type: "nvarchar(max)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloDataSyncRuns", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "merchelloDataSyncSessions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    EntityType = table.Column<int>(type: "int", nullable: false),
                    SourceAdapterAlias = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Status = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    OriginalFileName = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    ArtifactFilePath = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    FileSizeBytes = table.Column<long>(type: "bigint", nullable: false),
                    DetectedEncoding = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: false),
                    HasBom = table.Column<bool>(type: "bit", nullable: false),
                    DetectedDelimiter = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: false),
                    TotalRows = table.Column<int>(type: "int", nullable: false),
                    DistinctEntityCount = table.Column<int>(type: "int", nullable: false),
                    HeadersJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    ColumnMappingsJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    CellOverridesJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    TransformsJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    OptionsJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    FileHealthJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    LastValidationJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    DryRunPreviewJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    RequestedByUserId = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    RequestedByUserName = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true),
                    DateCreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    DateUpdatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloDataSyncSessions", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "merchelloDataSyncIssues",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RunId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Severity = table.Column<int>(type: "int", nullable: false),
                    Stage = table.Column<int>(type: "int", nullable: false),
                    Code = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Message = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
                    RowNumber = table.Column<int>(type: "int", nullable: true),
                    EntityKey = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    Field = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    RawValue = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    SuggestedValue = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    AutoFixCode = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    DateCreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloDataSyncIssues", x => x.Id);
                    table.ForeignKey(
                        name: "FK_merchelloDataSyncIssues_merchelloDataSyncRuns_RunId",
                        column: x => x.RunId,
                        principalTable: "merchelloDataSyncRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "merchelloDataSyncRunRecords",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RunId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    EntityKind = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: false),
                    EntityId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Action = table.Column<int>(type: "int", nullable: false),
                    ExternalKey = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    DateCreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloDataSyncRunRecords", x => x.Id);
                    table.ForeignKey(
                        name: "FK_merchelloDataSyncRunRecords_merchelloDataSyncRuns_RunId",
                        column: x => x.RunId,
                        principalTable: "merchelloDataSyncRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDataSyncIssues_RunId",
                table: "merchelloDataSyncIssues",
                column: "RunId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDataSyncIssues_RunId_Code",
                table: "merchelloDataSyncIssues",
                columns: new[] { "RunId", "Code" });

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDataSyncIssues_RunId_Severity",
                table: "merchelloDataSyncIssues",
                columns: new[] { "RunId", "Severity" });

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDataSyncMappingPresets_EntityType_Name",
                table: "merchelloDataSyncMappingPresets",
                columns: new[] { "EntityType", "Name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDataSyncRunRecords_RunId",
                table: "merchelloDataSyncRunRecords",
                column: "RunId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDataSyncRunRecords_RunId_EntityKind",
                table: "merchelloDataSyncRunRecords",
                columns: new[] { "RunId", "EntityKind" });

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDataSyncRuns_DateCreatedUtc",
                table: "merchelloDataSyncRuns",
                column: "DateCreatedUtc");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDataSyncRuns_Direction",
                table: "merchelloDataSyncRuns",
                column: "Direction");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDataSyncRuns_EntityType",
                table: "merchelloDataSyncRuns",
                column: "EntityType");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDataSyncRuns_StartedAtUtc",
                table: "merchelloDataSyncRuns",
                column: "StartedAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDataSyncRuns_Status",
                table: "merchelloDataSyncRuns",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDataSyncSessions_DateCreatedUtc",
                table: "merchelloDataSyncSessions",
                column: "DateCreatedUtc");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDataSyncSessions_EntityType",
                table: "merchelloDataSyncSessions",
                column: "EntityType");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloDataSyncSessions_Status",
                table: "merchelloDataSyncSessions",
                column: "Status");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "merchelloDataSyncIssues");

            migrationBuilder.DropTable(
                name: "merchelloDataSyncMappingPresets");

            migrationBuilder.DropTable(
                name: "merchelloDataSyncRunRecords");

            migrationBuilder.DropTable(
                name: "merchelloDataSyncSessions");

            migrationBuilder.DropTable(
                name: "merchelloDataSyncRuns");

            migrationBuilder.DropColumn(
                name: "ExtendedData",
                table: "merchelloCustomers");

            migrationBuilder.DropColumn(
                name: "Notes",
                table: "merchelloCustomers");

            migrationBuilder.DropColumn(
                name: "Phone",
                table: "merchelloCustomers");

            migrationBuilder.DropColumn(
                name: "TaxExempt",
                table: "merchelloCustomers");
        }
    }
}
