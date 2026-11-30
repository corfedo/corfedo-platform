using System.Security.Claims;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.OAuth;
using Corfedo.Identity.OAuth.Issuer;
using Microsoft.AspNetCore.Http;
using OpenIddict.Abstractions;

namespace Corfedo.Identity.OAuth.Validation;

/// <summary>Channel-local challenge details for failed proof or token binding validation.</summary>
public sealed record DpopAdmissionFailure
{
    public required string Error { get; init; }
    public string Challenge => $"DPoP algs=\"ES256\", error=\"{Error}\"";
}

internal sealed record DpopRequestCredential
{
    public string? Scheme { get; init; }
    public string? AccessToken { get; init; }
}

/// <summary>Checks sender binding and retains proof identifiers for the acceptance window in this resource replica.</summary>
public sealed class DpopAdmission(OAuthSettings options, TimeProvider time)
{
    private readonly object _lock = new();
    private readonly HashSet<(string Jkt, string Jti)> _uses = [];
    private readonly PriorityQueue<(string Jkt, string Jti), DateTimeOffset> _expiry = new();

    internal static DpopRequestCredential Extract(HttpRequest request)
    {
        if (request.Headers.Authorization is not { Count: 1 } values || values[0] is not { } value) return new();
        var split = value.IndexOf(' ');
        if (split <= 0 || split == value.Length - 1) return new();
        var scheme = value[..split];
        var token = value[(split + 1)..];
        if (token.Any(char.IsWhiteSpace)) return new();
        return new()
        {
            Scheme = scheme.Equals("DPoP", StringComparison.OrdinalIgnoreCase) ? "DPoP"
                : scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) ? "Bearer" : null,
            AccessToken = token
        };
    }

    internal async ValueTask ValidateAsync(HttpContext context, ClaimsPrincipal principal, ClientConnection connection, Uri origin)
    {
        var credential = context.Features.Get<DpopRequestCredential>() ?? Extract(context.Request);
        if (!DpopBinding.TryRead(principal, out var jkt)) throw Failure(context, "invalid_token");
        if (jkt is null)
        {
            if (credential.Scheme != "Bearer" || connection.Kind == ClientConnectionKind.ApiKey || connection.DpopJkt is not null)
                throw Failure(context, "invalid_token");
            return;
        }
        if (credential.Scheme != "DPoP" || credential.AccessToken is null
            || connection.Kind == ClientConnectionKind.Interactive && connection.DpopJkt != jkt)
            throw Failure(context, "invalid_token");
        // Only the request host's configured origin contributes scheme/host/port. PathBase and Path are the receiving route.
        var endpoint = new Uri(origin.GetLeftPart(UriPartial.Authority)
            + context.Request.PathBase.ToUriComponent() + context.Request.Path.ToUriComponent());
        var now = time.GetUtcNow();
        var proof = await DpopProof.ValidateAsync(context.Request.Headers["DPoP"].Select(x => x ?? "").ToArray(),
            context.Request.Method, endpoint, credential.AccessToken, now, options.Dpop);
        if (proof is null || proof.Jkt != jkt) throw Failure(context, "invalid_dpop_proof");
        lock (_lock)
        {
            while (_expiry.TryPeek(out var expired, out var expires) && expires <= now)
            {
                _expiry.Dequeue();
                _uses.Remove(expired);
            }
            var key = (proof.Jkt, proof.Jti);
            if (_uses.Contains(key)) throw Failure(context, "invalid_dpop_proof");
            if (_uses.Count >= options.Dpop.ResourceReplayCacheEntries)
                throw new OperationFailure(FailureCode.Unavailable, "The proof replay cache is at capacity.");
            _uses.Add(key);
            _expiry.Enqueue(key, now + options.Dpop.ProofMaximumAge + options.Dpop.ProofMaximumFutureSkew);
        }
    }

    internal static OperationFailure InvalidToken(HttpContext context, ClaimsPrincipal? principal)
    {
        if (Extract(context.Request).Scheme == "DPoP" || principal?.HasClaim(x => x.Type == OpenIddictConstants.Claims.Confirmation) == true)
            return Failure(context, "invalid_token");
        return new(FailureCode.Unauthenticated, "A valid credential for this resource is required.");
    }

    private static OperationFailure Failure(HttpContext context, string error)
    {
        context.Features.Set(new DpopAdmissionFailure { Error = error });
        return new(FailureCode.Unauthenticated, "A valid proof and credential binding are required.");
    }
}
