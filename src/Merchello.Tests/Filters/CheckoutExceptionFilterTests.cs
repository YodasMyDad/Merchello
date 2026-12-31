using System.Collections.Concurrent;
using Merchello.Filters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Filters;

public class CheckoutExceptionFilterTests
{
    [Theory]
    [InlineData(true, true, 499, false)]
    [InlineData(true, false, 500, true)]
    [InlineData(false, true, 500, true)]
    [InlineData(false, false, 500, true)]
    public void OnlyARequestThatTheBrowserBrokeOff_IsNoError(bool isCancellation, bool browserLeft, int status, bool isLogged)
    {
        var lines = new ConcurrentQueue<string>();
        var http = new DefaultHttpContext { RequestAborted = new CancellationToken(browserLeft) };
        http.Request.Path = "/api/merchello/checkout/pay";
        var context = new ExceptionContext(new ActionContext(http, new RouteData(), new ActionDescriptor()), [])
        {
            Exception = isCancellation ? new TaskCanceledException() : new InvalidOperationException("Broken")
        };

        new CheckoutExceptionFilter(new RecordingWarningLogger<CheckoutExceptionFilter>(lines)).OnException(context);

        context.ExceptionHandled.ShouldBeTrue();
        (context.Result switch
        {
            ObjectResult result => result.StatusCode,
            StatusCodeResult result => result.StatusCode,
            _ => null
        }).ShouldBe(status);
        lines.Any(l => l.StartsWith("Error:")).ShouldBe(isLogged);
    }
}
