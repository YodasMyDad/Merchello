using Merchello.Authorization.Services.Interfaces;
using Merchello.Controllers;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Security;
using Xunit;

namespace Merchello.Tests.DataSync;

/// <summary>
/// An import does what staff checked on the screen, also when a colleague or an AI assistant works on the same session.
/// </summary>
[Collection("Integration Tests")]
public class ReviewedSessionTests : IClassFixture<ServiceTestFixture>
{
    private const string Csv = "Handle,Title,Variant SKU,Variant Price,My notes\nmug,Mug,MUG,12,Blue\n";

    private readonly ServiceTestFixture _fixture;
    private readonly DataSyncTestRunner _runner;
    private readonly IDataSyncService _service;

    public ReviewedSessionTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _runner = new DataSyncTestRunner(fixture);
        _service = fixture.GetService<IDataSyncService>();
    }

    public static TheoryData<string> Changes => ["cell", "option", "mapping", "auto-fix"];

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task ASessionThatChangedAfterItWasChecked_IsNotImported(string change)
    {
        await SeedAsync();
        var seen = await _runner.PreviewAsync(DataSyncEntityType.Products, Csv);
        await ChangeAsync(seen, change);

        var answer = await CommitAsync(seen.Id, seen.Fingerprint);

        answer.ShouldBeOfType<ConflictObjectResult>().Value.ShouldBeOfType<string>().ShouldContain("changed");
        var now = (await _service.GetSessionAsync(seen.Id))!;
        now.Status.ShouldBe(DataSyncSessionStatus.Validated);
        (await _service.TryProcessNextQueuedRunAsync()).ShouldBeFalse();
        (await PriceAsync()).ShouldBe(10m);

        // The page loads the session again, and then the same click starts the import
        (await CommitAsync(seen.Id, now.Fingerprint)).ShouldBeOfType<OkObjectResult>();
        (await _service.TryProcessNextQueuedRunAsync()).ShouldBeTrue();
        (await PriceAsync()).ShouldBe(change == "cell" ? 1m : 12m);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // Other callers of the API do not send it
    public async Task ASessionThatIsStillTheSame_IsImported(bool isFingerprintSent)
    {
        await SeedAsync();
        var seen = await _runner.PreviewAsync(DataSyncEntityType.Products, Csv);
        var readAgain = (await _service.GetSessionAsync(seen.Id))!;
        readAgain.Fingerprint.ShouldBe(seen.Fingerprint);
        readAgain.Fingerprint.ShouldNotBeEmpty();

        (await CommitAsync(seen.Id, isFingerprintSent ? seen.Fingerprint : null)).ShouldBeOfType<OkObjectResult>();

        (await _service.TryProcessNextQueuedRunAsync()).ShouldBeTrue();
        (await PriceAsync()).ShouldBe(12m);
    }

    [Fact]
    public async Task AChangeWhileTheImportStarts_IsNoticedToo()
    {
        await SeedAsync();
        var seen = await _runner.PreviewAsync(DataSyncEntityType.Products, Csv);
        var isChanged = false;
        var service = ActivatorUtilities.CreateInstance<DataSyncService>(
            _fixture.ServiceProvider,
            new HookedArtifactService(_fixture.GetService<IDataSyncArtifactService>(), async open =>
            {
                if (!isChanged)
                {
                    isChanged = true;
                    await ChangeAsync(seen, "cell");
                }

                return await open();
            }));

        var result = await service.CommitSessionAsync(
            new CommitDataSyncSessionParameters { SessionId = seen.Id, SessionFingerprint = seen.Fingerprint });

        isChanged.ShouldBeTrue();
        result.Success.ShouldBeFalse();
        (await _service.GetSessionAsync(seen.Id))!.Status.ShouldBe(DataSyncSessionStatus.Validated);
        await using var db = _fixture.CreateDbContext();
        (await db.DataSyncRuns.CountAsync()).ShouldBe(0);
    }

    /// <summary>
    /// Whoever sets only an option, such as an AI assistant that picks the warehouse, does not know the mapping.
    /// </summary>
    [Fact]
    public async Task ChangingOnlyAnOption_KeepsTheMappingMadeByHand()
    {
        await SeedAsync();
        var session = await _runner.PreviewAsync(DataSyncEntityType.Products, Csv);
        var mappings = session.ColumnMappings;
        mappings.Single(m => m.SourceHeader == "My notes").TargetField = "Vendor";
        mappings.Single(m => m.SourceHeader == "Title").TargetField = null;
        (await _service.UpdateSessionAsync(session.Id, new UpdateDataSyncSessionDto { ColumnMappings = mappings })).Success.ShouldBeTrue();

        session.Options.DefaultWarehouseId = Guid.NewGuid();
        var updated = await _service.UpdateSessionAsync(session.Id, new UpdateDataSyncSessionDto
        {
            EntityType = session.EntityType,
            SourceAdapterAlias = session.SourceAdapterAlias.ToUpperInvariant(),
            Options = session.Options
        });

        updated.ResultObject!.Options.DefaultWarehouseId.ShouldBe(session.Options.DefaultWarehouseId);
        Target(updated.ResultObject, "My notes").ShouldBe("Vendor");
        Target(updated.ResultObject, "Title").ShouldBeNull();
    }

    [Fact]
    public async Task AnotherKindOfData_IsMappedAgain()
    {
        var session = await _runner.PreviewAsync(DataSyncEntityType.Products, Csv);

        var updated = await _service.UpdateSessionAsync(session.Id, new UpdateDataSyncSessionDto { EntityType = DataSyncEntityType.Inventory });

        updated.ResultObject!.EntityType.ShouldBe(DataSyncEntityType.Inventory);
        updated.ResultObject.ColumnMappings.Where(m => m.TargetField != null)
            .ShouldAllBe(m => updated.ResultObject.TargetFields.Any(f => f.Key == m.TargetField));
    }

    private static string? Target(DataSyncSessionDto session, string header) =>
        session.ColumnMappings.Single(m => m.SourceHeader == header).TargetField;

    private async Task ChangeAsync(DataSyncSessionDto session, string change)
    {
        var result = change switch
        {
            "cell" => await _service.PatchSessionCellsAsync(session.Id, new PatchDataSyncCellsDto
            {
                Overrides = [new DataSyncCellOverrideDto { RowNumber = 2, ColumnName = "Variant Price", Value = "1" }]
            }),
            "option" => await _service.UpdateSessionAsync(session.Id, new UpdateDataSyncSessionDto
            {
                Options = new DataSyncImportOptionsDto { NormalizeOptionValues = !session.Options.NormalizeOptionValues }
            }),
            "mapping" => await _service.UpdateSessionAsync(session.Id, new UpdateDataSyncSessionDto
            {
                ColumnMappings = [.. session.ColumnMappings.Where(m => m.SourceHeader != "Title")]
            }),
            _ => await _service.ApplyAutoFixAsync(session.Id, DataSyncAutoFixCodes.LocalizeBodyHtmlImages)
        };
        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
    }

    private Task<IActionResult> CommitAsync(Guid sessionId, string? fingerprint)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        var permissions = new Mock<IMerchelloCurrentUserPermissionService>();
        permissions.Setup(x => x.HasPermission(It.IsAny<string>())).Returns(true);
        var controller = new DataSyncApiController(_service, Mock.Of<IBackOfficeSecurityAccessor>(), permissions.Object);
        return controller.CommitSession(sessionId, new CommitDataSyncSessionDto { SessionFingerprint = fingerprint });
    }

    private async Task<decimal> PriceAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return (await db.Products.AsNoTracking().SingleAsync()).Price;
    }

    private async Task SeedAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        builder.CreateWarehouse("Main");
        var root = builder.CreateProductRoot("Mug");
        root.RootUrl = "mug";
        builder.CreateProduct("MUG", root, price: 10m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }
}
