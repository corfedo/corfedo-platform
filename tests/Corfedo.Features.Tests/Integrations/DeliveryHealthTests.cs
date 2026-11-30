using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Integrations;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Features.Integrations.Inbox;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Integrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using IntegrationInboundKind = Corfedo.Data.Entities.Integrations.IntegrationInboundKind;
using IntegrationQuestionSource = Corfedo.Data.Entities.Integrations.IntegrationQuestionSource;
using IntegrationReplyReason = Corfedo.Contracts.Integrations.IntegrationReplyReason;

namespace Corfedo.Features.Tests.Integrations;

[Trait("Category", "Integration")]
public sealed class DeliveryHealthTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Delivery_health_counts_live_socket_connections_and_lists_the_installations_latest_questions_with_their_status()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var app = new SlackApp { AppId = Guid.NewGuid(), TenantId = fixture.Tenant, Ingress = SlackAppIngress.Socket };
        await using (var db = fixture.SystemDb())
        {
            db.AddSlackApp(app);
            await db.SaveChangesAsync(Ct);
        }
        await NameAsync(fixture, "Ada Lovelace");
        var installation = await IntegrationTestData.InstallAsync(fixture, app: app.AppId);
        var other = await IntegrationTestData.InstallAsync(fixture, app: app.AppId);
        var foreign = await IntegrationTestData.InstallAsync(fixture, tenant: fixture.OtherTenant);
        var now = DateTimeOffset.UtcNow;
        var seeds = new List<Func<Data.Context.CorfedoDbContext, Task>>();
        // The run of each question that has a delivery.
        var runs = new Dictionary<Guid, Guid>();
        // Each question's facts, newest first.
        var questions = new (Guid Id, Action<Guid>? Seed, IntegrationQuestionStatus Status, IntegrationQuestionReason? Reason, int Attempts, string? Code)[]
        {
            (Guid.NewGuid(), null, IntegrationQuestionStatus.Received, null, 0, null),
            (Guid.NewGuid(), id => Deliver(id, IntegrationDeliveryState.Open), IntegrationQuestionStatus.Answering, null, 0, null),
            (Guid.NewGuid(), id => Deliver(id, IntegrationDeliveryState.Open, attempts: 2, code: "ratelimited"), IntegrationQuestionStatus.Answering,
                IntegrationQuestionReason.Retrying, 2, "ratelimited"),
            (Guid.NewGuid(), id => Deliver(id, IntegrationDeliveryState.Delivered, true, IntegrationRunEnding.Completed), IntegrationQuestionStatus.Answered, null, 0, null),
            (Guid.NewGuid(), id => Deliver(id, IntegrationDeliveryState.Delivered, true, IntegrationRunEnding.Completed, 1, "internal_error"),
                IntegrationQuestionStatus.Answered, IntegrationQuestionReason.DeliveredAfterRetries, 1, null),
            (Guid.NewGuid(), id => Deliver(id, IntegrationDeliveryState.Delivered, true, IntegrationRunEnding.Stopped), IntegrationQuestionStatus.IncompleteAnswer,
                IntegrationQuestionReason.RunStopped, 0, null),
            (Guid.NewGuid(), id => Deliver(id, IntegrationDeliveryState.Delivered, true, IntegrationRunEnding.LimitReached), IntegrationQuestionStatus.IncompleteAnswer,
                IntegrationQuestionReason.LimitReached, 0, null),
            (Guid.NewGuid(), id => Deliver(id, IntegrationDeliveryState.Delivered, true, IntegrationRunEnding.Failed), IntegrationQuestionStatus.IncompleteAnswer,
                IntegrationQuestionReason.RunFailed, 0, null),
            (Guid.NewGuid(), id => Deliver(id, IntegrationDeliveryState.Delivered, false, IntegrationRunEnding.Stopped), IntegrationQuestionStatus.Stopped, null, 0, null),
            (Guid.NewGuid(), id => Deliver(id, IntegrationDeliveryState.Delivered, false, IntegrationRunEnding.Completed), IntegrationQuestionStatus.NotAnswered,
                IntegrationQuestionReason.FinishedWithoutAnswer, 0, null),
            (Guid.NewGuid(), id => Deliver(id, IntegrationDeliveryState.Delivered, false, IntegrationRunEnding.LimitReached), IntegrationQuestionStatus.NotAnswered,
                IntegrationQuestionReason.LimitReached, 0, null),
            (Guid.NewGuid(), id => Deliver(id, IntegrationDeliveryState.Delivered, false, IntegrationRunEnding.Failed), IntegrationQuestionStatus.NotAnswered,
                IntegrationQuestionReason.RunFailed, 0, null),
            // A failed run's failure category is the question's error code.
            (Guid.NewGuid(), id => Deliver(id, IntegrationDeliveryState.Delivered, false, IntegrationRunEnding.Failed, runFailure: "provider_authentication"),
                IntegrationQuestionStatus.NotAnswered, IntegrationQuestionReason.RunFailed, 0, "provider_authentication"),
            (Guid.NewGuid(), id => Deliver(id, IntegrationDeliveryState.Failed, attempts: 1, code: "channel_not_found"), IntegrationQuestionStatus.NotAnswered,
                IntegrationQuestionReason.DeliveryFailed, 1, "channel_not_found"),
            // Delivery stopped because the conversation was deleted.
            (Guid.NewGuid(), id => Deliver(id, IntegrationDeliveryState.Withdrawn), IntegrationQuestionStatus.Stopped, IntegrationQuestionReason.ConversationDeleted,
                0, null),
            // A delivery shows over a reason recorded before the question was processed again.
            (Guid.NewGuid(), id => { Deliver(id, IntegrationDeliveryState.Delivered, true, IntegrationRunEnding.Completed); Unanswered(id, IntegrationUnansweredReason.CannotPost); },
                IntegrationQuestionStatus.Answered, null, 0, null),
            (Guid.NewGuid(), Wait, IntegrationQuestionStatus.Waiting, null, 0, null),
            (Guid.NewGuid(), id => Reply(id, Data.Entities.Integrations.IntegrationReplyReason.SpendingLimit), IntegrationQuestionStatus.ReplySent, null, 0, null),
            // A reply shows over a reason recorded before the question was processed again.
            (Guid.NewGuid(), id => { Reply(id, Data.Entities.Integrations.IntegrationReplyReason.LinkPrompt); Unanswered(id, IntegrationUnansweredReason.CannotPost); },
                IntegrationQuestionStatus.ReplySent, null, 0, null),
            // A processing that gave up shows with its code, over a reason recorded by an earlier attempt.
            (Guid.NewGuid(), id => { Fail(id, IntegrationInboundFailure.ProcessingFailed, "user_not_visible"); Unanswered(id, IntegrationUnansweredReason.CannotPost); },
                IntegrationQuestionStatus.NotAnswered, IntegrationQuestionReason.ProcessingFailed, 0, "user_not_visible"),
            (Guid.NewGuid(), id => Unanswered(id, IntegrationUnansweredReason.InstallationSuspended), IntegrationQuestionStatus.NotAnswered,
                IntegrationQuestionReason.InstallationSuspended, 0, null),
            (Guid.NewGuid(), id => Unanswered(id, IntegrationUnansweredReason.EmptyQuestion), IntegrationQuestionStatus.NotAnswered,
                IntegrationQuestionReason.EmptyQuestion, 0, null),
            // A request claimed after it counted as abandoned has no result.
            (Guid.NewGuid(), id => Fail(id, IntegrationInboundFailure.Abandoned), IntegrationQuestionStatus.NotAnswered, IntegrationQuestionReason.NoResultRecorded,
                0, null),
            // Without any result after the processing window, nothing more will be recorded.
            (Guid.NewGuid(), null, IntegrationQuestionStatus.NotAnswered, IntegrationQuestionReason.NoResultRecorded, 0, null),
        };
        await using (var db = fixture.SystemDb())
        {
            db.SlackSocketLeases.AddRange(
                new SlackSocketLease { AppId = app.AppId, Slot = 0, OwnerId = Guid.NewGuid(), Generation = 1, ExpiresAt = now.AddMinutes(1) },
                new SlackSocketLease { AppId = app.AppId, Slot = 1, OwnerId = Guid.NewGuid(), Generation = 1, ExpiresAt = now.AddMinutes(-1) },
                new SlackSocketLease { AppId = foreign.AppId, Slot = 0, OwnerId = Guid.NewGuid(), Generation = 1, ExpiresAt = now.AddMinutes(1) });
            // The window of the last question ended; the others were received within it, a second apart.
            for (var i = 0; i < questions.Length; i++)
                db.IntegrationInboundRecords.Add(Record(installation, questions[i].Id,
                    i == questions.Length - 1 ? now - IntegrationInboundSchedule.Abandoned - TimeSpan.FromSeconds(1) : now.AddSeconds(-2 - i), IntegrationQuestionSource.DirectMessage));
            // Events that ask nothing are not listed but count as the last event; another installation's questions are not listed.
            var lastEvent = now.AddSeconds(-1);
            db.IntegrationInboundRecords.AddRange(Record(installation, Guid.NewGuid(), lastEvent, null),
                Record(other, Guid.NewGuid(), now, IntegrationQuestionSource.ChannelMention));
            await db.SaveChangesAsync(Ct);
            foreach (var question in questions) question.Seed?.Invoke(question.Id);
            await using (var transaction = await db.Database.BeginTransactionAsync(Ct))
            {
                // Deliveries are seeded without their runs, which these tests do not need.
                await db.Database.ExecuteSqlRawAsync("SET LOCAL session_replication_role = replica", Ct);
                foreach (var seed in seeds) await seed(db);
                await db.SaveChangesAsync(Ct);
                await transaction.CommitAsync(Ct);
            }

            var health = await gateway.InvokeAsync(new GetIntegrationDeliveryHealthRequest { InstallationId = installation.InstallationId }, Trusted(fixture.Authority), Ct);
            Assert.Equal(1, health.Socket?.Connections);
            Assert.Equal(lastEvent, health.LastEventAt!.Value, TimeSpan.FromMilliseconds(1));
            Assert.Equal(questions.Select(x => (x.Id, x.Status, x.Reason, x.Attempts, x.Code)),
                health.Questions.Select(x => (x.InboundId, x.Status, x.Reason, x.Attempts, x.ErrorCode)));
            // A question with a delivery reports its run; the others report none.
            Assert.Equal(questions.Select(x => runs.TryGetValue(x.Id, out var run) ? run : (Guid?)null), health.Questions.Select(x => x.RunId));
            // A question with a delivery names the member who asked; a direct message reports no channel.
            Assert.Equal(questions.Select(x => runs.ContainsKey(x.Id) ? "Ada Lovelace" : null), health.Questions.Select(x => x.Person));
            Assert.All(health.Questions, x => Assert.Equal(((string?)null, (string?)null), (x.ChannelId, x.ChannelName)));
            Assert.Equal([(IntegrationReplyReason?)IntegrationReplyReason.SpendingLimit, IntegrationReplyReason.LinkPrompt],
                health.Questions.Where(x => x.Status == IntegrationQuestionStatus.ReplySent).Select(x => x.ReplyReason));
            Assert.All(health.Questions.Where(x => x.Status != IntegrationQuestionStatus.ReplySent), x => Assert.Null(x.ReplyReason));
            Assert.All(health.Questions, x => Assert.Equal(Contracts.Integrations.IntegrationQuestionSource.DirectMessage, x.Source));
        }

        // An app with HTTP ingress has no socket state; another tenant's installation does not exist here, and a member without the
        // Integration administrator role reads nothing.
        var http = await IntegrationTestData.InstallAsync(fixture);
        var empty = await gateway.InvokeAsync(new GetIntegrationDeliveryHealthRequest { InstallationId = http.InstallationId }, Trusted(fixture.Authority), Ct);
        Assert.Equal(((IntegrationSocketHealth?)null, (DateTimeOffset?)null, 0), (empty.Socket, empty.LastEventAt, empty.Questions.Count));
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(
            new GetIntegrationDeliveryHealthRequest { InstallationId = foreign.InstallationId }, Trusted(fixture.Authority), Ct).AsTask())).Code);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(
            new GetIntegrationDeliveryHealthRequest { InstallationId = installation.InstallationId },
            Trusted(fixture.Authority with { ActorId = fixture.OtherActor, ContinuityId = Guid.NewGuid() }), Ct).AsTask())).Code);

        void Deliver(Guid id, IntegrationDeliveryState state, bool? answered = null, IntegrationRunEnding? ending = null, int attempts = 0, string? code = null,
            string? runFailure = null)
        {
            var delivery = Delivery(installation, id, fixture.Actor, "D0ADA", state, answered, ending, attempts, code, runFailure);
            runs[id] = delivery.RunId;
            seeds.Add(db =>
            {
                db.IntegrationDeliveries.Add(delivery);
                return Task.CompletedTask;
            });
        }

        void Wait(Guid id) => seeds.Add(db =>
        {
            db.IntegrationSessions.Add(new()
            {
                TenantId = fixture.Tenant, InstallationId = installation.InstallationId, ExternalChannelId = "D0ADA", ExternalThreadId = "1.0",
                ActiveInboundId = Guid.NewGuid(), ActivatedAt = now, CreatedAt = now
            });
            db.IntegrationSessionRequests.Add(new()
            {
                InboundId = id, TenantId = fixture.Tenant, InstallationId = installation.InstallationId, ExternalChannelId = "D0ADA", ExternalThreadId = "1.0",
                AppId = app.AppId, Payload = "{}", ReceivedAt = now
            });
            return Task.CompletedTask;
        });

        void Reply(Guid id, Data.Entities.Integrations.IntegrationReplyReason reason) => seeds.Add(db =>
        {
            db.IntegrationInboundReplies.Add(new() { InboundId = id, TenantId = fixture.Tenant, Reason = reason, CreatedAt = now });
            return Task.CompletedTask;
        });

        void Unanswered(Guid id, IntegrationUnansweredReason reason) => seeds.Add(db =>
        {
            db.IntegrationInboundUnanswered.Add(new() { InboundId = id, Reason = reason, RecordedAt = now });
            return Task.CompletedTask;
        });

        void Fail(Guid id, IntegrationInboundFailure failure, string? code = null) => seeds.Add(async db =>
            await db.IntegrationInboundRecords.Where(x => x.InboundId == id)
                .ExecuteUpdateAsync(x => x.SetProperty(r => r.Failure, failure).SetProperty(r => r.FailureCode, code), Ct));
    }

    [Fact]
    public async Task Delivery_health_names_the_member_who_asked_and_the_channel_of_a_mention()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        await NameAsync(fixture, "Ada Lovelace");
        var installation = await IntegrationTestData.InstallAsync(fixture);
        await using (var db = fixture.TenantDb())
        {
            var tracked = await db.IntegrationInstallations.SingleAsync(Ct);
            tracked.Channels = [new() { Id = "C0SUPPORT", Name = "support" }];
            await db.SaveChangesAsync(Ct);
        }
        var now = DateTimeOffset.UtcNow;
        Guid selected = Guid.NewGuid(), unselected = Guid.NewGuid(), undelivered = Guid.NewGuid(), direct = Guid.NewGuid();
        await SeedAsync(fixture, db =>
        {
            db.IntegrationInboundRecords.AddRange(Record(installation, selected, now.AddSeconds(-1), IntegrationQuestionSource.ChannelMention),
                Record(installation, unselected, now.AddSeconds(-2), IntegrationQuestionSource.ChannelMention),
                Record(installation, undelivered, now.AddSeconds(-3), IntegrationQuestionSource.ChannelMention),
                Record(installation, direct, now.AddSeconds(-4), IntegrationQuestionSource.DirectMessage));
            // The other actor has no name in the workspace.
            db.IntegrationDeliveries.AddRange(Delivery(installation, selected, fixture.Actor, "C0SUPPORT", IntegrationDeliveryState.Open),
                Delivery(installation, unselected, fixture.OtherActor, "C0RANDOM", IntegrationDeliveryState.Open),
                Delivery(installation, direct, fixture.Actor, "D0ADA", IntegrationDeliveryState.Open));
        });

        var health = await gateway.InvokeAsync(new GetIntegrationDeliveryHealthRequest { InstallationId = installation.InstallationId }, Trusted(fixture.Authority), Ct);
        // A mention's channel is named when the installation's selected channels name it; a mention without a delivery reports neither, and a
        // direct message no channel.
        Assert.Equal([(selected, "Ada Lovelace", "C0SUPPORT", "support"), (unselected, null, "C0RANDOM", null), (undelivered, null, null, null),
                (direct, "Ada Lovelace", null, null)],
            health.Questions.Select(x => (x.InboundId, x.Person, x.ChannelId, x.ChannelName)));
    }

    [Fact]
    public async Task An_active_installation_awaits_its_first_request_until_any_request_is_recorded()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var fresh = await IntegrationTestData.InstallAsync(fixture);
        var used = await IntegrationTestData.InstallAsync(fixture);
        var quiet = await IntegrationTestData.InstallAsync(fixture);
        var suspended = await IntegrationTestData.InstallAsync(fixture, state: IntegrationInstallationState.Suspended);
        var disabled = await IntegrationTestData.InstallAsync(fixture);
        var uninstalled = await IntegrationTestData.InstallAsync(fixture, state: IntegrationInstallationState.Uninstalled);
        // An event that asks nothing is a request.
        await SeedAsync(fixture, db => db.IntegrationInboundRecords.Add(Record(used, Guid.NewGuid(), DateTimeOffset.UtcNow, null)));
        await using (var system = fixture.SystemDb())
            await IntegrationTestData.SetAppStateAsync(system, disabled.AppId, IntegrationAppState.Disabled);
        await using (var db = fixture.TenantDb())
        {
            (await db.IntegrationInstallations.SingleAsync(x => x.InstallationId == quiet.InstallationId, Ct)).InstalledAt = DateTimeOffset.UtcNow.AddDays(-15);
            await db.SaveChangesAsync(Ct);
        }

        Assert.Equal(new IntegrationInstallationHealth { AwaitingFirstRequest = true }, await HealthAsync(gateway, fixture, fresh));
        // Two weeks after it was added, an installation without a request no longer awaits its first one.
        Assert.Equal(new IntegrationInstallationHealth { AwaitingFirstRequest = false }, await HealthAsync(gateway, fixture, quiet));
        Assert.Equal(new IntegrationInstallationHealth { AwaitingFirstRequest = false }, await HealthAsync(gateway, fixture, used));
        // Only an active installation whose app is not disabled reports what its requests show.
        Assert.Null(await HealthAsync(gateway, fixture, suspended));
        Assert.Null(await HealthAsync(gateway, fixture, disabled));
        Assert.Null(await HealthAsync(gateway, fixture, uninstalled, uninstalled: true));

        // A change of the installation returns its health with its state.
        var id = fresh.InstallationId;
        Assert.Null((await gateway.InvokeAsync(new SuspendIntegrationInstallationRequest { InstallationId = id, ExpectedRevision = 1 }, Trusted(fixture.Authority), Ct))
            .Installation.Summary.Health);
        Assert.Equal(new IntegrationInstallationHealth { AwaitingFirstRequest = true },
            (await gateway.InvokeAsync(new ResumeIntegrationInstallationRequest { InstallationId = id, ExpectedRevision = 2 }, Trusted(fixture.Authority), Ct))
            .Installation.Summary.Health);
    }

    [Fact]
    public async Task An_installations_latest_question_is_unanswered_when_each_of_its_latest_three_questions_failed()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        await NameAsync(fixture, "Ada Lovelace");
        var one = await IntegrationTestData.InstallAsync(fixture);
        var three = await IntegrationTestData.InstallAsync(fixture);
        var answered = await IntegrationTestData.InstallAsync(fixture);
        var stopped = await IntegrationTestData.InstallAsync(fixture);
        var ineligible = await IntegrationTestData.InstallAsync(fixture);
        await using (var db = fixture.TenantDb())
        {
            var tracked = await db.IntegrationInstallations.SingleAsync(x => x.InstallationId == one.InstallationId, Ct);
            tracked.Channels = [new() { Id = "C0SUPPORT", Name = "support" }];
            await db.SaveChangesAsync(Ct);
        }
        var now = DateTimeOffset.UtcNow;
        Guid only = Guid.NewGuid(), latest = Guid.NewGuid();
        await SeedAsync(fixture, db =>
        {
            // One question, a mention whose answer could not be delivered.
            db.IntegrationInboundRecords.Add(Record(one, only, now.AddSeconds(-1), IntegrationQuestionSource.ChannelMention));
            db.IntegrationDeliveries.Add(Delivery(one, only, fixture.Actor, "C0SUPPORT", IntegrationDeliveryState.Failed, attempts: 1, code: "channel_not_found"));

            // The latest three failed: a run that failed after answer text, a processing that gave up and a request without a result. The
            // answered question before them is not among the three.
            Asked(three, latest, 1, id => Delivery(three, id, fixture.Actor, "D0ADA", IntegrationDeliveryState.Delivered, true, IntegrationRunEnding.Failed));
            db.IntegrationInboundRecords.Add(Failed(Record(three, Guid.NewGuid(), now.AddSeconds(-2), IntegrationQuestionSource.DirectMessage),
                IntegrationInboundFailure.ProcessingFailed));
            db.IntegrationInboundRecords.Add(Failed(Record(three, Guid.NewGuid(), now.AddSeconds(-3), IntegrationQuestionSource.DirectMessage),
                IntegrationInboundFailure.Abandoned));
            Asked(three, Guid.NewGuid(), 4, id => Delivery(three, id, fixture.Actor, "D0ADA", IntegrationDeliveryState.Delivered, true, IntegrationRunEnding.Completed));

            // An answered question among the latest three.
            Asked(answered, Guid.NewGuid(), 1, id => Delivery(answered, id, fixture.Actor, "D0ADA", IntegrationDeliveryState.Failed, attempts: 1, code: "channel_not_found"));
            Asked(answered, Guid.NewGuid(), 2, id => Delivery(answered, id, fixture.Actor, "D0ADA", IntegrationDeliveryState.Delivered, true, IntegrationRunEnding.Completed));
            Asked(answered, Guid.NewGuid(), 3, id => Delivery(answered, id, fixture.Actor, "D0ADA", IntegrationDeliveryState.Failed, attempts: 1, code: "channel_not_found"));

            // A run stopped after answer text is not a failure to answer.
            Asked(stopped, Guid.NewGuid(), 1, id => Delivery(stopped, id, fixture.Actor, "D0ADA", IntegrationDeliveryState.Failed, attempts: 1, code: "channel_not_found"));
            Asked(stopped, Guid.NewGuid(), 2, id => Delivery(stopped, id, fixture.Actor, "D0ADA", IntegrationDeliveryState.Delivered, true, IntegrationRunEnding.Stopped));

            // Neither is a question left unanswered by the installation's own state.
            Asked(ineligible, Guid.NewGuid(), 1, id => Delivery(ineligible, id, fixture.Actor, "D0ADA", IntegrationDeliveryState.Failed, attempts: 1, code: "channel_not_found"));
            var suspended = Record(ineligible, Guid.NewGuid(), now.AddSeconds(-2), IntegrationQuestionSource.DirectMessage);
            db.IntegrationInboundRecords.Add(suspended);
            db.IntegrationInboundUnanswered.Add(new() { InboundId = suspended.InboundId, Reason = IntegrationUnansweredReason.InstallationSuspended, RecordedAt = now });

            void Asked(IntegrationInstallation installation, Guid id, int secondsAgo, Func<Guid, IntegrationDelivery> delivery)
            {
                db.IntegrationInboundRecords.Add(Record(installation, id, now.AddSeconds(-secondsAgo), IntegrationQuestionSource.DirectMessage));
                db.IntegrationDeliveries.Add(delivery(id));
            }
        });

        var unanswered = (await HealthAsync(gateway, fixture, one))!.Unanswered!;
        Assert.Equal((only, IntegrationQuestionStatus.NotAnswered, IntegrationQuestionReason.DeliveryFailed, "channel_not_found", "Ada Lovelace", "C0SUPPORT", "support"),
            (unanswered.InboundId, unanswered.Status, unanswered.Reason, unanswered.ErrorCode, unanswered.Person, unanswered.ChannelId, unanswered.ChannelName));
        unanswered = (await HealthAsync(gateway, fixture, three))!.Unanswered!;
        Assert.Equal((latest, IntegrationQuestionStatus.IncompleteAnswer, IntegrationQuestionReason.RunFailed, "Ada Lovelace"),
            (unanswered.InboundId, unanswered.Status, unanswered.Reason, unanswered.Person));
        foreach (var installation in new[] { answered, stopped, ineligible })
            Assert.Equal(new IntegrationInstallationHealth { AwaitingFirstRequest = false }, await HealthAsync(gateway, fixture, installation));
    }

    /// <summary>The health of an installation's summary, which the list and the installation itself report alike.</summary>
    private static async Task<IntegrationInstallationHealth?> HealthAsync(OperationInvoker gateway, IdentityFixture fixture, IntegrationInstallation installation,
        bool uninstalled = false)
    {
        var listed = (await gateway.InvokeAsync(new ListIntegrationInstallationsRequest { Uninstalled = uninstalled }, Trusted(fixture.Authority), Ct)).Installations
            .Single(x => x.InstallationId == installation.InstallationId).Health;
        var read = (await gateway.InvokeAsync(new GetIntegrationInstallationRequest { InstallationId = installation.InstallationId }, Trusted(fixture.Authority), Ct))
            .Installation.Summary.Health;
        Assert.Equal(listed, read);
        return read;
    }

    /// <summary>Names the fixture's actor in its workspace.</summary>
    private static async Task NameAsync(IdentityFixture fixture, string name)
    {
        await using var db = fixture.TenantDb();
        Assert.Equal(1, await db.Memberships.Where(x => x.ActorId == fixture.Actor).ExecuteUpdateAsync(x => x.SetProperty(m => m.DisplayName, name), Ct));
    }

    /// <summary>Seeds delivery records without the runs of their deliveries, which these tests do not need.</summary>
    private static async Task SeedAsync(IdentityFixture fixture, Action<Data.Context.CorfedoDbContext> seed)
    {
        await using var db = fixture.SystemDb();
        await using var transaction = await db.Database.BeginTransactionAsync(Ct);
        await db.Database.ExecuteSqlRawAsync("SET LOCAL session_replication_role = replica", Ct);
        seed(db);
        await db.SaveChangesAsync(Ct);
        await transaction.CommitAsync(Ct);
    }

    private static IntegrationDelivery Delivery(IntegrationInstallation installation, Guid inbound, Guid actor, string channel, IntegrationDeliveryState state,
        bool? answered = null, IntegrationRunEnding? ending = null, int attempts = 0, string? code = null, string? runFailure = null)
    {
        var now = DateTimeOffset.UtcNow;
        return new()
        {
            RunId = Guid.NewGuid(), TenantId = installation.TenantId, InstallationId = installation.InstallationId, InboundId = inbound, ActorId = actor,
            ConversationId = Guid.NewGuid(), ExternalChannelId = channel, ExternalThreadId = inbound.ToString("N")[..16], State = state, Attempts = attempts,
            LastErrorCode = code, LastFailedAt = code is null ? null : now, Answered = answered, RunEnding = ending, RunFailure = runFailure, Revision = 1,
            CreatedAt = now, UpdatedAt = now
        };
    }

    private static IntegrationInboundRecord Failed(IntegrationInboundRecord record, IntegrationInboundFailure failure)
    {
        record.Failure = failure;
        return record;
    }

    private static IntegrationInboundRecord Record(IntegrationInstallation installation, Guid id, DateTimeOffset at, IntegrationQuestionSource? question) => new()
    {
        InboundId = id, AppId = installation.AppId, Provider = IntegrationProvider.Slack, Kind = IntegrationInboundKind.Event, DeduplicationKey = "Ev" + id.ToString("N"),
        TenantId = installation.TenantId, InstallationId = installation.InstallationId, Question = question, ReceivedAt = at
    };

    private static TrustedInvocation Trusted(InvocationAuthority caller) => new(AccessTransport.TestSender(), caller);

    private static async Task<IHost> StartAsync(IdentityFixture fixture)
    {
        var host = await AccessTestHost.BuildAsync(fixture.Database, TestOperations.Gateway);
        await host.StartAsync(Ct);
        return host;
    }
}
