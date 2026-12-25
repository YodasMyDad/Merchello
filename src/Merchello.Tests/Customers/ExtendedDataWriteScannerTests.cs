using Shouldly;
using Xunit;

namespace Merchello.Tests.Customers;

/// <summary>
/// The check for new ExtendedData keys is only worth something if it sees every usual way to write one.
/// </summary>
public class ExtendedDataWriteScannerTests
{
    [Theory]
    [InlineData("""invoice.ExtendedData["Direct"] = 1;""", "Direct")]
    [InlineData("""invoice.ExtendedData[Keys.Constant] = 1;""", "FromConstant")]
    [InlineData("""invoice.ExtendedData.TryAdd("Added", 1);""", "Added")]
    [InlineData("""invoice.ExtendedData = new Dictionary<string, object> { ["Initial"] = 1 };""", "Initial")]
    [InlineData("""var data = new Dictionary<string, object>(); data["Variable"] = 1; invoice.ExtendedData = data;""", "Variable")]
    [InlineData("""Set(invoice, "Helper");""", "Helper")]
    [InlineData("""Outer(invoice, "TwoHelpers");""", "TwoHelpers")]
    public void KnownKey_IsFound(string code, string key) =>
        Scan(code).ShouldContain(w => w.Key == key && w.IsConstantKey);

    [Fact]
    public void KeyThatIsNotKnown_IsReported() =>
        Scan("""invoice.ExtendedData[DateTime.UtcNow.ToString()] = 1;""")
            .ShouldContain(w => w.Key == "DateTime.UtcNow.ToString()" && !w.IsConstantKey);

    [Fact]
    public void OtherDictionary_IsNotReported() =>
        Scan("""var headers = new Dictionary<string, object>(); headers["Header"] = 1;""").ShouldNotContain(w => w.Key == "Header");

    private static IReadOnlyList<ExtendedDataWrite> Scan(string code) => ExtendedDataWriteScanner.Scan(
    [
        ("Subject.cs", $$"""
            public class Invoice { public Dictionary<string, object> ExtendedData { get; set; } = []; }
            public static class Keys { public const string Constant = "FromConstant"; }
            public class Subject
            {
                public void Run(Invoice invoice) { {{code}} }
                private void Outer(Invoice invoice, string name) => Set(invoice, name);
                private void Set(Invoice invoice, string alias)
                {
                    var key = alias?.Trim();
                    invoice.ExtendedData[key] = 1;
                }
            }
            """)
    ]);
}
