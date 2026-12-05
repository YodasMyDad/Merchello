using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class AuditSchemaHardening : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "ProviderKey",
                table: "merchelloProviderConfigurations",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "nvarchar(max)");

            migrationBuilder.AlterColumn<DateTime>(
                name: "DateCreated",
                table: "merchelloDownloadLinks",
                type: "datetime2",
                nullable: false,
                oldClrType: typeof(DateTime),
                oldType: "datetime2",
                oldDefaultValueSql: "GETUTCDATE()");

            migrationBuilder.AlterColumn<string>(
                name: "ShippingAddress",
                table: "merchelloBaskets",
                type: "nvarchar(max)",
                nullable: false,
                oldClrType: typeof(string),
                oldType: "nvarchar(500)",
                oldMaxLength: 500);

            migrationBuilder.AlterColumn<string>(
                name: "CurrencySymbol",
                table: "merchelloBaskets",
                type: "nvarchar(10)",
                maxLength: 10,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(3)",
                oldMaxLength: 3,
                oldNullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "BillingAddress",
                table: "merchelloBaskets",
                type: "nvarchar(max)",
                nullable: false,
                oldClrType: typeof(string),
                oldType: "nvarchar(500)",
                oldMaxLength: 500);

            migrationBuilder.Sql(
                """
                DECLARE @DuplicateMap TABLE (
                    DuplicateId uniqueidentifier NOT NULL PRIMARY KEY,
                    KeepId uniqueidentifier NOT NULL
                );

                WITH Ranked AS (
                    SELECT
                        [Id],
                        FIRST_VALUE([Id]) OVER (
                            PARTITION BY [ProviderType], LOWER([ProviderKey])
                            ORDER BY [IsEnabled] DESC, [UpdateDate] DESC, [Id] DESC
                        ) AS [KeepId],
                        ROW_NUMBER() OVER (
                            PARTITION BY [ProviderType], LOWER([ProviderKey])
                            ORDER BY [IsEnabled] DESC, [UpdateDate] DESC, [Id] DESC
                        ) AS [RowNum]
                    FROM [merchelloProviderConfigurations]
                )
                INSERT INTO @DuplicateMap ([DuplicateId], [KeepId])
                SELECT [Id], [KeepId]
                FROM Ranked
                WHERE [RowNum] > 1;

                IF EXISTS (SELECT 1 FROM @DuplicateMap)
                BEGIN
                    UPDATE o
                    SET o.[FulfilmentProviderConfigurationId] = d.[KeepId]
                    FROM [merchelloOrders] o
                    INNER JOIN @DuplicateMap d ON o.[FulfilmentProviderConfigurationId] = d.[DuplicateId];

                    UPDATE s
                    SET s.[DefaultFulfilmentProviderConfigurationId] = d.[KeepId]
                    FROM [merchelloSuppliers] s
                    INNER JOIN @DuplicateMap d ON s.[DefaultFulfilmentProviderConfigurationId] = d.[DuplicateId];

                    UPDATE w
                    SET w.[FulfilmentProviderConfigurationId] = d.[KeepId]
                    FROM [merchelloWarehouses] w
                    INNER JOIN @DuplicateMap d ON w.[FulfilmentProviderConfigurationId] = d.[DuplicateId];

                    UPDATE l
                    SET l.[ProviderConfigurationId] = d.[KeepId]
                    FROM [merchelloFulfilmentSyncLogs] l
                    INNER JOIN @DuplicateMap d ON l.[ProviderConfigurationId] = d.[DuplicateId];

                    WITH DeduplicatedWebhooks AS (
                        SELECT
                            wl.[Id],
                            ROW_NUMBER() OVER (
                                PARTITION BY COALESCE(d.[KeepId], wl.[ProviderConfigurationId]), wl.[MessageId]
                                ORDER BY CASE WHEN d.[DuplicateId] IS NULL THEN 0 ELSE 1 END, wl.[Id]
                            ) AS [RowNum]
                        FROM [merchelloFulfilmentWebhookLogs] wl
                        LEFT JOIN @DuplicateMap d ON wl.[ProviderConfigurationId] = d.[DuplicateId]
                    )
                    DELETE wl
                    FROM [merchelloFulfilmentWebhookLogs] wl
                    INNER JOIN DeduplicatedWebhooks dw ON wl.[Id] = dw.[Id]
                    WHERE dw.[RowNum] > 1;

                    UPDATE wl
                    SET wl.[ProviderConfigurationId] = d.[KeepId]
                    FROM [merchelloFulfilmentWebhookLogs] wl
                    INNER JOIN @DuplicateMap d ON wl.[ProviderConfigurationId] = d.[DuplicateId];

                    DELETE pc
                    FROM [merchelloProviderConfigurations] pc
                    INNER JOIN @DuplicateMap d ON pc.[Id] = d.[DuplicateId];
                END
                """);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProviderConfigurations_ProviderType_ProviderKey",
                table: "merchelloProviderConfigurations",
                columns: new[] { "ProviderType", "ProviderKey" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_merchelloProviderConfigurations_ProviderType_ProviderKey",
                table: "merchelloProviderConfigurations");

            migrationBuilder.AlterColumn<string>(
                name: "ProviderKey",
                table: "merchelloProviderConfigurations",
                type: "nvarchar(max)",
                nullable: false,
                oldClrType: typeof(string),
                oldType: "nvarchar(100)",
                oldMaxLength: 100);

            migrationBuilder.AlterColumn<DateTime>(
                name: "DateCreated",
                table: "merchelloDownloadLinks",
                type: "datetime2",
                nullable: false,
                defaultValueSql: "GETUTCDATE()",
                oldClrType: typeof(DateTime),
                oldType: "datetime2");

            migrationBuilder.AlterColumn<string>(
                name: "ShippingAddress",
                table: "merchelloBaskets",
                type: "nvarchar(500)",
                maxLength: 500,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "nvarchar(max)");

            migrationBuilder.AlterColumn<string>(
                name: "CurrencySymbol",
                table: "merchelloBaskets",
                type: "nvarchar(3)",
                maxLength: 3,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(10)",
                oldMaxLength: 10,
                oldNullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "BillingAddress",
                table: "merchelloBaskets",
                type: "nvarchar(500)",
                maxLength: 500,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "nvarchar(max)");
        }
    }
}
