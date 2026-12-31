using Merchello.Tests.TestInfrastructure;
using Merchello.Tests.TestInfrastructure.Databases;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.SqlServer;

/// <summary>The reset between two tests removes every row and leaves the schema alone.</summary>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", SqlServerTestCollection.Category)]
public class SqlServerResetTests(SqlServerFixture fixture)
{
    [SqlServerFact]
    public async Task Reset_DoesNotChangeTheSchema_SoQueryPlansStayValid()
    {
        var services = fixture.ResetServices();
        var data = services.CreateDataBuilder();
        data.CreateProduct();
        await data.SaveChangesAsync();
        await using var db = services.CreateDbContext();
        const string lastChange = "SELECT MAX(modify_date) AS [Value] FROM sys.objects WHERE is_ms_shipped = 0";
        var before = await db.Database.SqlQueryRaw<DateTime>(lastChange).SingleAsync();

        services.ResetDatabase();

        (await db.Database.SqlQueryRaw<DateTime>(lastChange).SingleAsync()).ShouldBe(before);
        (await db.RootProducts.CountAsync()).ShouldBe(0);
        (await db.Products.CountAsync()).ShouldBe(0);
    }

    [SqlServerFact]
    public void Reset_EmptiesTablesThatReferToThemselvesAndToEachOther()
    {
        using var database = new SqlServerTestDatabase(migrate: false);
        using var db = database.CreateDbContext();
        db.Database.ExecuteSqlRaw(
            """
            CREATE TABLE Parent (Id int PRIMARY KEY);
            CREATE TABLE Tree (Id int IDENTITY PRIMARY KEY, ParentId int NULL REFERENCES Tree (Id), OwnerId int NOT NULL REFERENCES Parent (Id));
            CREATE TABLE Egg (Id int PRIMARY KEY, ChickenId int NOT NULL);
            CREATE TABLE Chicken (Id int PRIMARY KEY, EggId int NULL REFERENCES Egg (Id), OwnerId int NOT NULL REFERENCES Parent (Id));
            INSERT Parent VALUES (1);
            INSERT Tree (ParentId, OwnerId) VALUES (NULL, 1), (1, 1), (2, 1);
            INSERT Egg VALUES (1, 1);
            INSERT Chicken VALUES (1, 1, 1);
            ALTER TABLE Egg ADD CONSTRAINT FK_Egg_Chicken FOREIGN KEY (ChickenId) REFERENCES Chicken (Id);
            """);

        new SqlServerRowCleaner(db, ["Parent", "Tree", "Egg", "Chicken"]).DeleteAllRows(db);

        Count("SELECT (SELECT COUNT(*) FROM Parent) + (SELECT COUNT(*) FROM Tree) + (SELECT COUNT(*) FROM Egg) + (SELECT COUNT(*) FROM Chicken) AS [Value]").ShouldBe(0);
        Count("SELECT COUNT(*) AS [Value] FROM sys.foreign_keys WHERE is_disabled = 1 OR is_not_trusted = 1").ShouldBe(0);
        Count("SELECT CONVERT(int, IDENT_CURRENT('Tree')) AS [Value]").ShouldBe(3, "identity values go on, as they always did");

        int Count(string sql) => db.Database.SqlQueryRaw<int>(sql).AsEnumerable().Single();
    }

    [SqlServerFact]
    public void Reset_ThatLeavesARow_Fails()
    {
        using var database = new SqlServerTestDatabase(migrate: false);
        using var db = database.CreateDbContext();
        db.Database.ExecuteSqlRaw("CREATE TABLE Kept (Id int PRIMARY KEY); INSERT Kept VALUES (1);");
        db.Database.ExecuteSqlRaw("CREATE TRIGGER KeepRows ON Kept INSTEAD OF DELETE AS RETURN;");

        Should.Throw<InvalidOperationException>(() => new SqlServerRowCleaner(db, ["Kept"]).DeleteAllRows(db))
            .Message.ShouldContain("Kept");
    }
}
