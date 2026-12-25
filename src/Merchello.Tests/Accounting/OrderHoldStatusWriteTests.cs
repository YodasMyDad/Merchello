using System.Text.RegularExpressions;
using Merchello.Core.Accounting.Services;
using Merchello.Tests.Customers;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Accounting;

/// <summary>
/// A hold blocks downloads, so whatever ends one must give the links their time back.
/// <see cref="OrderHoldState.SetStatusAsync"/> does that, and <see cref="OrderHoldState.SetStatus"/> does not.
/// </summary>
public class OrderHoldStatusWriteTests
{
    /// <summary>The only other calls that are fine.</summary>
    private static readonly string[] Allowed =
    [
        // Leaves every order alone that is not shipped, so also a held one
        "Merchello.Core/Fulfilment/Services/FulfilmentService.cs: OrderHoldState.SetStatus(order, target)",
        // The preview of an import, which must not write
        "Merchello.Core/DataSync/Services/Processors/OrderDataSyncProcessor.cs: OrderHoldState.SetStatus(primaryOrder, targetStatus)"
    ];

    [Fact]
    public void SetStatus_IsOnlyUsedToPlaceAHoldOrToCancel()
    {
        var calls = ExtendedDataWriteScanner.ProductFiles()
            .SelectMany(file => Regex.Matches(File.ReadAllText(file), @"OrderHoldState\.SetStatus\((?<arguments>[^;]*)\);")
                .Select(call => (File: ExtendedDataWriteScanner.RelativePath(file).Replace("src/", ""), Call: call)))
            .ToList();

        calls.Count.ShouldBeGreaterThan(5);
        calls
            .Where(c => !Regex.IsMatch(c.Call.Groups["arguments"].Value, @"^\s*\w+,\s*OrderStatus\.(OnHold|Cancelled)\b"))
            .Select(c => $"{c.File}: {c.Call.Value.TrimEnd(';')}")
            .Order()
            .ShouldBe(Allowed.Order(), "use SetStatusAsync when the order can be on hold");
    }
}
