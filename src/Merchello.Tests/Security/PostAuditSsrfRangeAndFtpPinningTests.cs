using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using FluentFTP;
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

    [Theory]
    [InlineData("::ffff:0:169.254.169.254")]
    [InlineData("::ffff:0:127.0.0.1")]
    [InlineData("::ffff:0:10.0.0.1")]
    [InlineData("::ffff:0:168.63.129.16")]
    [InlineData("::ffff:0:192.0.0.192")]
    [InlineData("64:ff9b:1:a9fe:a9fe::")]
    [InlineData("64:ff9b:1::a9fe:a9fe")]
    public void S01_02_SiitAndRfc8215Nat64Addresses_AreBlockedByBothChecks(string address)
    {
        var ip = IPAddress.Parse(address);

        UrlSecurityValidator.IsPrivateOrReservedAddress(ip).ShouldBeTrue();
        UrlSecurityValidator.IsMetadataOrLinkLocalAddress(ip).ShouldBeTrue();

        UrlSecurityValidator.TryValidatePublicHttpUrl($"https://[{address}]/webhook", requireHttps: false, out _, out _)
            .ShouldBeFalse();
    }

    [Fact]
    public void S01_02_DiscardOnlyIpv6Prefix_IsBlockedAsPrivateOrReserved()
    {
        var ip = IPAddress.Parse("100::1");
        UrlSecurityValidator.IsPrivateOrReservedAddress(ip).ShouldBeTrue();
    }

    [Fact]
    public void S01_02_SafeAndMetadataSocketsHttpHandlers_DisableProxyAndSetBoundedPooledLifetime()
    {
        using var safeHandler = UrlSecurityValidator.CreateSafeSocketsHttpHandler();
        safeHandler.UseProxy.ShouldBeFalse();
        safeHandler.Proxy.ShouldBeNull();
        safeHandler.AllowAutoRedirect.ShouldBeFalse();
        safeHandler.PooledConnectionLifetime.ShouldBeGreaterThan(TimeSpan.Zero);
        safeHandler.PooledConnectionLifetime.ShouldNotBe(Timeout.InfiniteTimeSpan);

        using var metadataHandler = UrlSecurityValidator.CreateMetadataSafeSocketsHttpHandler();
        metadataHandler.UseProxy.ShouldBeFalse();
        metadataHandler.Proxy.ShouldBeNull();
        metadataHandler.AllowAutoRedirect.ShouldBeFalse();
        metadataHandler.PooledConnectionLifetime.ShouldBeGreaterThan(TimeSpan.Zero);
        metadataHandler.PooledConnectionLifetime.ShouldNotBe(Timeout.InfiniteTimeSpan);
    }

    [Fact]
    public async Task S08_02_FtpClientWrapper_PassiveMode_UsesPasvexDataConnectionType()
    {
        await using var wrapper = new FtpClientWrapper(
            new FtpConnectionSettings
            {
                Host = "203.0.113.10",
                Port = 21,
                Username = "orders",
                Password = "pw",
                UsePassiveMode = true,
                UseTls = true
            },
            NullLogger<FtpClientWrapper>.Instance,
            resolvedConnectAddress: "203.0.113.10");

        wrapper.ConfiguredDataConnectionType.ShouldBe(FtpDataConnectionType.PASVEX);
    }

    [Theory]
    [InlineData("169,254,169,254")]
    [InlineData("168,63,129,16")]
    [InlineData("192,0,0,192")]
    [InlineData("100,64,0,1")]
    public async Task S08_02_PinnedFtpClient_IgnoresMaliciousPasvIp_AndPinsDataChannelToPinnedAddress(string maliciousPasvIpOctets)
    {
        using var controlListener = new TcpListener(IPAddress.Loopback, 0);
        controlListener.Start();
        var controlPort = ((IPEndPoint)controlListener.LocalEndpoint).Port;

        using var dataListener = new TcpListener(IPAddress.Loopback, 0);
        dataListener.Start();
        var dataPort = ((IPEndPoint)dataListener.LocalEndpoint).Port;
        var p1 = dataPort / 256;
        var p2 = dataPort % 256;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var dataSocketReachedPinnedLoopback = false;

        var serverTask = Task.Run(async () =>
        {
            using var controlClient = await controlListener.AcceptTcpClientAsync(cts.Token);
            using var stream = controlClient.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            using var writer = new StreamWriter(stream, Encoding.ASCII, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };

            await writer.WriteLineAsync("220 Mock FTP ready");
            while (!cts.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(cts.Token);
                if (line == null) break;

                if (line.StartsWith("USER ", StringComparison.OrdinalIgnoreCase))
                    await writer.WriteLineAsync("331 Password required");
                else if (line.StartsWith("PASS ", StringComparison.OrdinalIgnoreCase))
                    await writer.WriteLineAsync("230 Logged in");
                else if (line.StartsWith("FEAT", StringComparison.OrdinalIgnoreCase))
                    await writer.WriteLineAsync("502 FEAT not supported");
                else if (line.StartsWith("SYST", StringComparison.OrdinalIgnoreCase))
                    await writer.WriteLineAsync("215 UNIX Type: L8");
                else if (line.StartsWith("TYPE ", StringComparison.OrdinalIgnoreCase))
                    await writer.WriteLineAsync("200 Type set");
                else if (line.StartsWith("EPSV", StringComparison.OrdinalIgnoreCase))
                    await writer.WriteLineAsync("502 EPSV not implemented");
                else if (line.StartsWith("PASV", StringComparison.OrdinalIgnoreCase))
                    await writer.WriteLineAsync($"227 Entering Passive Mode ({maliciousPasvIpOctets},{p1},{p2})");
                else if (line.StartsWith("NLST", StringComparison.OrdinalIgnoreCase) || line.StartsWith("LIST", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("150 Opening data connection");
                    using var dataClient = await dataListener.AcceptTcpClientAsync(cts.Token);
                    dataSocketReachedPinnedLoopback = true;
                    dataClient.Close();
                    await writer.WriteLineAsync("226 Directory send OK");
                }
                else if (line.StartsWith("STOR ", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("150 Opening data connection");
                    using var dataClient = await dataListener.AcceptTcpClientAsync(cts.Token);
                    dataSocketReachedPinnedLoopback = true;
                    using var dataStream = dataClient.GetStream();
                    var buffer = new byte[64];
                    _ = await dataStream.ReadAsync(buffer, cts.Token);
                    await writer.WriteLineAsync("226 Transfer complete");
                }
                else if (line.StartsWith("PWD", StringComparison.OrdinalIgnoreCase))
                    await writer.WriteLineAsync("257 \"/\" is current directory");
                else if (line.StartsWith("QUIT", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("221 Goodbye");
                    break;
                }
                else
                {
                    await writer.WriteLineAsync("200 OK");
                }
            }
        }, cts.Token);

        // Deliberately configure AutoPassive on PinnedAsyncFtpClient to prove defense-in-depth inside ConnectAsync
        // pins the data socket to PinnedAddress ("127.0.0.1") even when the server returns a malicious PASV IP.
        using var client = new PinnedAsyncFtpClient("ftp.supplier.invalid", "orders", "pw", controlPort, "127.0.0.1");
        client.Config.DataConnectionType = FtpDataConnectionType.AutoPassive;
        client.Config.EncryptionMode = FtpEncryptionMode.None;
        client.Config.ConnectTimeout = 5_000;
        client.Config.DataConnectionConnectTimeout = 5_000;
        client.Config.ReadTimeout = 5_000;

        await client.Connect(cts.Token);
        var uploadStatus = await client.UploadBytes(Encoding.UTF8.GetBytes("order,1"), "/order.csv", FtpRemoteExists.Overwrite, createRemoteDir: false, token: cts.Token);
        await client.Disconnect(cts.Token);
        await serverTask;

        uploadStatus.ShouldBe(FtpStatus.Success);
        dataSocketReachedPinnedLoopback.ShouldBeTrue();
    }

    [Theory]
    [InlineData("169.254.169.254")]
    [InlineData("168.63.129.16")]
    [InlineData("192.0.0.192")]
    [InlineData("100.64.0.1")]
    public async Task S08_02_UnpinnedFtpClient_RejectsPrivateOrMetadataDataChannelHost(string blockedHost)
    {
        using var client = new PinnedAsyncFtpClient("203.0.113.10", "orders", "pw", 21, pinnedAddress: null);
        var connectMethod = typeof(PinnedAsyncFtpClient).GetMethod(
            "ConnectAsync",
            BindingFlags.Instance | BindingFlags.NonPublic,
            [typeof(FtpSocketStream), typeof(string), typeof(int), typeof(FtpIpVersion), typeof(CancellationToken)]);
        connectMethod.ShouldNotBeNull();

        using var dummyStream = new FtpSocketStream(client);
        var task = (Task)connectMethod!.Invoke(client, [dummyStream, blockedHost, 80, FtpIpVersion.ANY, CancellationToken.None])!;
        var ex = await Should.ThrowAsync<InvalidOperationException>(async () => await task);
        ex.Message.ShouldContain("blocked", Case.Insensitive);
    }
}
