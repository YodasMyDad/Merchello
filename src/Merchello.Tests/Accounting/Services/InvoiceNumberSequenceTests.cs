using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Accounting.Services;

/// <summary>The next order number, in a shop that also has numbers of another form with the same prefix.</summary>
[Collection("Integration Tests")]
public class InvoiceNumberSequenceTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public InvoiceNumberSequenceTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    /// <summary>Orders that were imported, or made before the template was changed, can have more leading zeros.</summary>
    [Fact]
    public async Task ManyNumbersWithMoreLeadingZeros_DoNotStopTheSequence()
    {
        await SeedAsync(Enumerable.Range(1, 60).Select(n => $"INV-{n:D6}"));

        (await TakeNextAsync()).ShouldBe("INV-0061");
        (await TakeNextAsync()).ShouldBe("INV-0062");
        (await TakeNextAsync()).ShouldBe("INV-0063");
    }

    [Fact]
    public async Task ManyNumbersThatAreNotNumeric_DoNotStopTheSequence()
    {
        await SeedAsync(Enumerable.Range(1, 300).Select(n => $"INV-WEB-{n:D6}"));

        (await TakeNextAsync()).ShouldBe("INV-0001");
        (await TakeNextAsync()).ShouldBe("INV-0002");
    }

    [Fact]
    public async Task ManyNumbersFromAnEarlierTemplate_DoNotStopTheSequence()
    {
        await SeedAsync(Enumerable.Range(1, 60).Select(n => $"INV-{n:D8}-UK"));

        (await TakeNextAsync("{Prefix}{Seq:D5}-UK")).ShouldBe("INV-00061-UK");
        (await TakeNextAsync("{Prefix}{Seq:D5}-UK")).ShouldBe("INV-00062-UK");
    }

    /// <summary>The first number with one digit more than the others.</summary>
    [Fact]
    public async Task TheSequenceGoesOnPastTheLastNumberOfItsLength()
    {
        await SeedAsync([.. Enumerable.Range(1, 60).Select(n => $"INV-WEB-{n:D6}"), "INV-9998"]);

        (await TakeNextAsync()).ShouldBe("INV-9999");
        (await TakeNextAsync()).ShouldBe("INV-10000");
        (await TakeNextAsync()).ShouldBe("INV-10001");
    }

    [Fact]
    public async Task NumbersWithAThousandsSeparator_AreReadBack()
    {
        await SeedAsync(["INV-998", "INV-999", .. Enumerable.Range(1000, 400).Select(n => FormattableString.Invariant($"INV-{n:N0}"))]);

        (await TakeNextAsync("{Prefix}{Seq:N0}")).ShouldBe("INV-1,400");
        (await TakeNextAsync("{Prefix}{Seq:N0}")).ShouldBe("INV-1,401");
    }

    /// <summary>Saving the order then fails with a clear message, instead of a search that never ends.</summary>
    [Fact]
    public async Task ATemplateThatGivesTheSameTextForEveryNumber_StillGivesAnAnswer()
    {
        await SeedAsync(["INV-abc"]);

        (await NextAsync("{Prefix}{Seq:abc}")).ShouldBe("INV-abc");
    }

    private async Task<string> NextAsync(string? template)
    {
        await using var db = _fixture.CreateDbContext();
        return await new SequentialInvoiceNumberGenerator().GenerateNextAsync(
            db, new InvoiceNumberGenerationContext { Prefix = "INV-", Template = template, UtcNow = DateTime.UtcNow });
    }

    private async Task<string> TakeNextAsync(string? template = null)
    {
        var number = await NextAsync(template);
        await using var db = _fixture.CreateDbContext();
        db.Invoices.Any(i => i.InvoiceNumber == number).ShouldBeFalse($"{number} is taken");
        await SeedAsync([number]);
        return number;
    }

    private async Task SeedAsync(IEnumerable<string> numbers)
    {
        var data = _fixture.CreateDataBuilder();
        foreach (var number in numbers)
        {
            data.CreateInvoice().InvoiceNumber = number;
        }

        await data.SaveChangesAsync();
    }
}
