using Corfedo.Contracts.Identity;
using System.Text.Json;
using Microsoft.AspNetCore;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Server;
using OpenIddict.Abstractions;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Corfedo.Identity.OAuth.Issuer;

/// <summary>Consumes token-endpoint proofs in the request transaction, with database-clock replay arbitration.</summary>
internal sealed class DpopTokenEndpoint(OAuthRequestTransaction transaction, OAuthSettings options, TimeProvider time,
    IOpenIddictApplicationManager applications) :
    IOpenIddictServerHandler<ProcessAuthenticationContext>, IOpenIddictServerHandler<HandleConfigurationRequestContext>
{
    internal const string ProofProperty = "Corfedo.DpopProof";

    public async ValueTask HandleAsync(ProcessAuthenticationContext context)
    {
        if (context.EndpointType != OpenIddictServerEndpointType.Token) return;
        var request = context.Transaction.GetHttpRequest();
        if (request is null || !request.Headers.ContainsKey("DPoP"))
        {
            var application = context.ClientId is { } clientId ? await applications.FindByClientIdAsync(clientId, context.CancellationToken) : null;
            if (application is not null && await applications.HasRequirementAsync(application,
                OpenIddictConstants.Requirements.Prefixes.Feature + "dpop", context.CancellationToken)) context.Reject("invalid_dpop_proof");
            return;
        }
        // The proof names the token endpoint of the request's workspace host.
        if (WorkspaceIssuer.Host(context.Transaction) is not { } host)
        {
            context.Reject("invalid_dpop_proof");
            return;
        }
        var proof = await DpopProof.ValidateAsync(request.Headers["DPoP"].Select(x => x ?? "").ToArray(),
            request.Method, new Uri(host.Origin, IssuerPaths.Token), null, time.GetUtcNow(), options.Dpop);
        if (proof is null)
        {
            context.Reject("invalid_dpop_proof");
            return;
        }
        await transaction.BeginAsync(context.CancellationToken);
        await transaction.LimitLockWaitAsync(context.CancellationToken);
        var expires = proof.IssuedAt + options.Dpop.ProofMaximumAge;
        // Cleanup uses the same clock: deleting an expired identifier cannot reopen its acceptance window.
        var inserted = await transaction.Db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO oauth.dpop_proof_uses ("Jkt", "Jti", "ExpiresAt") SELECT {proof.Jkt}, {proof.Jti}, {expires}
            WHERE {expires} > clock_timestamp() ON CONFLICT DO NOTHING
            """, context.CancellationToken);
        if (inserted != 1)
        {
            context.Reject("invalid_dpop_proof");
            return;
        }
        context.Transaction.SetProperty(ProofProperty, proof);
    }

    public ValueTask HandleAsync(HandleConfigurationRequestContext context)
    {
        context.Metadata["dpop_signing_alg_values_supported"] = JsonSerializer.SerializeToElement(new[] { "ES256" });
        return ValueTask.CompletedTask;
    }
}
