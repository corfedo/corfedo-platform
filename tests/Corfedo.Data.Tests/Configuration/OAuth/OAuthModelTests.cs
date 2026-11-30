using Corfedo.Data.Configuration;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Entities.OAuth;
using Corfedo.Data.Execution;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using OpenIddict.EntityFrameworkCore.Models;

namespace Corfedo.Data.Tests.Configuration.OAuth;

[Trait("Category", "Unit")]
public sealed class OAuthModelTests
{
    private static IModel Model()
    {
        using var db = new CorfedoDbContext(ProductDatabaseOptions.Create("Host=localhost;Database=model"), new() { Kind = DatabaseAccessKind.Migration });
        return db.GetService<IDesignTimeModel>().Model;
    }

    [Fact]
    public void Framework_entities_are_framework_owned_in_the_oauth_schema_without_product_columns()
    {
        var model = Model();
        foreach (var (type, table) in new (Type, string)[]
        {
            (typeof(OpenIddictEntityFrameworkCoreApplication<Guid>), "applications"), (typeof(OpenIddictEntityFrameworkCoreAuthorization<Guid>), "authorizations"),
            (typeof(OpenIddictEntityFrameworkCoreScope<Guid>), "scopes"), (typeof(OpenIddictEntityFrameworkCoreToken<Guid>), "tokens")
        })
        {
            var entity = model.FindEntityType(type)!;
            Assert.Equal(PersistenceClassification.FrameworkOwned, entity.ClassificationOf());
            Assert.Equal((table, "oauth"), (entity.GetTableName(), entity.GetSchema()));
            Assert.Contains(entity.GetDeclaredQueryFilters(), f => f.Key == CorfedoQueryFilters.IdentityAccess);
            Assert.DoesNotContain(entity.GetProperties(), p => p.Name is "TenantId" or "ActorId" or "ClientConnectionId" or "CapabilityCeiling");
        }
    }

    [Fact]
    public void Product_entities_are_classified_filtered_and_connected_to_framework_authorizations()
    {
        var model = Model();
        foreach (var type in new[] { typeof(ClientConnection), typeof(ClientConsent), typeof(TenantClientPolicy) })
        {
            var entity = model.FindEntityType(type)!;
            Assert.Equal(PersistenceClassification.TenantOwned, entity.ClassificationOf());
            Assert.Contains(entity.GetDeclaredQueryFilters(), f => f.Key == CorfedoQueryFilters.TenantIsolation);
        }
        // Only authorization completion may create these from the tenant-free identity scope, with an explicit tenant.
        Assert.All(new[] { typeof(ClientConnection), typeof(ClientConsent) }, type =>
            Assert.True(model.FindEntityType(type)!.FindAnnotation(PersistencePolicy.IdentityWritable)?.Value is true));
        Assert.Null(model.FindEntityType(typeof(TenantClientPolicy))!.FindAnnotation(PersistencePolicy.IdentityWritable));
        var replay = model.FindEntityType(typeof(ClientAssertionUse))!;
        Assert.Equal(PersistenceClassification.InstallationOperational, replay.ClassificationOf());
        Assert.Equal(["ClientId", "Jti"], replay.FindPrimaryKey()!.Properties.Select(p => p.Name));
        var connection = model.FindEntityType(typeof(ClientConnection))!;
        var authorization = connection.GetForeignKeys().Single(k => k.PrincipalEntityType.ClrType == typeof(OpenIddictEntityFrameworkCoreAuthorization<Guid>));
        Assert.Equal(DeleteBehavior.Cascade, authorization.DeleteBehavior);
        Assert.True(connection.GetIndexes().Single(i => i.Properties.Count == 1 && i.Properties[0].Name == "AuthorizationId").IsUnique);
        Assert.Contains(connection.GetForeignKeys(), k => k.PrincipalEntityType.ClrType.Name == "TenantMembership" && k.DeleteBehavior == DeleteBehavior.Restrict);
        Assert.True(connection.FindProperty(nameof(ClientConnection.Revision))!.IsConcurrencyToken);
    }
}
