using System.Reflection;
using System.Text;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers.SupplierDirect;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Csv;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Models;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Transport;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Renci.SshNet;
using Renci.SshNet.Common;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Fulfilment.Providers.SupplierDirect;

/// <summary>A supplier gets every order file whole and once, whatever happens to the connection.</summary>
public class SupplierOrderFileTests
{
    private readonly FakeSupplierServer _server = new();

    [Fact]
    public async Task FirstUpload_ArrivesWholeAndLeavesNothingBehind()
    {
        var result = await SendAsync(Order("ORD-1"));

        result.Success.ShouldBeTrue(result.ErrorMessage);
        ShouldHoldWholeOrder("ORD-1");
        _server.Remote.Files.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    public async Task ConnectionDropsDuringTheUpload_TheSupplierSeesNothingAndTheRetryDeliversAll(int bytes)
    {
        var order = Order("ORD-1");
        _server.Remote.DropDuringWrite = (1, bytes);

        var first = await SendAsync(order);

        first.Success.ShouldBeFalse();
        first.IsRefused.ShouldBeTrue();
        _server.Orders.ShouldBeEmpty();
        (await SendAsync(order)).Success.ShouldBeTrue();
        ShouldHoldWholeOrder("ORD-1");
    }

    /// <summary>The app stopped halfway, so nobody knows how far the upload came. The leftover shows it.</summary>
    [Fact]
    public async Task InterruptedDuringTheUpload_TheRetryDelivers()
    {
        var order = Order("ORD-1");
        _server.Remote.DropDuringWrite = (1, 10);
        await SendAsync(order);

        (await SendAsync(order with { MayHaveArrivedBefore = true })).Success.ShouldBeTrue();

        ShouldHoldWholeOrder("ORD-1");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConnectionDropsDuringTheRename_TheRetryFindsOutAndDeliversOnce(bool wasRenamed)
    {
        var order = Order("ORD-1");
        _server.Remote.DropAfterRename = wasRenamed;

        var first = await SendAsync(order);

        first.Success.ShouldBeFalse();
        first.IsRefused.ShouldBeFalse();
        (await SendAsync(order with { MayHaveArrivedBefore = true })).Success.ShouldBeTrue();
        ShouldHoldWholeOrder("ORD-1");
        _server.Orders.Count.ShouldBe(1);
    }

    [Fact]
    public async Task SupplierCollectedTheFileBeforeTheRetry_ItIsNotSentAgainUntilConfirmed()
    {
        var order = Order("ORD-1");
        (await SendAsync(order)).Success.ShouldBeTrue();
        _server.Remote.Files.Clear();

        var retry = await SendAsync(order with { MayHaveArrivedBefore = true });

        retry.Success.ShouldBeFalse();
        retry.IsOutcomeUnknown.ShouldBeTrue();
        _server.Orders.ShouldBeEmpty();

        (await SendAsync(order)).Success.ShouldBeTrue();
        ShouldHoldWholeOrder("ORD-1");
    }

    /// <summary>An earlier version of Merchello wrote straight to the final name.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(25)]
    public async Task HalfAFileOfAnEarlierVersion_IsReplaced(int bytes)
    {
        var order = Order("ORD-1");
        await SendAsync(order);
        var path = _server.Orders.Single();
        _server.Remote.Files[path] = _server.Remote.Files[path][..bytes];

        (await SendAsync(order with { MayHaveArrivedBefore = true })).Success.ShouldBeTrue();

        ShouldHoldWholeOrder("ORD-1");
        _server.Orders.Count.ShouldBe(1);
    }

    [Fact]
    public async Task OrdersThatShareAName_AllArrive()
    {
        var results = await Task.WhenAll(Enumerable.Range(1, 8).Select(i =>
            Task.Run(() => SendAsync(Order($"ORD-{i}"), "Orders_{Date:yyyy-MM-dd}.csv"))));

        results.ShouldAllBe(r => r.Success);
        results.Select(r => r.ProviderReference).Distinct().Count().ShouldBe(8);
        _server.Orders.Count.ShouldBe(8);
        _server.Orders.ShouldContain("/orders/Orders_2026-12-25.csv");
        foreach (var i in Enumerable.Range(1, 8))
        {
            ShouldHoldWholeOrder($"ORD-{i}");
        }
    }

    /// <summary>Without the order number in the file, the contents of two orders can be the same.</summary>
    [Fact]
    public async Task OrdersWithTheSameNameAndContents_BothArrive()
    {
        var columns = new Dictionary<string, string> { ["Sku"] = "SKU", ["Quantity"] = "Qty" };

        (await SendAsync(Order("ORD-1"), "orders.csv", columns)).Success.ShouldBeTrue();
        (await SendAsync(Order("ORD-2"), "orders.csv", columns)).Success.ShouldBeTrue();

        _server.Orders.Count.ShouldBe(2);
    }

    [Fact]
    public async Task SharedName_RetryAfterALostAnswer_FindsItsOwnFile()
    {
        var order = Order("ORD-2");
        await SendAsync(Order("ORD-1"), "orders.csv");
        _server.Remote.DropAfterRename = true;
        (await SendAsync(order, "orders.csv")).Success.ShouldBeFalse();

        (await SendAsync(order with { MayHaveArrivedBefore = true }, "orders.csv")).Success.ShouldBeTrue();

        _server.Orders.Count.ShouldBe(2);
        ShouldHoldWholeOrder("ORD-2");
    }

    /// <summary>Two stores can have the same order numbers and the same supplier.</summary>
    [Fact]
    public async Task SameOrderNumberOfAnotherStore_IsNotOverwritten()
    {
        await SendAsync(Order("ORD-1", "SKU-A"), "{OrderNumber}.csv");
        (await SendAsync(Order("ORD-1", "SKU-B"), "{OrderNumber}.csv")).Success.ShouldBeTrue();

        _server.Orders.Count.ShouldBe(2);
        Texts().ShouldContain(t => t.Contains("SKU-A"));
        Texts().ShouldContain(t => t.Contains("SKU-B"));
    }

    [Fact]
    public async Task AnotherServerTakesTheNameDuringTheUpload_BothFilesStay()
    {
        _server.Remote.BeforeRename = () => _server.Remote.Files["/orders/orders.csv"] = "somebody else"u8.ToArray();

        (await SendAsync(Order("ORD-1"), "orders.csv")).Success.ShouldBeTrue();

        Texts().ShouldContain("somebody else");
        ShouldHoldWholeOrder("ORD-1");
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public async Task ServerWithFewRights_StillGetsTheFile(bool refusesRename, bool refusesTemporaryNames, bool refusesReading)
    {
        _server.Remote.RefusesRename = refusesRename;
        _server.Remote.RefusesTemporaryNames = refusesTemporaryNames;
        _server.Remote.RefusesReading = refusesReading;

        (await SendAsync(Order("ORD-1"))).Success.ShouldBeTrue();

        ShouldHoldWholeOrder("ORD-1");
        _server.Remote.Files.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ServerWithoutRename_ConnectionDropsDuringTheUpload_TheRetryReplacesTheHalfFile()
    {
        var order = Order("ORD-1");
        _server.Remote.RefusesTemporaryNames = true;
        _server.Remote.DropDuringWrite = (1, 10);

        var first = await SendAsync(order);

        first.Success.ShouldBeFalse();
        first.IsRefused.ShouldBeFalse();
        (await SendAsync(order with { MayHaveArrivedBefore = true })).Success.ShouldBeTrue();
        ShouldHoldWholeOrder("ORD-1");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ServerRefusesOrCannotBeReached_ItIsCertainThatNothingArrived(bool isUnreachable)
    {
        _server.IsUnreachable = isUnreachable;
        _server.Remote.RefusesAllWrites = !isUnreachable;

        var result = await SendAsync(Order("ORD-1"));

        result.Success.ShouldBeFalse();
        result.IsRefused.ShouldBeTrue();
        _server.Orders.ShouldBeEmpty();
    }

    /// <summary>Whoever recorded the payment waits for this, and so does the retry of all other orders.</summary>
    [Theory]
    [InlineData("write", true)]
    [InlineData("rename", false)] // The server may have done it
    public async Task ServerStopsAnswering_TheDeliveryEnds_AndIsOnlyRepeatedWhenNothingCanHaveArrived(string step, bool isRefused)
    {
        _server.Remote.HangsAt = step;

        var result = await SendAsync(Order("ORD-1"), limit: TimeSpan.FromMilliseconds(200)).WaitAsync(TimeSpan.FromSeconds(20));

        result.Success.ShouldBeFalse();
        result.IsRefused.ShouldBe(isRefused);
        result.ErrorCode.ShouldBe(nameof(ErrorClassification.TransientNetwork));
        result.ErrorMessage.ShouldNotBeNull().ShouldContain("sftp.supplier.test did not finish");
        _server.Orders.ShouldBeEmpty();
    }

    [Fact]
    public async Task ServerStopsAnswering_AnotherOrderWithTheSameFileNameOnlyWaitsForTheLimit()
    {
        _server.Remote.HangsAt = "rename";
        var first = SendAsync(Order("ORD-1"), "Orders.csv", limit: TimeSpan.FromSeconds(3));

        var second = await SendAsync(Order("ORD-2"), "Orders.csv", limit: TimeSpan.FromMilliseconds(200)).WaitAsync(TimeSpan.FromSeconds(20));

        second.Success.ShouldBeFalse();
        second.IsRefused.ShouldBeTrue("it was never sent");
        (await first).IsRefused.ShouldBeFalse();
    }

    [Fact]
    public async Task SftpClient_LimitsEveryRequest()
    {
        await using var wrapper = new SftpClientWrapper(
            new FtpConnectionSettings { Host = "sftp.supplier.test", Port = 22, Username = "user", Password = "secret", TimeoutSeconds = 7 },
            NullLogger<SftpClientWrapper>.Instance);

        var client = (SftpClient)typeof(SftpClientWrapper)
            .GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(wrapper)!;
        client.ConnectionInfo.Timeout.ShouldBe(TimeSpan.FromSeconds(7));
        client.OperationTimeout.ShouldBe(TimeSpan.FromSeconds(7));
        client.KeepAliveInterval.ShouldBe(TimeSpan.FromSeconds(7));
        SupplierDirectErrorClassifier.Classify(new SshOperationTimeoutException("Session operation has timed out"))
            .ShouldBe(ErrorClassification.TransientNetwork);
    }

    private void ShouldHoldWholeOrder(string number)
    {
        var text = Texts().Single(t => t.Contains(number + ","));
        text.ShouldContain("SKU-LAST");
        text.ShouldEndWith("\n");
    }

    private IEnumerable<string> Texts() => _server.Orders.Select(f => Encoding.UTF8.GetString(_server.Remote.Files[f]));

    private async Task<FulfilmentOrderResult> SendAsync(
        FulfilmentOrderRequest order,
        string? fileName = null,
        Dictionary<string, string>? columns = null,
        TimeSpan? limit = null)
    {
        var provider = new SupplierDirectFulfilmentProvider(
            Mock.Of<IEmailConfigurationService>(),
            Mock.Of<IEmailService>(),
            _server,
            new SupplierDirectCsvGenerator(),
            NullLogger<SupplierDirectFulfilmentProvider>.Instance)
        {
            FileDeliveryLimit = limit ?? TimeSpan.FromMinutes(1)
        };
        var profile = new SupplierDirectProfile
        {
            DeliveryMethod = SupplierDirectDeliveryMethod.Sftp,
            FtpSettings = new FtpDeliverySettings
            {
                Host = "sftp.supplier.test", Username = "user", Password = "secret", RemotePath = "/orders", Port = 22, UseSftp = true
            },
            CsvSettings = new CsvColumnMapping
            {
                Columns = columns ?? new Dictionary<string, string> { ["OrderNumber"] = "Order", ["Sku"] = "SKU", ["Quantity"] = "Qty" },
                FileNameTemplate = fileName
            }
        };
        return await provider.SubmitOrderAsync(order with
        {
            ExtendedData = new Dictionary<string, object> { [SupplierDirectExtendedDataKeys.Profile] = profile.ToJson() }
        });
    }

    private static FulfilmentOrderRequest Order(string number, string sku = "SKU-1") => new()
    {
        OrderId = Guid.NewGuid(),
        OrderNumber = number,
        OrderDateUtc = new DateTime(2026, 12, 25, 0, 0, 0, DateTimeKind.Utc),
        ShippingAddress = new FulfilmentAddress { Name = "A", AddressOne = "1 Street", TownCity = "Town", PostalCode = "X1", CountryCode = "GB" },
        LineItems =
        [
            new FulfilmentLineItem { LineItemId = Guid.NewGuid(), Sku = sku, Name = "One", Quantity = 1, UnitPrice = 1m },
            new FulfilmentLineItem { LineItemId = Guid.NewGuid(), Sku = "SKU-LAST", Name = "Two", Quantity = 1, UnitPrice = 1m }
        ]
    };
}
