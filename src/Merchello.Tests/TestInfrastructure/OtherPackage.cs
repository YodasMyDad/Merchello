using System.Reflection;
using Merchello.Core.Shared.Reflection;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// A package of somebody else with providers in it. Its providers are found as long as it is not disposed. Keep them
/// internal: some tests add this whole test assembly, and its public providers are found from then on. Use it in the
/// "Integration Tests" collection only, which never runs next to other tests.
/// </summary>
internal sealed class OtherPackage : Assembly, IDisposable
{
    private readonly Type[] _types;
    private readonly Assembly?[] _previous;

    public OtherPackage(params Type[] types)
    {
        _types = types;
        _previous = [.. AssemblyManager.Assemblies];
        AssemblyManager.SetAssemblies([.. _previous, this]);
    }

    public override Type[] GetExportedTypes() => _types;

    public void Dispose() => AssemblyManager.SetAssemblies(_previous);
}
