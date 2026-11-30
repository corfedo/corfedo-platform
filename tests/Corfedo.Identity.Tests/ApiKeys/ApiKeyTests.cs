using System.Text.Json;
using Corfedo.Testing.Composition;
using Corfedo.Testing.Execution;
using Corfedo.Runtime.Execution;
using Corfedo.Identity.Composition;
using System.Security.Cryptography;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.OAuth;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Authorization;
using Corfedo.Identity.ApiKeys;
using Corfedo.Identity.ClientConnections;
using Corfedo.Testing.Catalog;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;
using OpenIddict.EntityFrameworkCore.Models;

namespace Corfedo.Identity.Tests.ApiKeys;

[Trait("Category", "Integration")]
public sealed class ApiKeyTests : IAsyncLifetime
{
    private OAuthWorld _world = null!;
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
    private readonly ApiKeyPublicKey _publicKey = Key();
    private CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _world = await OAuthWorld.CreateAsync();
    public async ValueTask DisposeAsync() => await _world.DisposeAsync();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Each_key_has_one_confidential_application_permanent_authorization_and_connection(bool serviceAccount)
    {
        var actor = serviceAccount ? await AddServiceAccountAsync() : _world.Identity.Actor;
        var first = await CreateAsync(actor: actor, expires: serviceAccount ? null : _now.AddDays(90));
        var second = await CreateAsync(actor: actor, expires: serviceAccount ? null : _now.AddDays(90));
        Assert.NotEqual(first.ClientId, second.ClientId);
        Assert.NotEqual(first.ClientConnectionId, second.ClientConnectionId);
        Assert.Matches("^ck_[A-Za-z0-9_-]{22}$", first.ClientId);
        Assert.Equal(_world.Identity.Tenant, first.TenantId);
        Assert.Equal(actor, first.ActorId);
        Assert.Equal(OAuthWorld.IssuerUri, first.ApiBaseUri);
        Assert.Equal(1, first.Revision);
        await using var db = _world.Identity.SystemDb();
        var application = await db.Set<OpenIddictEntityFrameworkCoreApplication<Guid>>().SingleAsync(x => x.ClientId == first.ClientId, Ct);
        Assert.Equal(OpenIddictConstants.ClientTypes.Confidential, application.ClientType);
        Assert.Contains("ft:dpop", application.Requirements!);
        Assert.Contains(OpenIddictConstants.Permissions.GrantTypes.ClientCredentials, application.Permissions!);
        Assert.DoesNotContain(OpenIddictConstants.Permissions.GrantTypes.RefreshToken, application.Permissions!);
        var key = Assert.Single(new JsonWebKeySet(application.JsonWebKeySet).Keys);
        Assert.False(key.HasPrivateKey);
        Assert.Equal(Base64UrlEncoder.Encode(key.ComputeJwkThumbprint()), first.KeyId);
        var authorization = await db.Set<OpenIddictEntityFrameworkCoreAuthorization<Guid>>().SingleAsync(x => x.Application!.Id == application.Id, Ct);
        Assert.Equal(OpenIddictConstants.AuthorizationTypes.Permanent, authorization.Type);
        Assert.Equal(OpenIddictConstants.Statuses.Valid, authorization.Status);
        Assert.Equal(actor.ToString("D"), authorization.Subject);
        var connection = await db.ClientConnectionsInScope().SingleAsync(x => x.ClientConnectionId == first.ClientConnectionId, Ct);
        Assert.Equal(authorization.Id, connection.AuthorizationId);
        Assert.Equal(ClientConnectionKind.ApiKey, connection.Kind);
        Assert.Null(connection.DpopJkt);
        Assert.Equal(_world.Identity.Actor, connection.CreatedByActorId);
        Assert.Equal(first.ExpiresAt, connection.AbsoluteExpiresAt);
        var audited = await db.AuditEvents.IgnoreQueryFilters().SingleAsync(x => x.Action == AuditActions.ApiKeyCreated.Name && x.SubjectKey == first.ClientConnectionId.ToString("D"), Ct);
        var detail = JsonSerializer.Deserialize<ApiKeyCreatedDetail>(audited.Detail!, JsonSerializerOptions.Web)!;
        Assert.Equal(connection.CapabilityCeiling, detail.Scopes);
        Assert.Equal((ConnectionRepositories.All, (int?)null, first.ExpiresAt), (detail.Repositories, detail.SelectedRepositories, detail.ExpiresAt));
        Assert.Null(detail.Networks);
        Assert.True(await db.ChangeFeed.IgnoreQueryFilters().AnyAsync(x => x.Kind == ChangeKind.ClientConnection && x.Key == first.ClientConnectionId.ToString("D") && x.Revision == 1, Ct));
    }

