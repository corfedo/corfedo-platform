using Corfedo.Contracts.Integrations;
using Corfedo.Data.Entities.Ai;
using Corfedo.Features.Integrations.Conversations;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Integrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Features.Tests.Integrations;

[Trait("Category", "Integration")]
public sealed class IntegrationConversationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_thread_continues_its_conversation_until_the_access_revision_advances_the_conversation_is_deleted_or_the_installation_is_removed()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await AccessTestHost.BuildAsync(fixture.Database, TestOperations.Gateway);
        await host.StartAsync(Ct);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var installation = await IntegrationTestData.InstallAsync(fixture);
        var thread = new ExternalThread { InstallationId = installation.InstallationId, ChannelId = "D0ADA", ThreadId = "1729.0001", ActorId = fixture.Actor };
        var first = await ConversationAsync(fixture);
        var second = await ConversationAsync(fixture);

        await using (var db = fixture.TenantDb())
        {
            Assert.Null(await ConversationBindings.FindAsync(db, thread, 1, Ct));
            await ConversationBindings.BindAsync(db, fixture.Tenant, thread, first, 1, DateTimeOffset.UtcNow, Ct);
            Assert.Equal(first, await ConversationBindings.FindAsync(db, thread, 1, Ct));
            // Another actor in the same thread has its own conversation.
            Assert.Null(await ConversationBindings.FindAsync(db, thread with { ActorId = fixture.OtherActor }, 1, Ct));
            // A narrowed selection advances the access revision: the next request starts a new conversation and rebinds the thread.
            Assert.Null(await ConversationBindings.FindAsync(db, thread, 2, Ct));
            await ConversationBindings.BindAsync(db, fixture.Tenant, thread, second, 2, DateTimeOffset.UtcNow, Ct);
            Assert.Equal(second, await ConversationBindings.FindAsync(db, thread, 2, Ct));
            Assert.Equal(1, await db.IntegrationConversationBindings.CountAsync(Ct));
        }

        Assert.Equal(1, await gateway.InvokeSystemAsync(new UnbindConversation { TenantId = fixture.Tenant, ConversationId = second }, Ct));
        await using (var db = fixture.TenantDb())
        {
            Assert.Null(await ConversationBindings.FindAsync(db, thread, 2, Ct));
            await ConversationBindings.BindAsync(db, fixture.Tenant, thread, first, 2, DateTimeOffset.UtcNow, Ct);
            // A deleted conversation is not continued even before its binding is removed.
            (await db.Conversations.SingleAsync(x => x.ConversationId == first, Ct)).State = ConversationState.Deleted;
            await db.SaveChangesAsync(Ct);
            Assert.Null(await ConversationBindings.FindAsync(db, thread, 2, Ct));
        }

        await gateway.InvokeAsync(new UninstallIntegrationInstallationRequest { InstallationId = installation.InstallationId, ExpectedRevision = 1 },
            new TrustedInvocation(AccessTransport.TestSender(), fixture.Authority), Ct);
        await using var tenant = fixture.TenantDb();
        Assert.False(await tenant.IntegrationConversationBindings.AnyAsync(Ct));
    }

    private static async Task<Guid> ConversationAsync(IdentityFixture fixture)
    {
        var conversation = new Conversation
        {
            ConversationId = Guid.NewGuid(), TenantId = fixture.Tenant, OwnerActorId = fixture.Actor, Source = ConversationSource.Slack, Title = "Index",
            CreatedAt = DateTimeOffset.UtcNow, LastActivityAt = DateTimeOffset.UtcNow
        };
        await using var db = fixture.TenantDb();
        db.Conversations.Add(conversation);
        await db.SaveChangesAsync(Ct);
        return conversation.ConversationId;
    }
}
