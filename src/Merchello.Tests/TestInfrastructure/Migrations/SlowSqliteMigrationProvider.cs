using Merchello.Core.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Configuration.Models;

namespace Merchello.Tests.TestInfrastructure.Migrations;

/// <summary>The real SQLite provider with <see cref="SlowStepMigration"/> as its only migration.</summary>
public sealed class SlowSqliteMigrationProvider(
    IOptionsMonitor<ConnectionStrings> connectionStrings,
    TimeSpan migrationTimeout)
    : SqliteMigrationProvider(
        connectionStrings,
        NullLogger<SqliteMigrationProvider>.Instance,
        TimeSpan.FromMinutes(2),
        TimeSpan.FromSeconds(1),
        TimeSpan.FromMilliseconds(50),
        migrationTimeout);