    [Theory]
    [InlineData("system")]
    [InlineData("inactive")]
    [InlineData("missing_membership")]
    [InlineData("foreign_tenant")]
    [InlineData("suspended_membership")]
    [InlineData("suspended_tenant")]
    [InlineData("missing_service_profile")]
    public async Task Unavailable_actors_or_tenant_bindings_cannot_create_keys(string scenario)
    {
        var actor = _world.Identity.Actor;
        await using (var db = _world.Identity.SystemDb())
        {
            if (scenario == "system")
            {
                actor = _world.SystemActor;
                db.Memberships.Add(new() { TenantId = _world.Identity.Tenant, ActorId = actor });
            }
            if (scenario == "inactive") (await db.Actors.SingleAsync(x => x.ActorId == actor, Ct)).State = ActorState.Disabled;
            if (scenario is "missing_membership" or "foreign_tenant") actor = _world.Identity.OtherActor;
            if (scenario == "foreign_tenant") db.Memberships.Add(new() { TenantId = _world.Identity.OtherTenant, ActorId = actor });
            if (scenario == "suspended_membership")
                (await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == _world.Identity.Tenant && x.ActorId == actor, Ct)).State = MembershipState.Suspended;
            if (scenario == "suspended_tenant") (await db.Tenants.IgnoreQueryFilters().SingleAsync(x => x.TenantId == _world.Identity.Tenant, Ct)).State = TenantState.Suspended;
            if (scenario == "missing_service_profile")
            {
                actor = Guid.NewGuid();
                db.Actors.Add(new() { ActorId = actor, Kind = ActorKind.ServiceAccount });
                db.Memberships.Add(new() { TenantId = _world.Identity.Tenant, ActorId = actor });
            }
            await db.SaveChangesAsync(Ct);
        }
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => CreateAsync(actor: actor, expires: _now.AddDays(1)))).Code);
        await using var verify = _world.Identity.SystemDb();
        Assert.Empty(await verify.Set<OpenIddictEntityFrameworkCoreApplication<Guid>>().ToArrayAsync(Ct));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(366)]
    public async Task Personal_keys_require_a_future_expiry_within_the_effective_maximum(int? days) =>
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() =>
            CreateAsync(expires: days is { } value ? _now.AddDays(value) : null))).Code);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Policy_denial_blocks_creation_and_service_maximum_bounds_optional_expiry(bool serviceAccount)
    {
        var actor = serviceAccount ? await AddServiceAccountAsync() : _world.Identity.Actor;
        await using (var db = _world.Identity.SystemDb())
        {
            db.ClientPolicies.Add(new() { TenantId = _world.Identity.Tenant, PersonalApiKeys = ApiKeyPolicySetting.Disabled,
                ServiceApiKeyMaxLifetimeSeconds = 86400 });
            await db.SaveChangesAsync(Ct);
        }
        if (!serviceAccount)
            Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => CreateAsync(expires: _now.AddDays(1)))).Code);
        else
        {
            var unbounded = await CreateAsync(actor: actor, expires: null);
            Assert.Null(unbounded.ExpiresAt);
            await CreateAsync(actor: actor, expires: _now.AddDays(1));
            Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => CreateAsync(actor: actor, expires: _now.AddDays(2)))).Code);
        }
    }

    [Theory]
    [InlineData("RSA", "P-256", false)]
    [InlineData("EC", "P-384", false)]
    [InlineData("EC", "P-256", true)]
    public async Task Unsupported_or_invalid_public_points_are_rejected(string kty, string curve, bool invalidPoint)
    {
        var key = _publicKey with { Kty = kty, Crv = curve };
        if (invalidPoint) key = key with { X = Base64UrlEncoder.Encode(new byte[32]), Y = Base64UrlEncoder.Encode(new byte[32]) };
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => CreateAsync(expires: _now.AddDays(1), key: key))).Code);
    }

    [Fact]
    public async Task Unknown_or_duplicate_capabilities_AI_without_code_read_and_only_unavailable_repositories_are_rejected()
    {
        foreach (var scopes in new string[][] { [], ["openid"], [ClientScopes.RepositoriesCodeRead, ClientScopes.RepositoriesCodeRead],
            [ClientScopes.RepositoriesCodeRead, "offline_access"], [ClientScopes.RepositoriesCodeRead, "corfedo:repositories:metadata:read"],
            [ClientScopes.AiInvoke], [ClientScopes.AiInvoke, ClientScopes.RepositoriesDependenciesRead] })
            Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => CreateAsync(expires: _now.AddDays(1), capabilities: scopes))).Code);
        var unavailable = await CatalogTestData.AddRepositoryAsync(_world.Identity);
        var only = new ResourceKindSelection { Mode = ResourceSelectionMode.Only, Ids = [unavailable] };
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => CreateAsync(expires: _now.AddDays(1), selection: only))).Code);
    }

    [Fact]
    public async Task Keys_select_repositories_where_the_person_holds_any_of_their_repository_permissions()
    {
        var securityOnly = await CatalogTestData.AddRepositoryAsync(_world.Identity, external: "security");
        var reader = await CatalogTestData.AddRepositoryAsync(_world.Identity, external: "reader");
        await using (var db = _world.Identity.TenantDb())
        {
            db.RepositoryActorGrants.AddRange(
                new RepositoryActorGrant { TenantId = _world.Identity.Tenant, ActorId = _world.Identity.Actor, RepositoryId = securityOnly, Role = RepositoryRole.SecurityReader },
                new RepositoryActorGrant { TenantId = _world.Identity.Tenant, ActorId = _world.Identity.Actor, RepositoryId = reader, Role = RepositoryRole.Reader });
            await db.SaveChangesAsync(Ct);
        }
        var both = new ResourceKindSelection { Mode = ResourceSelectionMode.Only, Ids = [securityOnly, reader] };
        await CreateAsync(expires: _now.AddDays(1), capabilities: [ClientScopes.RepositoriesCodeRead, ClientScopes.RepositoriesSecurityRead], selection: both);
        await CreateAsync(expires: _now.AddDays(1), capabilities: [ClientScopes.RepositoriesDependenciesRead], selection: both);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => CreateAsync(expires: _now.AddDays(1),
            capabilities: [ClientScopes.RepositoriesCodeRead], selection: both))).Code);
        var page = await _world.OperatorServicesAsync(services => ConnectionRepositorySelection.ListAsync(services.GetRequiredService<CorfedoDbContext>(),
            _world.Identity.Tenant, _world.Identity.Actor, [ClientScopes.RepositoriesCodeRead, ClientScopes.AiInvoke], null, null, null, Ct));
        Assert.Equal([reader], page.Repositories.Select(x => x.RepositoryId));
    }

    [Fact]
    public async Task Repository_choices_search_names_and_page_in_name_order()
    {
        // Mixed case and an ID order unlike the name order: the listing orders lowercased names, then IDs.
        var names = Enumerable.Range(0, ConnectionRepositorySelection.PageSize + 5).Select(i => (i % 2 == 0 ? "Repo-" : "repo-") + (204 - i).ToString("000")).ToArray();
        await using (var db = _world.Identity.SystemDb())
        {
            var rows = names.Select((name, i) => new Repository { TenantId = _world.Identity.Tenant, CurrentName = name, ForgeOrigin = "https://forge.test",
                ExternalRepositoryId = "order-" + i, CloneUrl = "https://forge.test/" + i }).ToArray();
            db.Repositories.AddRange(rows);
            await db.SaveChangesAsync(Ct);
            db.RepositoryActorGrants.AddRange(rows.Select(x => new RepositoryActorGrant { TenantId = _world.Identity.Tenant, ActorId = _world.Identity.Actor,
                RepositoryId = x.RepositoryId, Role = RepositoryRole.Reader }));
            await db.SaveChangesAsync(Ct);
        }
        string[] scopes = [ClientScopes.RepositoriesCodeRead];
        Task<RepositorySelectionPage> List(string? query, string? cursor, string[]? requested = null) => _world.OperatorServicesAsync(services =>
            ConnectionRepositorySelection.ListAsync(services.GetRequiredService<CorfedoDbContext>(), _world.Identity.Tenant, _world.Identity.Actor,
                requested ?? scopes, query, cursor, null, Ct));
        var first = await List(null, null);
        var second = await List(null, first.NextCursor);
        Assert.Null(second.NextCursor);
        Assert.Equal(names.OrderBy(x => x.ToLowerInvariant(), StringComparer.Ordinal), [.. first.Repositories.Concat(second.Repositories).Select(x => x.Name)]);
        Assert.Equal(ConnectionRepositorySelection.PageSize, first.Repositories.Count);
        Assert.Equal(["Repo-110", "repo-111", "Repo-112", "repo-113", "Repo-114", "repo-115", "Repo-116", "repo-117", "Repo-118", "repo-119"],
            (await List(" REPO-11 ", null)).Repositories.Select(x => x.Name));
        Assert.Empty((await List("repo%", null)).Repositories);
        foreach (var other in new Func<Task>[] { () => List("repo", first.NextCursor), () => List(null, first.NextCursor, [ClientScopes.RepositoriesDependenciesRead]),
            () => List(new string('a', ConnectionRepositorySelection.MaximumQueryLength + 1), null) })
            Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(other)).Code);
    }

    [Fact]
    public async Task All_is_a_ceiling_and_current_repository_grants_change_access_without_changing_the_key()
    {
        var key = await CreateAsync(expires: _now.AddDays(1));
        await using var db = _world.Identity.TenantDb();
        var repository = CatalogTestData.NewRepository(_world.Identity.Tenant, "example");
        db.Repositories.Add(repository);
        await db.SaveChangesAsync(Ct);
        var available = ProductAccessQueries.Repositories(db, _world.Identity.Tenant, _world.Identity.Actor)
            .Where(x => ((long)x.Permissions & (long)RepositoryPermissions.CodeRead) != 0);
        Assert.Empty(await available.ToArrayAsync(Ct));
        var grant = new RepositoryActorGrant { TenantId = _world.Identity.Tenant, ActorId = _world.Identity.Actor, RepositoryId = repository.RepositoryId, Role = RepositoryRole.Reader };
        db.RepositoryActorGrants.Add(grant);
        await db.SaveChangesAsync(Ct);
        Assert.Equal(repository.RepositoryId, Assert.Single(await available.ToArrayAsync(Ct)).RepositoryId);
        var stored = await db.ClientConnections.SingleAsync(x => x.ClientConnectionId == key.ClientConnectionId, Ct);
        Assert.Equal(RepositorySelectionMode.All, stored.RepositorySelection);
        Assert.Equal(1, stored.Revision);
        // Existing-row write validation requires loading the grant in this operation before deleting it.
        db.RepositoryActorGrants.Remove(await db.RepositoryActorGrants.SingleAsync(Ct));
        await db.SaveChangesAsync(Ct);
        Assert.Empty(await available.ToArrayAsync(Ct));
        Assert.Equal(1, stored.Revision);
    }

    [Fact]
    public async Task Caller_rollback_removes_framework_rows_connection_audit_and_feed()
    {
        await _world.OperatorServicesAsync(async services =>
        {
            var db = services.GetRequiredService<CorfedoDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync(Ct);
            await CreateInScopeAsync(services, expires: _now.AddDays(1));
            await db.SaveChangesAsync(Ct);
            await transaction.RollbackAsync(Ct);
            return 0;
        });
        await using var verify = _world.Identity.SystemDb();
        Assert.Empty(await verify.Set<OpenIddictEntityFrameworkCoreApplication<Guid>>().ToArrayAsync(Ct));
        Assert.Empty(await verify.Set<OpenIddictEntityFrameworkCoreAuthorization<Guid>>().ToArrayAsync(Ct));
        Assert.Empty(await verify.ClientConnectionsInScope().ToArrayAsync(Ct));
        Assert.False(await verify.AuditEvents.IgnoreQueryFilters().AnyAsync(x => x.Action == "oauth.api_key.created", Ct));
        Assert.False(await verify.ChangeFeed.IgnoreQueryFilters().AnyAsync(x => x.Kind == ChangeKind.ClientConnection, Ct));
    }

    [Fact]
    public async Task Gateway_database_role_can_create_a_key_with_an_explicit_repository_selection()
    {
        var repositoryId = await CatalogTestData.AddRepositoryAsync(_world.Identity);
        await using (var db = _world.Identity.TenantDb())
        {
            db.RepositoryActorGrants.Add(new() { TenantId = _world.Identity.Tenant, ActorId = _world.Identity.Actor,
                RepositoryId = repositoryId, Role = RepositoryRole.Reader });
            await db.SaveChangesAsync(Ct);
        }
        var connection = await _world.Database.CreateRuntimeConnectionAsync();
        using var host = ComponentHost.Build<OAuthStores>(new Dictionary<string, string?> { ["ConnectionStrings:Corfedo"] = connection },
            // A process hosting no operations; the stores run in the fixture actor's invocation within its tenant.
            services => services.AddLogging().AddSingleton(new HostedOwners([])).AddSingleton(new OperationCatalogue([])));
        await using var scope = host.Services.CreateAsyncScope();
        ActorOperation.Bind(scope.ServiceProvider, _world.Identity.Authority);
        var dbInScope = scope.ServiceProvider.GetRequiredService<CorfedoDbContext>();
        await using var transaction = await dbInScope.Database.BeginTransactionAsync(Ct);
        var created = await CreateInScopeAsync(scope.ServiceProvider, expires: _now.AddDays(1), selection: new() { Mode = ResourceSelectionMode.Only, Ids = [repositoryId] });
        await dbInScope.SaveChangesAsync(Ct);
        await transaction.CommitAsync(Ct);
        Assert.Single(await dbInScope.ClientConnectionRepositories.ToArrayAsync(Ct));
        Assert.True(await dbInScope.ClientConnections.AnyAsync(x => x.ClientConnectionId == created.ClientConnectionId, Ct));
        await transaction.DisposeAsync();
        await using var rotationTransaction = await dbInScope.Database.BeginTransactionAsync(Ct);
        var rotated = await ApiKeyProvisioning.ReplaceKeysAsync(dbInScope, scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>(),
            scope.ServiceProvider.GetRequiredService<ClientConnectionRevocation>(), created.ClientConnectionId, [], [Key()], 1,
            scope.ServiceProvider.GetRequiredService<AuditLog>(), Source, _now, Ct);
        Assert.Equal(2, rotated.Revision);
        await dbInScope.SaveChangesAsync(Ct);
        await rotationTransaction.CommitAsync(Ct);
    }

    private Task<ApiKeyCreated> CreateAsync(Guid? actor = null, DateTimeOffset? expires = null, ApiKeyPublicKey? key = null,
        IReadOnlyList<string>? capabilities = null, ResourceKindSelection? selection = null) => _world.OperatorServicesAsync(async services =>
        {
            var db = services.GetRequiredService<CorfedoDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync(Ct);
            var created = await CreateInScopeAsync(services, actor, expires, key, capabilities, selection);
            await db.SaveChangesAsync(Ct);
            await transaction.CommitAsync(Ct);
            return created;
        });

    [Fact]
    public async Task Rotation_assigns_thumbprint_ids_supports_two_keys_and_checks_the_connection_revision()
    {
        var created = await CreateAsync(expires: _now.AddDays(1));
        var replacement = Key();
        var overlap = await ReplaceAsync([created.KeyId], [replacement], 1);
        Assert.Equal(2, overlap.Revision);
        Assert.Contains(created.KeyId, overlap.KeyIds);
        Assert.Equal(2, overlap.KeyIds.Distinct().Count());
        Assert.Equal(FailureCode.RevisionChanged, (await Assert.ThrowsAsync<OperationFailure>(() => ReplaceAsync([overlap.KeyIds.Single(x => x != created.KeyId)], [], 1))).Code);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => ReplaceAsync(["unknown"], [], 2))).Code);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => ReplaceAsync([created.KeyId, created.KeyId], [], 2))).Code);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => ReplaceAsync([], [_publicKey], 2))).Code);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => ReplaceAsync([created.KeyId], [replacement], 2))).Code);
        var retired = await ReplaceAsync([overlap.KeyIds.Single(x => x != created.KeyId)], [], 2);
        Assert.Equal(3, retired.Revision);
        Assert.DoesNotContain(created.KeyId, retired.KeyIds);
        await using var db = _world.Identity.SystemDb();
        Assert.True(await db.ValidAuthorizationIds().ContainsAsync((await db.ClientConnectionsInScope().SingleAsync(Ct)).AuthorizationId, Ct));
        Assert.Equal(2, await db.AuditEvents.IgnoreQueryFilters().CountAsync(x => x.Action == "oauth.api_key.keys_changed", Ct));
        foreach (var invalid in new ApiKeyPublicKey[][] { [], [_publicKey, replacement, Key()], [_publicKey, _publicKey] })
            Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => ReplaceAsync([], invalid, 3))).Code);

        Task<ReplaceApiKeyPublicKeysResponse> ReplaceAsync(IReadOnlyList<string> retained, IReadOnlyList<ApiKeyPublicKey> keys, long expected) => _world.OperatorServicesAsync(async services =>
        {
            var scopedDb = services.GetRequiredService<CorfedoDbContext>();
            await using var transaction = await scopedDb.Database.BeginTransactionAsync(Ct);
            var changed = await ApiKeyProvisioning.ReplaceKeysAsync(scopedDb, services.GetRequiredService<IOpenIddictApplicationManager>(),
                services.GetRequiredService<ClientConnectionRevocation>(), created.ClientConnectionId, retained, keys, expected,
                services.GetRequiredService<AuditLog>(), Source, _now, Ct);
            await scopedDb.SaveChangesAsync(Ct);
            await transaction.CommitAsync(Ct);
            return changed;
        });
    }

    [Fact]
    public async Task Revocation_retires_endpoint_and_grant_permissions_and_retains_public_keys_for_status()
    {
        var first = await CreateAsync(expires: _now.AddDays(1));
        var second = await CreateAsync(expires: _now.AddDays(1));
        await _world.OperatorServicesAsync(async services =>
        {
            var db = services.GetRequiredService<CorfedoDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync(Ct);
            var revocation = services.GetRequiredService<ClientConnectionRevocation>();
            var connection = (await revocation.LockAsync(first.ClientConnectionId, Ct))!;
            Assert.True(await ApiKeyProvisioning.RevokeLockedAsync(db, services.GetRequiredService<IOpenIddictApplicationManager>(),
                revocation, connection, Source, ConnectionRevocationCause.Requested, Ct));
            Assert.False(await ApiKeyProvisioning.RevokeLockedAsync(db, services.GetRequiredService<IOpenIddictApplicationManager>(),
                revocation, connection, Source, ConnectionRevocationCause.Requested, Ct));
            await db.SaveChangesAsync(Ct);
            await transaction.CommitAsync(Ct);
            return 0;
        });
        await using var verify = _world.Identity.SystemDb();
        var applications = await verify.Set<OpenIddictEntityFrameworkCoreApplication<Guid>>().ToArrayAsync(Ct);
        var revoked = Assert.Single(applications, x => x.ClientId == first.ClientId);
        Assert.Equal(first.KeyId, Assert.Single(new JsonWebKeySet(revoked.JsonWebKeySet).Keys).Kid);
        Assert.Equal(OpenIddictConstants.ClientTypes.Confidential, revoked.ClientType);
        Assert.DoesNotContain(OpenIddictConstants.Permissions.Endpoints.Token, revoked.Permissions!);
        Assert.DoesNotContain(OpenIddictConstants.Permissions.GrantTypes.ClientCredentials, revoked.Permissions!);
        Assert.DoesNotContain(OpenIddictConstants.Permissions.Prefixes.Resource, revoked.Permissions!);
        var connections = await verify.ClientConnectionsInScope().ToArrayAsync(Ct);
        var firstConnection = Assert.Single(connections, x => x.ClientConnectionId == first.ClientConnectionId);
        var secondConnection = Assert.Single(connections, x => x.ClientConnectionId == second.ClientConnectionId);
        Assert.Equal(2, firstConnection.Revision);
        Assert.Equal(1, secondConnection.Revision);
        Assert.False(await verify.ValidAuthorizationIds().ContainsAsync(firstConnection.AuthorizationId, Ct));
        Assert.True(await verify.ValidAuthorizationIds().ContainsAsync(secondConnection.AuthorizationId, Ct));
        // An API key keeps its own label and references no app.
        var revokedAudit = Assert.Single(await verify.AuditEvents.IgnoreQueryFilters().Where(x => x.Action == AuditActions.ConnectionRevoked.Name).ToArrayAsync(Ct));
        Assert.Equal(firstConnection.Label, revokedAudit.SubjectLabel);
        Assert.False(await verify.AuditEventReferences.IgnoreQueryFilters().AnyAsync(x => x.AuditEventId == revokedAudit.AuditEventId
            && x.Role == AuditReferenceRole.Client, Ct));
        Assert.Single(await verify.ChangeFeed.IgnoreQueryFilters().Where(x => x.Kind == ChangeKind.ClientConnection
            && x.Key == firstConnection.ClientConnectionId.ToString("D") && x.Revision > 1).ToArrayAsync(Ct));
        var applicationRevision = revoked.ConcurrencyToken;
        Assert.False(await _world.OperatorServicesAsync(async services =>
        {
            var db = services.GetRequiredService<CorfedoDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync(Ct);
            var revocation = services.GetRequiredService<ClientConnectionRevocation>();
            var connection = (await revocation.LockAsync(first.ClientConnectionId, Ct))!;
            var result = await ApiKeyProvisioning.RevokeLockedAsync(db, services.GetRequiredService<IOpenIddictApplicationManager>(),
                revocation, connection, Source, ConnectionRevocationCause.Requested, Ct);
            await db.SaveChangesAsync(Ct);
            await transaction.CommitAsync(Ct);
            return result;
        }));
        await verify.Entry(revoked).ReloadAsync(Ct);
        await verify.Entry(firstConnection).ReloadAsync(Ct);
        Assert.Equal(applicationRevision, revoked.ConcurrencyToken);
        Assert.Equal(2, firstConnection.Revision);
        Assert.Single(await verify.AuditEvents.IgnoreQueryFilters().Where(x => x.Action == AuditActions.ConnectionRevoked.Name).ToArrayAsync(Ct));
        var failure = await Assert.ThrowsAsync<OperationFailure>(() => _world.OperatorServicesAsync(async services =>
        {
            var db = services.GetRequiredService<CorfedoDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync(Ct);
            return await ApiKeyProvisioning.ReplaceKeysAsync(db, services.GetRequiredService<IOpenIddictApplicationManager>(),
                services.GetRequiredService<ClientConnectionRevocation>(), first.ClientConnectionId, [], [Key()], 2,
                services.GetRequiredService<AuditLog>(), Source, _now, Ct);
        }));
        Assert.Equal(FailureCode.Conflict, failure.Code);
    }

    // The key's creator: a member's browser invocation.
    private AuditSource Source => AuditSource.Invocation(_world.Identity.Authority);

    private Task<ApiKeyCreated> CreateInScopeAsync(IServiceProvider services, Guid? actor = null, DateTimeOffset? expires = null,
        ApiKeyPublicKey? key = null, IReadOnlyList<string>? capabilities = null, ResourceKindSelection? selection = null) =>
        ApiKeyProvisioning.CreateAsync(services.GetRequiredService<CorfedoDbContext>(), services.GetRequiredService<IOpenIddictApplicationManager>(),
            services.GetRequiredService<IOpenIddictAuthorizationManager>(), new(), OAuthWorld.Hosting, services.GetRequiredService<AuditLog>(),
            Source, _world.Identity.Tenant, actor ?? _world.Identity.Actor, "Test key", capabilities ?? [ClientScopes.RepositoriesCodeRead],
            selection ?? ResourceKindSelection.All, key ?? _publicKey, expires, null, _now, Ct);

    private async Task<Guid> AddServiceAccountAsync()
    {
        var actor = Guid.NewGuid();
        await using var db = _world.Identity.SystemDb();
        db.AddRange(new Actor { ActorId = actor, Kind = ActorKind.ServiceAccount }, new TenantMembership { TenantId = _world.Identity.Tenant, ActorId = actor },
            new ServiceAccount { ActorId = actor, TenantId = _world.Identity.Tenant, Name = "Automation", CreatedByActorId = _world.Identity.Actor, CreatedAt = _now });
        await db.SaveChangesAsync(Ct);
        return actor;
    }

    private static ApiKeyPublicKey Key()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var point = key.ExportParameters(false).Q;
        return new() { Kty = "EC", Crv = "P-256", X = Base64UrlEncoder.Encode(point.X!), Y = Base64UrlEncoder.Encode(point.Y!) };
    }
}
