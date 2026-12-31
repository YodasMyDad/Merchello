using Merchello.Core.DataSync.Models;
using Merchello.Tests.TestInfrastructure;

namespace Merchello.Tests.DataSync;

/// <summary>
/// The records that a <see cref="BlankCellMatrix"/> exports.
/// </summary>
/// <param name="KeyColumn">The column that tells which rows belong to one record.</param>
/// <param name="SeedAsync">Resets the database and adds the records, with this many copies of those that have many rows.</param>
/// <param name="Copies">How many copies to ask for when single cells are checked.</param>
internal sealed record BlankCellSource(DataSyncEntityType Type, string KeyColumn, Func<ServiceTestFixture, int, Task> SeedAsync, int Copies = 1);
