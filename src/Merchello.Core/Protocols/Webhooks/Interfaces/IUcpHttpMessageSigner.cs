using System.Text.Json.Nodes;
using Merchello.Core.Protocols.UCP.Models;
using Microsoft.AspNetCore.Http;

namespace Merchello.Core.Protocols.Webhooks.Interfaces;

/// <summary>
/// Signs and verifies UCP v2026-08-25 HTTP messages per RFC 9421 (HTTP Message Signatures)
/// and RFC 9530 (Content-Digest), as well as AP2 Mandate JCS detached JWS credentials.
/// </summary>
public interface IUcpHttpMessageSigner
{
    /// <summary>
    /// Computes RFC 9530 Content-Digest (sha-256) and RFC 9421 Signature-Input / Signature
    /// headers for an outbound HTTP request and applies them to <paramref name="request"/>.
    /// </summary>
    Task<UcpSignedHttpHeaders> SignRequestAsync(
        HttpRequestMessage request,
        byte[] bodyBytes,
        string? keyId = null,
        CancellationToken ct = default);

    /// <summary>
    /// Computes RFC 9530 Content-Digest and RFC 9421 Signature-Input / Signature headers for an HTTP response.
    /// </summary>
    Task<UcpSignedHttpHeaders> SignResponseAsync(
        int statusCode,
        string? contentType,
        byte[] bodyBytes,
        string? keyId = null,
        CancellationToken ct = default);

    /// <summary>
    /// Verifies an incoming HTTP request's RFC 9421 Signature-Input / Signature and RFC 9530 Content-Digest
    /// against the sender's published <c>keys[]</c>.
    /// </summary>
    UcpHttpSignatureVerificationResult VerifyRequest(
        HttpRequest request,
        byte[] rawBodyBytes,
        IReadOnlyList<UcpSigningKey> signingKeys);

    /// <summary>
    /// Verifies an HTTP response's RFC 9421 Signature-Input / Signature and RFC 9530 Content-Digest.
    /// </summary>
    UcpHttpSignatureVerificationResult VerifyResponse(
        int statusCode,
        IReadOnlyDictionary<string, string> headers,
        byte[] rawBodyBytes,
        IReadOnlyList<UcpSigningKey> signingKeys);

    /// <summary>
    /// Computes <c>ap2.merchant_authorization</c> (RFC 7515 Appendix F detached JWS over RFC 8785 JCS
    /// canonicalized checkout JSON excluding the <c>ap2</c> property).
    /// </summary>
    Task<string> SignAp2MerchantAuthorizationAsync(
        JsonObject checkoutPayloadWithoutAp2,
        string? keyId = null,
        CancellationToken ct = default);

    /// <summary>
    /// Verifies an <c>ap2.merchant_authorization</c> detached JWS against business public keys.
    /// </summary>
    bool VerifyAp2MerchantAuthorization(
        JsonObject checkoutPayloadWithoutAp2,
        string detachedJws,
        IReadOnlyList<UcpSigningKey> signingKeys);

    /// <summary>
    /// Verifies an incoming <c>ap2.checkout_mandate</c> SD-JWT+kb credential on complete_checkout.
    /// </summary>
    (bool IsValid, string? ErrorCode, string? ErrorMessage) VerifyAp2CheckoutMandate(
        string checkoutMandateSdJwt,
        IReadOnlyList<UcpSigningKey> agentKeys,
        IReadOnlyList<UcpSigningKey> merchantKeys,
        string expectedSessionId,
        string expectedCurrency,
        long expectedTotal);
}
