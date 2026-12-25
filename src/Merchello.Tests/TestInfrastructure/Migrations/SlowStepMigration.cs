using Merchello.Core.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Merchello.Tests.TestInfrastructure.Migrations;

/// <summary>
/// A step that takes three seconds on SQL Server. Only the providers in this folder use it: they look for migrations in the
/// test assembly instead of Merchello's own.
/// </summary>
[DbContext(typeof(MerchelloDbContext))]
[Migration("20200101000000_SlowStep")]
public class SlowStepMigration : Migration
{
    public const string TableName = "SlowStepRuns";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        if (ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer")
        {
            migrationBuilder.Sql("WAITFOR DELAY '00:00:03';");
        }

        migrationBuilder.Sql($"CREATE TABLE {TableName} (Id INT NOT NULL); INSERT INTO {TableName} (Id) VALUES (1);");
    }
}
