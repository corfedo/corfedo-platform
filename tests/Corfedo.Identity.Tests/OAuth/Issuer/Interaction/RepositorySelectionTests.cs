using System.Net;
using System.Text.RegularExpressions;
using Corfedo.Contracts.Authorization;
using Corfedo.Identity.ClientConnections;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.OAuth;
using Corfedo.Testing.Catalog;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.Tests.OAuth.Issuer.Interaction;

[Trait("Category", "Integration")]
public sealed partial class RepositorySelectionTests
{
    [Fact]
    public async Task Consent_picker_pages_only_eligible_repositories_and_preserves_choices_across_pages()
    {
        await using var world = await OAuthWorld.CreateAsync();
        var identity = world.Identity;
        var hidden = await CatalogTestData.AddRepositoryAsync(identity, external: "hidden");
        var foreign = await CatalogTestData.AddRepositoryAsync(identity, tenant: identity.OtherTenant, external: "foreign");
        long[] ids;
        await using (var db = identity.TenantDb())
        {
            var repositories = Enumerable.Range(0, 102).Select(i => CatalogTestData.NewRepository(identity.Tenant, "eligible-" + i)).ToArray();
            db.Repositories.AddRange(repositories); await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            // The picker lists repositories by lowercased name, then ID.
            ids = repositories.OrderBy(x => x.CurrentName.ToLowerInvariant(), StringComparer.Ordinal).ThenBy(x => x.RepositoryId).Select(x => x.RepositoryId).ToArray();
            db.RepositoryActorGrants.AddRange(ids.Select(id => new RepositoryActorGrant
                { TenantId = identity.Tenant, ActorId = identity.Actor, RepositoryId = id, Role = RepositoryRole.Reader }));
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await world.RegisterClientAsync();
        var issuer = await world.StartIssuerAsync(); using var browser = issuer.Client();
        await issuer.SignInAsync(browser);
        var start = await OAuthClient.BeginAsync(browser);
        var first = await OAuthClient.SubmitAsync(browser, start, decision: "first");
        var firstHtml = await first.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(first.StatusCode == HttpStatusCode.OK, firstHtml);
        Assert.Equal(ids.Take(100), Choices(firstHtml));
        Assert.DoesNotContain(hidden, Choices(firstHtml)); Assert.DoesNotContain(foreign, Choices(firstHtml));
        var second = await OAuthClient.SubmitAsync(browser, start with { Html = firstHtml }, decision: "repositories",
            change: fields => { fields["RepositoryMode"] = "Only"; fields["PageRepositories"] = ids[0].ToString(); });
        var secondHtml = await second.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(second.StatusCode == HttpStatusCode.OK, secondHtml);
        Assert.Equal(ids.Skip(100), Choices(secondHtml));
        Assert.Equal(ids[0].ToString(), OAuthClient.HiddenFields(secondHtml)["SelectedRepositories"]);
        var back = await OAuthClient.SubmitAsync(browser, start with { Html = secondHtml }, decision: "first",
            change: fields => { fields["RepositoryMode"] = "Only"; fields["PageRepositories"] = ids[^1].ToString(); });
        var backHtml = await back.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(back.StatusCode == HttpStatusCode.OK, backHtml);
        Assert.Equal(ids[^1].ToString(), OAuthClient.HiddenFields(backHtml)["SelectedRepositories"]);
        Assert.Matches($"name=\"PageRepositories\" value=\"{ids[0]}\" checked", backHtml);
        var complete = await OAuthClient.SubmitAsync(browser, start with { Html = backHtml },
            change: fields => { fields["RepositoryMode"] = "Only"; fields["PageRepositories"] = ids[0].ToString(); });
        var code = OAuthClient.Code(complete); Assert.NotNull(code);
        using var client = issuer.Client();
        var tokens = await OAuthClient.ExchangeAsync(client, code, start.Verifier);
        Assert.True(tokens.Succeeded, tokens.Error);
        var refreshed = await OAuthClient.RefreshAsync(client, tokens.RefreshToken!);
        Assert.True(refreshed.Succeeded, refreshed.Error);
        await using var check = identity.SystemDb();
        Assert.Equal(RepositorySelectionMode.Only, (await check.ClientConnections.IgnoreQueryFilters().SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).RepositorySelection);
        Assert.Equal(new[] { ids[0], ids[^1] }, await check.ClientConnectionRepositories.IgnoreQueryFilters().OrderBy(x => x.RepositoryId).Select(x => x.RepositoryId).ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Consent_rejects_unknown_foreign_hidden_malformed_and_excessive_selections_without_creating_connections()
    {
        await using var world = await OAuthWorld.CreateAsync();
        var identity = world.Identity;
        var hidden = await CatalogTestData.AddRepositoryAsync(identity);
        var foreign = await CatalogTestData.AddRepositoryAsync(identity, tenant: identity.OtherTenant);
        await world.RegisterClientAsync();
        var issuer = await world.StartIssuerAsync(); using var browser = issuer.Client();
        await issuer.SignInAsync(browser);
        var start = await OAuthClient.BeginAsync(browser);
        foreach (var (mode, selected) in new[] { ("Unknown", ""), ("Only", "0"), ("Only", "-1"), ("Only", "9223372036854775808"),
            ("Only", long.MaxValue.ToString()), ("Only", hidden.ToString()), ("Only", foreign.ToString()),
            ("Only", string.Join(',', Enumerable.Repeat(hidden, 10_001))) })
        {
            using var response = await OAuthClient.SubmitAsync(browser, start, change: fields =>
            { fields["RepositoryMode"] = mode; fields["SelectedRepositories"] = selected; });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Null(OAuthClient.Code(response));
        }
        await using var db = identity.SystemDb();
        Assert.Empty(await db.ClientConnections.IgnoreQueryFilters().ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(await db.ClientConnectionRepositories.IgnoreQueryFilters().ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(await db.AuthorizationInteractionUses.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(await db.AuditEvents.IgnoreQueryFilters().Where(x => x.Action == "oauth.connection.authorized").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Consent_rechecks_access_after_picker_and_service_provisioning_uses_the_same_product_entitlements()
    {
        await using var world = await OAuthWorld.CreateAsync();
        var identity = world.Identity;
        var repository = await CatalogTestData.AddRepositoryAsync(identity);
        await using (var db = identity.TenantDb())
        {
            (await db.Tenants.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).BaseRepositoryRole = BaseRepositoryRole.Reader;
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await world.RegisterClientAsync();
        var issuer = await world.StartIssuerAsync(); using var browser = issuer.Client();
        await issuer.SignInAsync(browser);
        var start = await OAuthClient.BeginAsync(browser);
        var picker = await OAuthClient.SubmitAsync(browser, start, decision: "first");
        Assert.Equal([repository], Choices(await picker.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)));
        await using (var db = identity.TenantDb())
        {
            (await db.Tenants.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).BaseRepositoryRole = BaseRepositoryRole.None;
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        var denied = await OAuthClient.SubmitAsync(browser, start, change: fields =>
        { fields["RepositoryMode"] = "Only"; fields["SelectedRepositories"] = repository.ToString(); });
        Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        var actor = await ApiKeyWorld.AddServiceAccountAsync(world, identity.Tenant, "Selection");
        var scopes = new[] { Corfedo.Contracts.Identity.ClientScopes.RepositoriesCodeRead };
        var selection = new ResourceKindSelection { Mode = ResourceSelectionMode.Only, Ids = [repository, repository] };
        using var key = new ApiKeySigningKey();
        Assert.Empty((await world.OperatorAsync((_, db) => ConnectionRepositorySelection.ListAsync(db, identity.Tenant, actor, scopes, null, null, null, default))).Repositories);
        var failure = await Assert.ThrowsAsync<OperationFailure>(() => ApiKeyWorld.CreateAsync(world, "Selection", identity.Tenant, key, actor, selection));
        Assert.Equal(FailureCode.PermissionDenied, failure.Code);
        await using (var db = identity.SystemDb())
        {
            db.RepositoryActorGrants.Add(new() { TenantId = identity.Tenant, ActorId = actor, RepositoryId = repository, Role = RepositoryRole.Reader });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        Assert.Equal(repository, Assert.Single((await world.OperatorAsync((_, db) => ConnectionRepositorySelection.ListAsync(db, identity.Tenant, actor, scopes, null, null, null, default))).Repositories).RepositoryId);
        var created = await ApiKeyWorld.CreateAsync(world, "Selection", identity.Tenant, key, actor, selection);
        await using var check = identity.SystemDb();
        Assert.Equal(RepositorySelectionMode.Only, (await check.ClientConnections.IgnoreQueryFilters().SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).RepositorySelection);
        Assert.Equal(repository, (await check.ClientConnectionRepositories.IgnoreQueryFilters().SingleAsync(x => x.ClientConnectionId == created.ClientConnectionId, cancellationToken: TestContext.Current.CancellationToken)).RepositoryId);
    }

    private static long[] Choices(string html) => RepositoryCheckbox().Matches(html).Select(match => long.Parse(match.Groups[1].Value)).ToArray();
    [GeneratedRegex("name=\"PageRepositories\" value=\"([0-9]+)\"")]
    private static partial Regex RepositoryCheckbox();
}
