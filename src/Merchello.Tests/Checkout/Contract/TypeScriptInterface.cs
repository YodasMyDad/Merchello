namespace Merchello.Tests.Checkout.Contract;

/// <summary>An exported TypeScript interface.</summary>
internal sealed record TypeScriptInterface(string Name, IReadOnlyList<string> Bases, IReadOnlyList<TypeScriptProperty> Properties);
