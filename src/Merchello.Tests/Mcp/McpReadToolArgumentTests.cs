using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Tools;
using Merchello.Core.Mcp.Tools.Read;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Mcp;

/// <summary>
/// A filter that a read tool cannot use must give an error. If the tool ignored it, the assistant would present the
/// unfiltered list as the answer.
/// </summary>
public class McpReadToolArgumentTests
{
    /// <summary>
    /// The arguments are checked before a tool uses its services, so the tools need none here.
    /// </summary>
    private static readonly List<IMcpTool> Tools = typeof(SearchOrdersMcpTool).Assembly.GetTypes()
        .Where(t => t is { IsClass: true, IsAbstract: false } && t.Namespace == typeof(SearchOrdersMcpTool).Namespace && t.IsAssignableTo(typeof(IMcpTool)))
        .Select(t => (IMcpTool)RuntimeHelpers.GetUninitializedObject(t))
        .ToList();

    public static TheoryData<string, string> OptionalArguments()
    {
        var data = new TheoryData<string, string>();
        foreach (var tool in Tools)
        {
            var schema = JsonNode.Parse(tool.InputSchemaJson)!.AsObject();
            var required = schema["required"]?.AsArray().Select(n => n!.GetValue<string>()).ToHashSet() ?? [];
            foreach (var (name, definition) in schema["properties"]?.AsObject() ?? [])
            {
                var isPlainText = definition!["type"]!.GetValue<string>() == "string" && definition["enum"] is null && definition["format"] is null;
                if (!required.Contains(name) && !isPlainText)
                {
                    data.Add(tool.Name, name);
                }
            }
        }

        return data;
    }

    public static TheoryData<string> ToolsWithOptionalArguments() =>
        new(OptionalArguments().Select(row => (string)row[0]).Distinct().ToArray());

    [Theory]
    [MemberData(nameof(OptionalArguments))]
    public async Task UnknownValue_IsAnErrorThatNamesTheAllowedValues(string toolName, string argument)
    {
        var tool = Tools.Single(t => t.Name == toolName);

        var error = await GetErrorAsync(tool, new JsonObject { [argument] = "99x" });

        error.GetProperty("error").GetString().ShouldBe("invalid_params");
        var message = error.GetProperty("message").GetString()!;
        message.ShouldContain(argument);
        foreach (var allowed in JsonNode.Parse(tool.InputSchemaJson)!["properties"]![argument]!["enum"]?.AsArray() ?? [])
        {
            message.ShouldContain(allowed!.GetValue<string>());
        }
    }

    [Theory]
    [MemberData(nameof(ToolsWithOptionalArguments))]
    public async Task UnknownArgument_IsAnErrorThatNamesTheKnownOnes(string toolName)
    {
        var tool = Tools.Single(t => t.Name == toolName);
        if (toolName is "list_available_providers" or "list_configured_providers")
        {
            // Their only argument also takes other spellings, so they check just that one.
            return;
        }

        var error = await GetErrorAsync(tool, new JsonObject { ["filterThatDoesNotExist"] = "x" });

        error.GetProperty("message").GetString()!.ShouldContain("Unknown argument 'filterThatDoesNotExist'");
    }

    /// <summary>
    /// Enum.TryParse takes a number for any enum, and a list of names.
    /// </summary>
    [Theory]
    [InlineData("99")]
    [InlineData("1")]
    [InlineData("Active,Paused")]
    public async Task NumberOrListForAStatus_IsAnError(string status)
    {
        foreach (var name in new[] { "search_subscriptions", "search_gift_cards", "search_draft_orders", "list_discounts", "list_upsells", "list_proposals" })
        {
            var error = await GetErrorAsync(Tools.Single(t => t.Name == name), new JsonObject { ["status"] = status });
            error.GetProperty("message").GetString()!.ShouldContain("Unknown status");
        }
    }

    [Theory]
    [InlineData("test_payment_provider")]
    [InlineData("simulate_payment_webhook")]
    public async Task ProviderTest_WithAnAmountOfZeroOrLess_IsAnError(string toolName)
    {
        foreach (var amount in new JsonNode[] { 0, -5, "0" })
        {
            var error = await GetErrorAsync(Tools.Single(t => t.Name == toolName), new JsonObject { ["alias"] = "stripe", ["amount"] = amount.DeepClone() });

            error.GetProperty("error").GetString().ShouldBe("invalid_params");
            error.GetProperty("message").GetString()!.ShouldContain("amount must be greater than 0");
        }
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"status":null,"search":"","customerId":""}""")]
    [InlineData("""{"status":" pastdue ","page":"2","pageSize":5}""")]
    [InlineData("""{"page":2.0,"pageSize":"5.0"}""")]
    [InlineData("""{"customerId":"6f9619ff-8b86-d011-b42d-00c04fc964ff"}""")]
    public void UsableArguments_AreAccepted(string arguments)
    {
        var tool = Tools.Single(t => t.Name == "search_subscriptions");

        McpToolArgumentValidator.Validate(tool, JsonDocument.Parse(arguments).RootElement).ShouldBeNull();
    }

    /// <summary>
    /// Many clients send a whole number as 5.0. The tool must use it, and not fall back to its default.
    /// </summary>
    [Theory]
    [InlineData("5", 5)]
    [InlineData("5.0", 5)]
    [InlineData("\"5.0\"", 5)]
    [InlineData("5e0", 5)]
    [InlineData("500.0", 100)]
    [InlineData("5.5", null)]
    [InlineData("1e30", null)]
    public void WholeNumber_IsUsedHoweverItIsWritten(string pageSize, int? expected)
    {
        var tool = Tools.Single(t => t.Name == "search_subscriptions");
        var arguments = JsonDocument.Parse($$"""{"pageSize":{{pageSize}}}""").RootElement;

        (McpToolArgumentValidator.Validate(tool, arguments) is null).ShouldBe(expected.HasValue);
        McpToolJsonHelper.GetInt(arguments, "pageSize", 20, 1, 100).ShouldBe(expected ?? 20);
    }

    [Theory]
    [InlineData("payments")]
    [InlineData("Fulfillment")]
    [InlineData("exchange_rate")]
    [InlineData(null)]
    public async Task ProviderCategory_TakesOtherSpellings(string? category)
    {
        // Past the check, the tool needs its service, which it does not have here.
        await Should.ThrowAsync<NullReferenceException>(() => GetErrorAsync(
            Tools.Single(t => t.Name == "list_configured_providers"), new JsonObject { ["category"] = category }));
    }

    private static async Task<JsonElement> GetErrorAsync(IMcpTool tool, JsonObject arguments)
    {
        var context = new McpToolExecutionContext
        {
            Auth = new AuthenticatedMcpContext
            {
                CredentialKind = "api_key",
                CredentialId = "1",
                CredentialPrefix = "test",
                UserKey = Guid.NewGuid(),
                UserName = "tester",
                GrantedScopes = new HashSet<string>(),
                EffectiveScopes = new HashSet<string>(),
                EffectivePermissions = new HashSet<string>(),
                AllowWriteProposals = false
            },
            BaseUrl = "https://shop.example.com",
            RequestId = "arguments"
        };
        var result = await tool.ExecuteAsync(context, JsonDocument.Parse(arguments.ToJsonString()).RootElement);
        result.IsError.ShouldBeTrue();
        return JsonSerializer.SerializeToElement(result.Data);
    }
}
