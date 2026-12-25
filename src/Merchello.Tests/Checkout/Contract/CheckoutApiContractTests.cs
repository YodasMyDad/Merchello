using System.Reflection;
using System.Text.RegularExpressions;
using Merchello.Controllers;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Shared.Dtos;
using Merchello.Core.Upsells.Dtos;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout.Contract;

/// <summary>
/// The checkout script (<c>checkout-api.ts</c>) and the server must agree on routes, verbs and JSON properties.
/// Nothing else notices a renamed property: both sides still compile and the shopper sees an empty value.
/// </summary>
public partial class CheckoutApiContractTests
{
    /// <summary>What these actions return on success. They do not declare it with <c>ProducesResponseType</c>.</summary>
    private static readonly Dictionary<string, Type> UndeclaredResponses = new()
    {
        ["getBasket"] = typeof(CheckoutBasketDto),
        ["getRegions"] = typeof(List<RegionDto>),
        ["getCheckoutUpsells"] = typeof(List<UpsellSuggestionDto>),
        ["initialize"] = typeof(InitializeCheckoutResponseDto),
        ["saveAddresses"] = typeof(SaveAddressesResponseDto),
        ["saveShipping"] = typeof(SelectShippingResponseDto),
        ["applyDiscount"] = typeof(ApplyDiscountResponseDto),
        ["removeDiscount"] = typeof(ApplyDiscountResponseDto),
        ["checkCreditStatus"] = typeof(CreditCheckResultDto),
        ["validatePassword"] = typeof(ValidatePasswordResultDto),
        ["signIn"] = typeof(SignInResultDto),
        ["resetPassword"] = typeof(ResetPasswordResultDto)
    };

    /// <summary>
    /// Properties in the client's types that the server does not send or read. The client copes with each one (it has
    /// a fallback, or never uses it). Remove the entry when the client type is corrected; do not add new ones.
    /// </summary>
    private static readonly string[] KnownDifferences =
    [
        "getState response.expressConfig.country: ExpressCheckoutConfigDto has no such property",
        "getState response.expressConfig.basketId: ExpressCheckoutConfigDto has no such property",
        "getState response.appliedGiftCards[].cardType: the client has '\"Standard\" | \"StoreCredit\" | string', the server has GiftCardType (number)",
        "validatePassword response.success: ValidatePasswordResultDto has no such property",
        "validatePassword response.message: ValidatePasswordResultDto has no such property",
        "validatePassword response.errorMessage: ValidatePasswordResultDto has no such property",
        "completeFreeOrder request.purchaseOrder: CompleteZeroTotalCheckoutDto has no such property",
        "completeFreeOrder response.error: ProcessPaymentResultDto has no such property",
        "completeFreeOrder response.isFieldValidationError: ProcessPaymentResultDto has no such property",
        "completeFreeOrder response.actionRequired.publishableKey: PaymentActionRequiredDto has no such property",
        "completeFreeOrder response.actionRequired.paymentIntentId: PaymentActionRequiredDto has no such property",
        "processExpressCheckout response.message: ExpressCheckoutResponseDto has no such property",
        "getSavedAddresses response[].addressType: the client has 'string', the server has AddressType (number)"
    ];

    /// <summary>These actions return anonymous objects, so only their route and request are compared.</summary>
    private static readonly string[] AnonymousResponses =
        ["recoverBasket", "validateRecoveryToken", "unsubscribeRecovery", "getTermsContent"];

    [Fact]
    public void ClientCalls_MatchTheServersRoutesRequestsAndResponses()
    {
        var client = new TypeScriptSource(
            ReadClientFile("types/checkout.types.ts"),
            ReadClientFile("types/payment-adapter.types.ts"),
            ReadClientFile("api/checkout-api.ts"));
        client.Calls.Count.ShouldBeGreaterThan(40);
        var actions = GetStorefrontActions();
        var comparer = new ContractComparer(client);

        foreach (var call in client.Calls)
        {
            if (FindAction(actions, call) is not { } action)
            {
                comparer.Problems.Add($"{call.Method}: the server has no {call.Verb} {call.Path}");
                continue;
            }

            var body = action.GetParameters().FirstOrDefault(x => x.IsDefined(typeof(FromBodyAttribute)));
            if (call.RequestType != null && body != null)
            {
                comparer.CompareRequest(call.RequestType, body.ParameterType, $"{call.Method} request");
            }
            else if (call.RequestType != null)
            {
                comparer.Problems.Add($"{call.Method}: the client sends a body that {action.Name} does not read");
            }

            if (call.ResponseType is null or "ApiResultBase" || AnonymousResponses.Contains(call.Method))
            {
                continue;
            }

            if (GetResponseType(call, action) is { } responseType)
            {
                comparer.CompareResponse(call.ResponseType, responseType, $"{call.Method} response");
            }
            else
            {
                comparer.Problems.Add($"{call.Method}: add ProducesResponseType to {action.Name}, or its type to {nameof(UndeclaredResponses)}");
            }
        }

        comparer.Problems.ShouldBe(KnownDifferences);
    }

