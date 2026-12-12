using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Transport;
using Merchello.Core.Shared.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Security;

/// <summary>
/// SA-06: Azure WireServer (168.63.129.16) and 192.0.0.0/24 (IETF protocol assignments, incl. Oracle Cloud
/// metadata 192.0.0.192) must be blocked by both the public-target and the metadata-only checks.
/// SA-03 / API-04: plain FTP/FTPS connections are pinned to the validated address, and the transport wrappers keep
/// their original public constructors.
/// </summary>
public class PostAuditSsrfRangeAndFtpPinningTests
{
    [Theory]
    [InlineData("168.63.129.16")]
    [InlineData("192.0.0.192")]
    [InlineData("192.0.0.1")]
    [InlineData("192.0.0.255")]
    [InlineData("::ffff:168.63.129.16")]
    [InlineData("::ffff:192.0.0.192")]
    [InlineData("::ffff:192.0.0.1")]
    public void SA06_CloudMetadataAndProtocolAssignmentAddresses_AreBlockedByBothChecks(string address)
    {
        var ip = IPAddress.Parse(address);

        UrlSecurityValidator.IsPrivateOrReservedAddress(ip).ShouldBeTrue();
        UrlSecurityValidator.IsMetadataOrLinkLocalAddress(ip).ShouldBeTrue();

        var host = ip.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{address}]" : address;
        UrlSecurityValidator.TryValidatePublicHttpUrl($"https://{host}/webhook", requireHttps: false, out _, out _)
            .ShouldBeFalse();
    }

    [Fact]
    public async Task SA03_FtpClientFactory_PlainFtp_PinsWrapperToValidatedAddress()
    {
        var factory = new FtpClientFactory(NullLoggerFactory.Instance);

        await using var client = await factory.CreateClientAsync(new FtpConnectionSettings
        {
            Host = "203.0.113.10",
            Port = 21,
            Username = "orders",
            Password = "pw",
            UseSftp = false,
            UseTls = true
        });

        client.ShouldBeOfType<FtpClientWrapper>().ResolvedConnectAddress.ShouldBe("203.0.113.10");
    }

    [Fact]
    public async Task SA03_PinnedFtpClient_ConnectsToValidatedAddress_NotToFreshDnsOfConfiguredHost()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        // ".invalid" never resolves (RFC 6761), so only a socket pinned to the validated address reaches the listener.
        const string configuredHost = "ftp.rebinding-target.invalid";
        using var client = new PinnedAsyncFtpClient(configuredHost, "orders", "pw", port, "127.0.0.1");
        client.Config.ConnectTimeout = 10_000;
        client.Config.ReadTimeout = 30_000;

        var acceptTask = listener.AcceptTcpClientAsync(cts.Token).AsTask();
        var connectTask = client.Connect(cts.Token);

        var first = await Task.WhenAny(acceptTask, connectTask);
        first.ShouldBeSameAs(
            acceptTask,
            $"The control connection must target the pinned address. Connect ended first with: {connectTask.Exception?.GetBaseException().Message}");

        // TLS/SNI and certificate validation keep using the configured host name
        client.Host.ShouldBe(configuredHost);

        // End the session immediately with a 421 greeting so Connect fails fast
        using (var accepted = await acceptTask)
        {
            var greeting = System.Text.Encoding.ASCII.GetBytes("421 Service not available, closing control connection.\r\n");
            await accepted.GetStream().WriteAsync(greeting, cts.Token);
        }

        await Should.ThrowAsync<Exception>(async () => await connectTask);
    }

    [Theory]
    [InlineData(typeof(SftpClientWrapper), typeof(ILogger<SftpClientWrapper>))]
    [InlineData(typeof(FtpClientWrapper), typeof(ILogger<FtpClientWrapper>))]
    public void API04_TransportWrappers_KeepOriginalTwoArgumentPublicConstructor(Type wrapperType, Type loggerType)
    {
        var constructor = wrapperType.GetConstructor(
            BindingFlags.Public | BindingFlags.Instance,
            [typeof(FtpConnectionSettings), loggerType]);

        constructor.ShouldNotBeNull($"{wrapperType.Name} must keep its public (FtpConnectionSettings, ILogger<T>) constructor for binary compatibility.");
        constructor.GetParameters().Length.ShouldBe(2);
    }

    [Theory]
    [InlineData("192.0.1.1")]
    [InlineData("168.63.129.17")]
    [InlineData("168.63.128.16")]
    [InlineData("::ffff:192.0.1.1")]
    public void SA06_NeighbouringPublicAddresses_StayAllowed(string address)
    {
        var ip = IPAddress.Parse(address);

        UrlSecurityValidator.IsPrivateOrReservedAddress(ip).ShouldBeFalse();
        UrlSecurityValidator.IsMetadataOrLinkLocalAddress(ip).ShouldBeFalse();
    }
}
