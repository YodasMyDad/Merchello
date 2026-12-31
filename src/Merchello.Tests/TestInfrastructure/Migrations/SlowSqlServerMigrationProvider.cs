using Merchello.Core.SqlServer;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Configuration.Models;

namespace Merchello.Tests.TestInfrastructure.Migrations;

/// <summary>The real SQL Server provider with <see cref="SlowStepMigration"/> as its only migration.</summary>
public sealed class SlowSqlServerMigrationProvider : SqlServerMigrationProvider
{
    public SlowSqlServerMigrationProvider(IOptionsMonitor<ConnectionStrings> connectionStrings)
        : base(connectionStrings)
    {
    }

    public SlowSqlServerMigrationProvider(IOptionsMonitor<ConnectionStrings> connectionStrings, TimeSpan migrationTimeout)
        : base(connectionStrings, null, migrationTimeout)
    {
    }
}
