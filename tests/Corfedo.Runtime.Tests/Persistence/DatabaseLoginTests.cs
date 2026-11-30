using Corfedo.Runtime.Persistence;
using Microsoft.Extensions.Configuration;

namespace Corfedo.Runtime.Tests.Persistence;

[Trait("Category", "Unit")]
public sealed class DatabaseLoginTests
{
    [Theory]
    [InlineData("Host=db;Username=app;Password=inline-secret")]
    [InlineData("Host=db;Username=app;Passfile=pgpass")]
    public void A_password_file_beside_a_password_in_the_connection_string_is_refused_and_names_both_settings(string connectionString)
    {
        var error = Assert.Throws<InvalidOperationException>(() => new DatabaseLogin("Migration", connectionString, "password-file"));
        Assert.Contains("ConnectionStrings:Migration", error.Message, StringComparison.Ordinal);
        Assert.Contains("Database:PasswordFiles:Migration", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("inline-secret", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Configuration_names_each_connection_with_its_password_file()
    {
        var connections = DatabaseConnections.Read(Configuration(new()
        {
            ["ConnectionStrings:Corfedo"] = "Host=db;Username=app", ["Database:PasswordFiles:Corfedo"] = "runtime-password",
            ["ConnectionStrings:Authentication"] = "Host=db;Username=auth;Password=inline-secret"
        }));
        Assert.Equal(("Host=db;Username=app", "runtime-password"), (connections.Corfedo.ConnectionString, connections.Corfedo.PasswordFile));
        var authentication = connections.RequireAuthentication();
        Assert.Equal(("Host=db;Username=auth;Password=inline-secret", null), (authentication.ConnectionString, authentication.PasswordFile));
    }

    [Fact]
    public void Reading_the_connections_requires_the_runtime_connection_and_refuses_a_password_given_twice()
    {
        var missing = Assert.Throws<InvalidOperationException>(() => DatabaseConnections.Read(Configuration(new()
        {
            ["Database:PasswordFiles:Corfedo"] = "runtime-password"
        })));
        Assert.Equal("ConnectionStrings:Corfedo is required.", missing.Message);

        var twice = Assert.Throws<InvalidOperationException>(() => DatabaseConnections.Read(Configuration(new()
        {
            ["ConnectionStrings:Corfedo"] = "Host=db;Username=app",
            ["ConnectionStrings:Authentication"] = "Host=db;Username=auth;Password=inline-secret",
            ["Database:PasswordFiles:Authentication"] = "authentication-password"
        })));
        Assert.Contains("ConnectionStrings:Authentication", twice.Message, StringComparison.Ordinal);
        Assert.Contains("Database:PasswordFiles:Authentication", twice.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("inline-secret", twice.Message, StringComparison.Ordinal);

        var connections = DatabaseConnections.Read(Configuration(new() { ["ConnectionStrings:Corfedo"] = "Host=db;Username=app" }));
        Assert.Null(connections.Authentication);
        Assert.Throws<InvalidOperationException>(() => connections.RequireAuthentication());
    }

    private static IConfiguration Configuration(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();
}
