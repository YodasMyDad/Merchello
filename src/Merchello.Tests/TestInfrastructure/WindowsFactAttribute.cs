using Xunit;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>A test about files that another program has open. It is skipped where the system deletes an open file.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute() => Skip = OperatingSystem.IsWindows() ? null : "Only on Windows. Other systems delete an open file.";
}
