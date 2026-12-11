using System.Reflection;
using System.Runtime.CompilerServices;
using Merchello.Controllers;
using Merchello.Core.Accounting.Services;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Shared;

/// <summary>
/// Proves that shipped Merchello 4.x assemblies are compiled with .NET 11 runtime async enabled
/// (<c>&lt;Features&gt;runtime-async=on&lt;/Features&gt;</c> in <c>Directory.Build.props</c>).
/// Catches incremental-build staleness or accidental removal of the compiler switch.
/// </summary>
public class RuntimeAsyncBuildTests
{
    private const MethodImplAttributes RuntimeAsyncFlag = (MethodImplAttributes)0x2000;

    [Fact]
    public void MerchelloCoreAndWebAssemblies_AreCompiledWithDotNet11RuntimeAsync()
    {
        var coreAsyncMethod = typeof(InvoiceService).GetMethod(
            nameof(InvoiceService.GetInvoiceAsync),
            BindingFlags.Public | BindingFlags.Instance);
        coreAsyncMethod.ShouldNotBeNull();
        AssertCompiledWithRuntimeAsync(coreAsyncMethod);

        var webAsyncMethod = typeof(OrdersApiController).GetMethod(
            nameof(OrdersApiController.GetOrder),
            BindingFlags.Public | BindingFlags.Instance);
        webAsyncMethod.ShouldNotBeNull();
        AssertCompiledWithRuntimeAsync(webAsyncMethod);
    }

    private static void AssertCompiledWithRuntimeAsync(MethodInfo method)
    {
        method.GetCustomAttribute<AsyncStateMachineAttribute>().ShouldBeNull(
            $"{method.DeclaringType?.Name}.{method.Name} has AsyncStateMachineAttribute — assembly was not built with runtime-async=on.");

        var implFlags = method.MethodImplementationFlags;
        (implFlags & RuntimeAsyncFlag).ShouldBe(
            RuntimeAsyncFlag,
            $"{method.DeclaringType?.Name}.{method.Name} MethodImplementationFlags ({implFlags}) did not include runtime-async flag 0x2000.");
    }
}