    [Fact]
    public void ADifferenceInNameKindOrRequiredProperty_IsReported()
    {
        var client = new TypeScriptSource(
            """
            export interface BasketDto {
              id: string;
              renamedTotal: number;
              isEmpty: string;
              lines: LineDto[];
            }
            export interface LineDto { quantity: string; }
            """);
        var comparer = new ContractComparer(client);

        comparer.CompareResponse("BasketDto", typeof(ServerBasket), "basket");
        comparer.CompareRequest("{ total?: number }", typeof(ServerBasket), "save");

        comparer.Problems.ShouldBe(
        [
            "basket.renamedTotal: ServerBasket has no such property",
            "basket.isEmpty: the client has 'string', the server has Boolean (boolean)",
            "basket.lines[].quantity: the client has 'string', the server has Int32 (number)",
            "save.id: ServerBasket requires it, but the client may leave it out"
        ]);
    }

    /// <summary>
    /// Finds the action with the same path, or else one where a variable part of the client's path is a fixed word
    /// (<c>{billing or shipping}/regions/{country}</c>).
    /// </summary>
    private static MethodInfo? FindAction(Dictionary<(string Verb, string Path), MethodInfo> actions, TypeScriptApiCall call) =>
        actions.GetValueOrDefault((call.Verb, call.Path)) ??
        actions.FirstOrDefault(x => x.Key.Verb == call.Verb && IsSamePath(x.Key.Path.Split('/'), call.Path.Split('/'))).Value;

    private static bool IsSamePath(string[] server, string[] client) =>
        server.Length == client.Length && server.Zip(client).All(x => x.First == x.Second || x.Second == "{}");

    private static Type? GetResponseType(TypeScriptApiCall call, MethodInfo action) =>
        UndeclaredResponses.GetValueOrDefault(call.Method) ??
        action.GetCustomAttributes<ProducesResponseTypeAttribute>().FirstOrDefault(x => x.StatusCode == StatusCodes.Status200OK)?.Type;

    private static Dictionary<(string Verb, string Path), MethodInfo> GetStorefrontActions() => typeof(CheckoutApiController).Assembly.GetTypes()
        .Where(x => typeof(ControllerBase).IsAssignableFrom(x))
        .SelectMany(
            controller => controller.GetCustomAttributes<RouteAttribute>().Where(x => x.Template.StartsWith("api/merchello/", StringComparison.Ordinal)),
            (controller, route) => (controller, route.Template))
        .SelectMany(x => x.controller.GetMethods(), (x, action) => (x.Template, action))
        .SelectMany(
            x => x.action.GetCustomAttributes<HttpMethodAttribute>(),
            (x, http) => (Verb: http.HttpMethods.Single(), Path: Normalize($"{x.Template}/{http.Template}"), x.action))
        .ToDictionary(x => (x.Verb, x.Path), x => x.action);

    private static string Normalize(string path) => RouteParameter().Replace(path, "{}").TrimEnd('/');

    private static string ReadClientFile(string path) =>
        File.ReadAllText(Path.Combine(RepositoryRoot.Path, "src", "Merchello", "Client", "src", "checkout", path)).ReplaceLineEndings("\n");

    [GeneratedRegex(@"\{[^}]*\}")]
    private static partial Regex RouteParameter();

    private sealed class ServerBasket
    {
        public required Guid Id { get; init; }
        public decimal Total { get; init; }
        public bool IsEmpty { get; init; }
        public List<ServerLine> Lines { get; init; } = [];
    }

    private sealed class ServerLine
    {
        public int Quantity { get; init; }
    }
}
