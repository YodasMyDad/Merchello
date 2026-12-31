using Merchello.Core.Products.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Products;

/// <summary>
/// On SQL Server, a deletion can lose a deadlock to the deletion of another product or to an import of reviews.
/// </summary>
[Collection("Integration Tests")]
public class ProductDeletionDeadlockTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Fact]
    public async Task ADeletionThatLosesADeadlock_IsDoneAgain()
    {
        fixture.ResetDatabase();
        var data = fixture.CreateDataBuilder();
        var root = data.CreateProductRoot("Boot");
        data.CreateProduct("Boot", root);
        await data.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        var deadlock = new DeadlockOnce("merchelloProductRoots", "DELETE");
        using var scope = fixture.CreateScope();
        var products = ActivatorUtilities.CreateInstance<ProductService>(scope.ServiceProvider, InterceptedScopeProviderFactory.Create(fixture, deadlock));

        var result = await products.DeleteProductRoot(root.Id);

        deadlock.Count.ShouldBe(1);
        result.Messages.ShouldBeEmpty();
        result.ResultObject.ShouldBeTrue();
        await using var db = fixture.CreateDbContext();
        (await db.RootProducts.CountAsync()).ShouldBe(0);
        (await db.Products.CountAsync()).ShouldBe(0);
    }
}
