using Corfedo.Contracts.Execution;
using Corfedo.Testing.Postgres;
using Npgsql;

namespace Corfedo.Runtime.Tests.Execution;

[Trait("Category", "Integration")]
public sealed class DatabaseExhaustionTests
{
    // Npgsql's own exhaustion error is the input, so a change in how Npgsql reports a timed-out pool wait fails here.
    [Fact]
    public async Task A_timed_out_pool_wait_fails_as_unavailable_with_the_no_free_connections_text()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        await using var pool = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(database.ConnectionString)
            { MaxPoolSize = 1, Timeout = 1 }.ConnectionString);
        await using var held = await pool.OpenConnectionAsync(TestContext.Current.CancellationToken);
        var error = await Assert.ThrowsAsync<NpgsqlException>(async () => await pool.OpenConnectionAsync(TestContext.Current.CancellationToken));
        var failure = await OperationInvokerTests.InvokeFailingAsync(error);
        Assert.Equal(FailureCode.Unavailable, failure.Code);
        Assert.Equal("The database has no free connections.", failure.Message);
    }
}
