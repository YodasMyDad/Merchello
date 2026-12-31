using System.Net;
using System.Net.Sockets;
using System.Text;
using Merchello.Core.Payments.Providers;
using Merchello.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.DependencyInjection;
using Xunit;

namespace Merchello.Tests.Payments.Providers;

/// <summary>
/// .NET itself sends some requests twice. For a payment that is one too many.
/// </summary>
public class SendOnceHandlerTests
{
    /// <summary>
    /// A kept-alive connection closes after the gateway got the request, before its answer. The first case shows what .NET
    /// does without the handler, so this fails once that changes and the handler is not needed any more.
    /// </summary>
    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    public async Task ConnectionClosesBeforeTheAnswer_ThePostWithoutContentIsSent(bool hasHandler, int times)
    {
        using var testIsOver = new CancellationTokenSource();
        using var gateway = new TcpListener(IPAddress.Loopback, 0);
        gateway.Start();
        var posts = 0;
        var serving = ServeAsync();
        var uri = new Uri($"http://127.0.0.1:{((IPEndPoint)gateway.LocalEndpoint).Port}/");
        HttpMessageHandler handler = new SocketsHttpHandler { UseProxy = false };
        using var client = new HttpClient(hasHandler ? new SendOnceHandler { InnerHandler = handler } : handler);
        client.Timeout = TimeSpan.FromSeconds(20);
        (await client.GetStringAsync(uri)).ShouldBe("ok");

        var answer = await Record.ExceptionAsync(async () =>
        {
            using var response = await client.PostAsync(uri, null);
        });

        posts.ShouldBe(times);
        (answer is HttpRequestException).ShouldBe(hasHandler, "the caller must hear that the answer got lost");
        await testIsOver.CancelAsync();
        await serving;

        async Task ServeAsync()
        {
            try
            {
                while (true)
                {
                    using var connection = await gateway.AcceptTcpClientAsync(testIsOver.Token);
                    var stream = connection.GetStream();
                    var buffer = new byte[8192];
                    while (await stream.ReadAsync(buffer, testIsOver.Token) is var length and > 0)
                    {
                        if (Encoding.ASCII.GetString(buffer, 0, length).StartsWith("POST", StringComparison.Ordinal) && ++posts == 1)
                        {
                            break;
                        }

                        await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok"));
                        if (posts > 0)
                        {
                            break;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException)
            {
                // The test is over
            }
        }
    }

    [Theory]
    [InlineData("Stripe")]
    [InlineData("PayPal")]
    [InlineData("AmazonPay")]
    [InlineData("WorldPay")]
    [InlineData("Mollie")]
    [InlineData("Quickpay")]
    [InlineData("Revolut")]
    [InlineData("ShopPay")]
    [InlineData("Buckaroo")]
    [InlineData("NetsEasy")]
    [InlineData("Opayo")]
    [InlineData("Kustom")]
    [InlineData("Klarna")]
    [InlineData("TrueLayer")]
    public void EveryPaymentClient_HasTheHandler(string clientName)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var builder = new Mock<IUmbracoBuilder>();
        builder.SetupGet(b => b.Services).Returns(services);
        builder.Object.AddMerchelloHttpClients();
        using var provider = services.BuildServiceProvider();

        List<HttpMessageHandler> handlers = [];
        for (HttpMessageHandler? handler = provider.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(clientName);
             handler != null;
             handler = (handler as DelegatingHandler)?.InnerHandler)
        {
            handlers.Add(handler);
        }

        handlers.OfType<SendOnceHandler>().ShouldHaveSingleItem();
    }
}
