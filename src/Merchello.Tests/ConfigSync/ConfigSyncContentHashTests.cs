using System.Globalization;
using System.Text.Json;
using Merchello.Core.ConfigSync.Services;
using Shouldly;
using Xunit;

namespace Merchello.Tests.ConfigSync;

public class ConfigSyncContentHashTests
{
    private const string Original =
        """{"schemaVersion":"1.0","exportedAtUtc":"2026-01-02T03:04:05Z","storeKey":"uk","rate":20.5,"active":true,"tags":["a","b"],"nested":{"name":"Café","note":"line 1\r\nline 2"}}""";

    /// <summary>
    /// Files on disk hold this hash. If this test fails, existing exports are refused: do not change the expected value.
    /// </summary>
    [Fact]
    public void Compute_KeepsTheSameValueForever() =>
        Compute(Original).ShouldBe("4c1266eb16af4baabce34c9c07cf21b85041a5479b473c3faf6832660cff0742");

    [Theory]
    [InlineData("other property order", """{"nested":{"note":"line 1\r\nline 2","name":"Café"},"tags":["a","b"],"active":true,"rate":20.5,"storeKey":"uk","exportedAtUtc":"2026-01-02T03:04:05Z","schemaVersion":"1.0"}""")]
    [InlineData("other export time", """{"schemaVersion":"1.0","exportedAtUtc":"2027-12-31T00:00:00+02:00","storeKey":"uk","rate":20.5,"active":true,"tags":["a","b"],"nested":{"name":"Café","note":"line 1\r\nline 2"}}""")]
    [InlineData("other decimal scale", """{"schemaVersion":"1.0","exportedAtUtc":"2026-01-02T03:04:05Z","storeKey":"uk","rate":20.5000,"active":true,"tags":["a","b"],"nested":{"name":"Café","note":"line 1\r\nline 2"}}""")]
    [InlineData("new property without a value", """{"schemaVersion":"1.0","exportedAtUtc":"2026-01-02T03:04:05Z","storeKey":"uk","rate":20.5,"active":true,"tags":["a","b"],"nested":{"name":"Café","note":"line 1\r\nline 2","added":null},"added":null}""")]
    [InlineData("escaped characters", """{"schemaVersion":"1.0","exportedAtUtc":"2026-01-02T03:04:05Z","storeKey":"\u0075k","rate":20.5,"active":true,"tags":["a","b"],"nested":{"name":"Caf\u00E9","note":"line 1\r\nline 2"}}""")]
    public void Compute_IgnoresHowTheContentIsWritten(string difference, string json) =>
        Compute(json).ShouldBe(Compute(Original), difference);

    [Theory]
    [InlineData("\n", ' ', 2)]
    [InlineData("\r\n", ' ', 4)]
    [InlineData("\n", '\t', 1)]
    public void Compute_IgnoresLineEndingsAndIndentation(string newLine, char indentCharacter, int indentSize)
    {
        var options = new JsonSerializerOptions { WriteIndented = true, NewLine = newLine, IndentCharacter = indentCharacter, IndentSize = indentSize };

        Compute(JsonSerializer.Serialize(JsonDocument.Parse(Original).RootElement, options)).ShouldBe(Compute(Original));
    }

    [Theory]
    [InlineData("\"uk\"", "\"UK\"")]
    [InlineData("\"uk\"", "\"uk \"")]
    [InlineData("20.5", "20.51")]
    [InlineData("20.5", "205")]
    [InlineData("20.5", "-20.5")]
    [InlineData("20.5", "\"20.5\"")]
    [InlineData("20.5", "null")]
    [InlineData("true", "false")]
    [InlineData("[\"a\",\"b\"]", "[\"b\",\"a\"]")]
    [InlineData("[\"a\",\"b\"]", "[\"a\"]")]
    [InlineData("[\"a\",\"b\"]", "[\"a\",\"b\",null]")]
    [InlineData("\"active\":true,", "")]
    [InlineData("\"active\":true,", "\"active\":true,\"active\":false,")]
    [InlineData("\"active\":true,", "\"active\":true,\"added\":0,")]
    [InlineData("line 1\\r\\nline 2", "line 1\\nline 2")]
    [InlineData("\"schemaVersion\":\"1.0\"", "\"schemaVersion\":\"2.0\"")]
    [InlineData("\"name\":\"Café\"", "\"name\":\"Café\",\"exportedAtUtc\":\"2026-01-02T03:04:05Z\"")]
    public void Compute_ChangesWithTheContent(string from, string to)
    {
        var changed = Original.Replace(from, to);

        changed.ShouldNotBe(Original);
        Compute(changed).ShouldNotBe(Compute(Original));
    }

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("de-DE")]
    [InlineData("ar-SA")]
    [InlineData("da-DK")]
    public void Compute_IsTheSameInEveryCulture(string culture)
    {
        var expected = Compute(Original);
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo(culture);
            Compute(Original).ShouldBe(expected);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void MatchesText_AcceptsOtherLineEndingsButNoOtherChange()
    {
        const string windows = "{\r\n  \"a\": 1\r\n}";
        const string unix = "{\n  \"a\": 1\n}";

        foreach (var hash in new[] { ConfigSyncContentHash.ComputeFromText(windows), ConfigSyncContentHash.ComputeFromText(unix) })
        {
            ConfigSyncContentHash.MatchesText(windows, hash).ShouldBeTrue();
            ConfigSyncContentHash.MatchesText(unix, hash).ShouldBeTrue();
            ConfigSyncContentHash.MatchesText("{\r\n  \"a\": 1\n}", hash).ShouldBeTrue();
            ConfigSyncContentHash.MatchesText("{\n \"a\": 1\n}", hash).ShouldBeFalse();
            ConfigSyncContentHash.MatchesText("{\n  \"a\": 2\n}", hash).ShouldBeFalse();
        }

        ConfigSyncContentHash.MatchesText(unix, string.Empty).ShouldBeFalse();
    }

    private static string Compute(string json)
    {
        using var document = JsonDocument.Parse(json);
        return ConfigSyncContentHash.Compute(document.RootElement);
    }
}
