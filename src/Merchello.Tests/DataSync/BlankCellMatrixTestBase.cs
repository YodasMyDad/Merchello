using Merchello.Core.DataSync.Models;
using Merchello.Tests.TestInfrastructure;
using Xunit;

namespace Merchello.Tests.DataSync;

/// <summary>
/// Blanks every column of our own export of one type, in every mode, and compares the whole database. A new column is
/// tested as soon as it is exported. Each type has its own class and database, so that the types run in parallel.
/// </summary>
public abstract class BlankCellMatrixTestBase(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    private protected abstract BlankCellSource Source { get; }

    [Fact]
    public Task WithoutConfirmation_BlankCellsChangeNothing() => CheckAsync(DataSyncUpdateMode.CreateAndUpdate, isConfirmed: false);

    [Fact]
    public Task InPatchMode_BlankCellsChangeNothing() => CheckAsync(DataSyncUpdateMode.PatchNonEmpty, isConfirmed: false);

    [Fact]
    public Task WithConfirmation_BlankCellsChangeWhatThePreviewShows() => CheckAsync(DataSyncUpdateMode.CreateAndUpdate, isConfirmed: true);

    private protected virtual async Task CheckAsync(BlankCellMatrix matrix)
    {
        await matrix.CheckColumnsAsync();
        await matrix.CheckCellsAsync();
    }

    private Task CheckAsync(DataSyncUpdateMode mode, bool isConfirmed) => CheckAsync(new BlankCellMatrix(fixture, Source, mode, isConfirmed));
}
