namespace Merchello.Tests.Checkout.Contract;

/// <summary>One request the checkout client makes.</summary>
/// <param name="Method">Name of the client method.</param>
/// <param name="Verb">HTTP method.</param>
/// <param name="Path">Path without a query string; every variable part is <c>{}</c>.</param>
/// <param name="RequestType">TypeScript type of the JSON body, or null without a body.</param>
/// <param name="ResponseType">TypeScript type the client reads the response as.</param>
internal sealed record TypeScriptApiCall(string Method, string Verb, string Path, string? RequestType, string? ResponseType);
