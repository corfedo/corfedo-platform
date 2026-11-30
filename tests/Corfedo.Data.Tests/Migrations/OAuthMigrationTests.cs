using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Execution;
using Corfedo.Testing.Postgres;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Data.Tests.Migrations;

[Trait("Category", "Integration")]
public sealed class OAuthMigrationTests
{
    private static readonly string[] OAuthTables =
        ["applications", "authorizations", "scopes", "tokens", "client_connections", "client_connection_repositories", "client_consents", "tenant_client_policies", "tenant_client_policy_groups", "client_assertion_uses", "authorization_interaction_uses", "dpop_proof_uses", "client_registration_windows"];

    [Fact]
    public async Task Fresh_database_matches_the_final_model()
    {
        await using var database = await PostgresDatabase.CreateEmptyAsync();
        await using var db = new CorfedoDbContext(ProductDatabaseOptions.Create(database.ConnectionString), new() { Kind = DatabaseAccessKind.Migration });
        await db.Database.MigrateAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(db.Database.HasPendingModelChanges());
        Assert.Equal(OAuthTables.Length, db.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM information_schema.tables WHERE table_schema = 'oauth'").AsEnumerable().Single());
    }
}
