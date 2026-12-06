using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AuditSchemaHardening : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<DateTime>(
                name: "DateCreated",
                table: "merchelloDownloadLinks",
                type: "TEXT",
                nullable: false,
                oldClrType: typeof(DateTime),
                oldType: "TEXT",
                oldDefaultValueSql: "GETUTCDATE()");

            migrationBuilder.Sql(
                """
                CREATE TEMP TABLE _tmp_provider_dup_map AS
                WITH Ranked AS (
                    SELECT
                        Id,
                        FIRST_VALUE(Id) OVER (
                            PARTITION BY ProviderType, LOWER(ProviderKey)
                            ORDER BY IsEnabled DESC, UpdateDate DESC, Id DESC
                        ) AS KeepId,
                        ROW_NUMBER() OVER (
                            PARTITION BY ProviderType, LOWER(ProviderKey)
                            ORDER BY IsEnabled DESC, UpdateDate DESC, Id DESC
                        ) AS RowNum
                    FROM merchelloProviderConfigurations
                )
                SELECT Id AS DuplicateId, KeepId
                FROM Ranked
                WHERE RowNum > 1;

                UPDATE merchelloOrders
                SET FulfilmentProviderConfigurationId = (
                    SELECT KeepId FROM _tmp_provider_dup_map WHERE DuplicateId = merchelloOrders.FulfilmentProviderConfigurationId
                )
                WHERE FulfilmentProviderConfigurationId IN (SELECT DuplicateId FROM _tmp_provider_dup_map);

                UPDATE merchelloSuppliers
                SET DefaultFulfilmentProviderConfigurationId = (
                    SELECT KeepId FROM _tmp_provider_dup_map WHERE DuplicateId = merchelloSuppliers.DefaultFulfilmentProviderConfigurationId
                )
                WHERE DefaultFulfilmentProviderConfigurationId IN (SELECT DuplicateId FROM _tmp_provider_dup_map);

                UPDATE merchelloWarehouses
                SET FulfilmentProviderConfigurationId = (
                    SELECT KeepId FROM _tmp_provider_dup_map WHERE DuplicateId = merchelloWarehouses.FulfilmentProviderConfigurationId
                )
                WHERE FulfilmentProviderConfigurationId IN (SELECT DuplicateId FROM _tmp_provider_dup_map);

                UPDATE merchelloFulfilmentSyncLogs
                SET ProviderConfigurationId = (
                    SELECT KeepId FROM _tmp_provider_dup_map WHERE DuplicateId = merchelloFulfilmentSyncLogs.ProviderConfigurationId
                )
                WHERE ProviderConfigurationId IN (SELECT DuplicateId FROM _tmp_provider_dup_map);

                DELETE FROM merchelloFulfilmentWebhookLogs
                WHERE Id IN (
                    SELECT Id FROM (
                        SELECT
                            wl.Id,
                            ROW_NUMBER() OVER (
                                PARTITION BY COALESCE(d.KeepId, wl.ProviderConfigurationId), wl.MessageId
                                ORDER BY CASE WHEN d.DuplicateId IS NULL THEN 0 ELSE 1 END, wl.Id
                            ) AS RowNum
                        FROM merchelloFulfilmentWebhookLogs wl
                        LEFT JOIN _tmp_provider_dup_map d ON wl.ProviderConfigurationId = d.DuplicateId
                    )
                    WHERE RowNum > 1
                );

                UPDATE merchelloFulfilmentWebhookLogs
                SET ProviderConfigurationId = (
                    SELECT KeepId FROM _tmp_provider_dup_map WHERE DuplicateId = merchelloFulfilmentWebhookLogs.ProviderConfigurationId
                )
                WHERE ProviderConfigurationId IN (SELECT DuplicateId FROM _tmp_provider_dup_map);

                DELETE FROM merchelloProviderConfigurations
                WHERE Id IN (SELECT DuplicateId FROM _tmp_provider_dup_map);

                DROP TABLE _tmp_provider_dup_map;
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

            migrationBuilder.AlterColumn<DateTime>(
                name: "DateCreated",
                table: "merchelloDownloadLinks",
                type: "TEXT",
                nullable: false,
                defaultValueSql: "GETUTCDATE()",
                oldClrType: typeof(DateTime),
                oldType: "TEXT");
        }
    }
}
