using System.Text.RegularExpressions;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Shared;

/// <summary>
/// The backoffice has its own copy of the enums it sends and receives. A value that differs makes a choice of staff mean
/// something else on the server, without an error.
/// </summary>
public partial class ClientEnumContractTests
{
    [Fact]
    public void EveryEnumOfTheBackoffice_HasTheValuesOfTheServer()
    {
        var serverEnums = new[] { typeof(Constants).Assembly, typeof(MerchelloApiControllerBase).Assembly }
            .SelectMany(a => a.GetTypes())
            .Where(t => t.IsEnum)
            .ToLookup(t => t.Name);
        var clientMembers = Directory
            .EnumerateFiles(Path.Combine(RepositoryRoot.Path, "src", "Merchello", "Client", "src"), "*.types.ts", SearchOption.AllDirectories)
            .SelectMany(file => EnumPattern().Matches(File.ReadAllText(file)))
            .SelectMany(e => MemberPattern().Matches(e.Groups["body"].Value).Select(m => (
                Enum: e.Groups["name"].Value,
                Name: m.Groups["name"].Value,
                Value: m.Groups["value"].Value)))
            .ToList();

        clientMembers.Count.ShouldBeGreaterThan(200);
        clientMembers
            .Where(m => !serverEnums[m.Enum].Any(server => IsSame(server, m.Name, m.Value)))
            .Select(m => $"{m.Enum}.{m.Name} = {m.Value}")
            .ShouldBeEmpty();
    }

    // The client writes the number, or the name in quotes where the server sends names
    private static bool IsSame(Type server, string name, string value) =>
        Enum.TryParse(server, name, out var serverValue) &&
        (value.Trim('"') == name || value == Convert.ToInt64(serverValue).ToString());

    [GeneratedRegex(@"export\s+enum\s+(?<name>\w+)\s*\{(?<body>[^}]*)\}")]
    private static partial Regex EnumPattern();

    [GeneratedRegex(@"^\s*(?<name>\w+)\s*=\s*(?<value>-?\d+|""[^""]*"")", RegexOptions.Multiline)]
    private static partial Regex MemberPattern();
}
