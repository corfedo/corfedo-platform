using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Hosting;
using Corfedo.Data.Entities.Identity;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Testing.Hosting.Identity.OAuth;

public sealed record IssuedConnection(string AccessToken, string RefreshToken, Guid Connection, Guid Authorization, Guid Tenant)
{
    /// <summary>The browser session that authorized the connection.</summary>
    public Guid Session { get; init; }
}

public static class Flows
{
    /// <summary>
    /// A full human sign-in, authorization and code exchange through the production endpoints, on the workspace host of the tenant. The
    /// resource defaults to that host's API resource.
    /// </summary>
    public static async Task<IssuedConnection> AuthorizeAsync(OAuthWorld world, IssuerServer issuer, Guid tenant, Guid? actor = null,
        string scope = "corfedo:repositories:code:read offline_access", string? resource = null, string clientId = OAuthWorld.DefaultClientId, ResourceKindSelection? selection = null)
    {
        var origin = await world.OriginAsync(tenant);
        await issuer.WaitForHostAsync(origin.Host);
        using var browser = issuer.Client(host: origin.Host);
        using var client = issuer.Client(host: origin.Host);
        var session = await issuer.SignInAsync(browser, actor);
        var start = await OAuthClient.BeginAsync(browser, clientId, resource ?? WorkspaceResources.Api(origin).AbsoluteUri, scope);
        var response = await OAuthClient.SubmitAsync(browser, start, change: fields =>
        {
            fields["RepositoryMode"] = (selection ?? ResourceKindSelection.All).Mode.ToString();
            fields["SelectedRepositories"] = string.Join(',', selection?.Ids ?? []);
        });
        var code = OAuthClient.Code(response) ?? throw new InvalidOperationException($"No code: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        var tokens = await OAuthClient.ExchangeAsync(client, code, start.Verifier, clientId);
        if (!tokens.Succeeded) throw new InvalidOperationException("Exchange failed: " + tokens.Error);
        await using var db = world.Identity.SystemDb();
        var connection = await db.ClientConnections.IgnoreQueryFilters().Where(x => x.TenantId == tenant && x.ActorId == (actor ?? world.Identity.Actor))
            .OrderByDescending(x => x.CreatedAt).FirstAsync();
        return new(tokens.AccessToken!, tokens.RefreshToken ?? "", connection.ClientConnectionId, connection.AuthorizationId, tenant) { Session = session };
    }

    /// <summary>Changes the workspace's slug as the slug operation does; the previous slug stays an alias. Returns the new origin.</summary>
    public static async Task<Uri> RenameAsync(OAuthWorld world, Guid tenant, string slug)
    {
        await using var db = world.Identity.SystemDb();
        (await db.Tenants.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenant)).Slug = slug;
        db.TenantSlugs.Add(new() { Slug = slug, TenantId = tenant, CreatedAt = DateTimeOffset.UtcNow });
        Corfedo.Runtime.Changes.ChangeFeed.Record(db, Corfedo.Data.Entities.System.ChangeKind.TenantHost, tenant, null, 1);
        await db.SaveChangesAsync();
        return OAuthWorld.Hosting.WorkspaceOrigin(slug);
    }

    public static async Task<Guid> NewTenantAsync(OAuthWorld world, string name)
    {
        var tenant = Guid.NewGuid();
        await using (var db = world.Identity.SystemDb())
        {
            db.AddRange(new Tenant { TenantId = tenant, Name = name, Slug = $"t-{tenant:N}" }, new TenantAccessState { TenantId = tenant },
                new TenantSlug { Slug = $"t-{tenant:N}", TenantId = tenant, CreatedAt = DateTimeOffset.UtcNow },
                new TenantMembership { TenantId = tenant, ActorId = world.Identity.Actor });
            world.AddConnection(db, tenant);
            Corfedo.Runtime.Changes.ChangeFeed.Record(db, Corfedo.Data.Entities.System.ChangeKind.TenantHost, tenant, null, 1);
            await db.SaveChangesAsync();
        }
        return tenant;
    }
}
