using Corfedo.Contracts.Integrations;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Features.Integrations.Inbox;
using Microsoft.EntityFrameworkCore;
using IntegrationQuestionSource = Corfedo.Contracts.Integrations.IntegrationQuestionSource;
using IntegrationReplyReason = Corfedo.Contracts.Integrations.IntegrationReplyReason;

namespace Corfedo.Features.Integrations.Installations;

/// <summary>
/// An installation's inbound requests and its latest questions with what each led to (<see cref="Question"/>), read from the channel's own
/// records. Inbound records with their failures and their unanswered reasons belong to no tenant; they are read only for the tenant's
/// installation. The questions are bounded and read newest first through an index.
/// </summary>
internal static class IntegrationQuestions
{
    /// <summary>The questions an installation's health is judged by.</summary>
    private const int HealthQuestions = 3;

    /// <summary>
    /// How long after it was added an installation without a request awaits its first one. After that a quiet installation is not told apart
    /// from one whose requests are older than the records kept, which outlast this period.
    /// </summary>
    private static readonly TimeSpan FirstRequestWindow = TimeSpan.FromDays(14);

    /// <summary>The installation's inbound requests of any kind.</summary>
    public static IQueryable<IntegrationInboundRecord> Records(CorfedoDbContext db, Guid installationId) =>
        db.IntegrationInboundRecords.IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess]).AsNoTracking().Where(x => x.InstallationId == installationId);

    /// <summary>
    /// The installation's latest questions, newest first. A question with a delivery names the member who asked, in one read of their names, and,
    /// for a channel mention, its channel with the name the installation's selected channels give it.
    /// </summary>
    public static async Task<IReadOnlyList<IntegrationQuestionHealth>> LatestAsync(CorfedoDbContext db, TimeProvider time, IntegrationInstallation installation,
        int take, CancellationToken cancellationToken)
    {
        var questions = await Records(db, installation.InstallationId).Where(x => x.Question != null)
            .OrderByDescending(x => x.ReceivedAt).ThenByDescending(x => x.InboundId).Take(take)
            .Select(x => new Facts
            {
                InboundId = x.InboundId, ReceivedAt = x.ReceivedAt, Source = x.Question!.Value, Failure = x.Failure, FailureCode = x.FailureCode,
                Delivery = db.IntegrationDeliveries.Where(d => d.InboundId == x.InboundId)
                    .Select(d => new DeliveryFacts
                    {
                        RunId = d.RunId, ActorId = d.ActorId, ExternalChannelId = d.ExternalChannelId, State = d.State, Attempts = d.Attempts,
                        LastErrorCode = d.LastErrorCode, Answered = d.Answered, RunEnding = d.RunEnding, RunFailure = d.RunFailure
                    })
                    .FirstOrDefault(),
                Waiting = db.IntegrationSessionRequests.Any(r => r.InboundId == x.InboundId),
                Reply = db.IntegrationInboundReplies.Where(r => r.InboundId == x.InboundId)
                    .Select(r => (Data.Entities.Integrations.IntegrationReplyReason?)r.Reason).FirstOrDefault(),
            }).ToListAsync(cancellationToken);
        if (questions.Count == 0) return [];
        var ids = questions.Select(x => x.InboundId).ToArray();
        var unanswered = await db.IntegrationInboundUnanswered.IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess]).AsNoTracking()
            .Where(x => ids.Contains(x.InboundId)).ToDictionaryAsync(x => x.InboundId, cancellationToken);
        var actors = questions.Where(x => x.Delivery is not null).Select(x => x.Delivery!.ActorId).Distinct().ToArray();
        var names = actors.Length == 0 ? new Dictionary<Guid, string?>() : await db.Memberships.AsNoTracking().Where(m => actors.Contains(m.ActorId))
            .Select(m => new { m.ActorId, m.DisplayName }).ToDictionaryAsync(m => m.ActorId, m => m.DisplayName, cancellationToken);
        var abandoned = time.GetUtcNow() - IntegrationInboundSchedule.Abandoned;

        return [.. questions.Select(x =>
        {
            var channel = x is { Source: Data.Entities.Integrations.IntegrationQuestionSource.ChannelMention, Delivery: { } mention } ? mention.ExternalChannelId : null;
            return Question(x, unanswered.GetValueOrDefault(x.InboundId), abandoned) with
            {
                Person = x.Delivery is { } delivery ? names.GetValueOrDefault(delivery.ActorId) : null, ChannelId = channel,
                ChannelName = channel is null ? null : installation.Channels.FirstOrDefault(c => c.Id == channel)?.Name
            };
        })];
    }

    /// <summary>
    /// What the recent requests of an installation that is active, with an app that is not disabled, show; null for any other installation.
    /// Without an inbound request it awaits its first one for <see cref="FirstRequestWindow"/> after it was added. Its latest question is
    /// unanswered when each of its latest questions, three at most, is one the installation failed to answer (<see cref="Failed"/>).
    /// </summary>
    public static async Task<IntegrationInstallationHealth?> HealthAsync(CorfedoDbContext db, TimeProvider time, IntegrationInstallation installation,
        IntegrationApp app, CancellationToken cancellationToken)
    {
        if (installation.State != IntegrationInstallationState.Active || app.State == IntegrationAppState.Disabled) return null;
        if (!await Records(db, installation.InstallationId).AnyAsync(cancellationToken))
            return new() { AwaitingFirstRequest = installation.InstalledAt > time.GetUtcNow() - FirstRequestWindow };
        var latest = await LatestAsync(db, time, installation, HealthQuestions, cancellationToken);
        return new() { AwaitingFirstRequest = false, Unanswered = latest.Count > 0 && latest.All(Failed) ? latest[0] : null };
    }

    /// <summary>
    /// Whether a question got no answer, or an incomplete one, through a failure of answering it. A question that was answered, got a reply, is in
    /// progress, was stopped or was empty, and one left unanswered by the state of the installation or its app, is not one.
    /// </summary>
    private static bool Failed(IntegrationQuestionHealth question) =>
        question.Status is IntegrationQuestionStatus.NotAnswered or IntegrationQuestionStatus.IncompleteAnswer
        && question.Reason is IntegrationQuestionReason.DeliveryFailed or IntegrationQuestionReason.ProcessingFailed or IntegrationQuestionReason.RunFailed
            or IntegrationQuestionReason.LimitReached or IntegrationQuestionReason.FinishedWithoutAnswer or IntegrationQuestionReason.NoResultRecorded
            or IntegrationQuestionReason.CannotPost;

    /// <summary>
    /// What became of a question, from the first of its delivery, its wait in the thread, its private reply, the failure its processing gave up with
    /// and the reason it was left unanswered, so a request processed again after a failure shows what it led to. Without any of them it was received,
    /// or, once its processing was abandoned or the processing window ended, not answered with no result recorded. A delivery is Answered only when
    /// answer text was delivered and the run completed; one withdrawn because its conversation was deleted is Stopped. A
    /// failed run's failure category is the question's error code. A question with a delivery carries its run's ID.
    /// </summary>
    private static IntegrationQuestionHealth Question(Facts facts, IntegrationInboundUnanswered? unanswered, DateTimeOffset abandoned)
    {
        var health = new IntegrationQuestionHealth
        {
            InboundId = facts.InboundId, ReceivedAt = facts.ReceivedAt, Source = (IntegrationQuestionSource)facts.Source, Status = IntegrationQuestionStatus.Received,
            RunId = facts.Delivery?.RunId
        };
        if (facts.Delivery is { } delivery)
            return delivery switch
            {
                { State: IntegrationDeliveryState.Open } => health with
                {
                    Status = IntegrationQuestionStatus.Answering, Reason = delivery.Attempts > 0 ? IntegrationQuestionReason.Retrying : null,
                    Attempts = delivery.Attempts, ErrorCode = delivery.LastErrorCode
                },
                { State: IntegrationDeliveryState.Withdrawn } => health with
                {
                    Status = IntegrationQuestionStatus.Stopped, Reason = IntegrationQuestionReason.ConversationDeleted
                },
                { State: IntegrationDeliveryState.Failed } => health with
                {
                    Status = IntegrationQuestionStatus.NotAnswered, Reason = IntegrationQuestionReason.DeliveryFailed, Attempts = delivery.Attempts,
                    ErrorCode = delivery.LastErrorCode
                },
                { Answered: true, RunEnding: IntegrationRunEnding.Completed } => health with
                {
                    Status = IntegrationQuestionStatus.Answered, Reason = delivery.Attempts > 0 ? IntegrationQuestionReason.DeliveredAfterRetries : null,
                    Attempts = delivery.Attempts
                },
                { Answered: true, RunEnding: { } ending } => health with
                {
                    Status = IntegrationQuestionStatus.IncompleteAnswer, Reason = Ended(ending), ErrorCode = delivery.RunFailure
                },
                { Answered: false, RunEnding: IntegrationRunEnding.Stopped } => health with { Status = IntegrationQuestionStatus.Stopped },
                { Answered: false, RunEnding: IntegrationRunEnding.Completed } => health with
                {
                    Status = IntegrationQuestionStatus.NotAnswered, Reason = IntegrationQuestionReason.FinishedWithoutAnswer
                },
                { Answered: false, RunEnding: { } ending } => health with
                {
                    Status = IntegrationQuestionStatus.NotAnswered, Reason = Ended(ending), ErrorCode = delivery.RunFailure
                },
                // A delivery that ended without recording what it showed.
                _ => health with { Status = IntegrationQuestionStatus.NotAnswered, Reason = IntegrationQuestionReason.NoResultRecorded }
            };
        if (facts.Waiting) return health with { Status = IntegrationQuestionStatus.Waiting };
        if (facts.Reply is { } reply) return health with { Status = IntegrationQuestionStatus.ReplySent, ReplyReason = (IntegrationReplyReason)reply };
        if (facts.Failure == IntegrationInboundFailure.ProcessingFailed)
            return health with
            {
                Status = IntegrationQuestionStatus.NotAnswered, Reason = IntegrationQuestionReason.ProcessingFailed, ErrorCode = facts.FailureCode
            };
        if (unanswered is not null)
            return health with
            {
                Status = IntegrationQuestionStatus.NotAnswered,
                Reason = unanswered.Reason switch
                {
                    IntegrationUnansweredReason.InstallationSuspended => IntegrationQuestionReason.InstallationSuspended,
                    IntegrationUnansweredReason.ReauthorizationRequired => IntegrationQuestionReason.ReauthorizationRequired,
                    IntegrationUnansweredReason.AppDisabled => IntegrationQuestionReason.AppDisabled,
                    IntegrationUnansweredReason.InstallationInactive => IntegrationQuestionReason.InstallationInactive,
                    IntegrationUnansweredReason.CannotPost => IntegrationQuestionReason.CannotPost,
                    IntegrationUnansweredReason.EmptyQuestion => IntegrationQuestionReason.EmptyQuestion,
                    var other => throw new InvalidOperationException($"Unknown unanswered reason {other}.")
                }
            };
        return facts.Failure == IntegrationInboundFailure.Abandoned || facts.ReceivedAt < abandoned
            ? health with { Status = IntegrationQuestionStatus.NotAnswered, Reason = IntegrationQuestionReason.NoResultRecorded }
            : health;
    }

    private static IntegrationQuestionReason Ended(IntegrationRunEnding ending) => ending switch
    {
        IntegrationRunEnding.Stopped => IntegrationQuestionReason.RunStopped,
        IntegrationRunEnding.LimitReached => IntegrationQuestionReason.LimitReached,
        _ => IntegrationQuestionReason.RunFailed
    };

    private sealed class Facts
    {
        public Guid InboundId { get; init; }
        public DateTimeOffset ReceivedAt { get; init; }
        public Data.Entities.Integrations.IntegrationQuestionSource Source { get; init; }
        public IntegrationInboundFailure? Failure { get; init; }
        public string? FailureCode { get; init; }
        public DeliveryFacts? Delivery { get; init; }
        public bool Waiting { get; init; }
        public Data.Entities.Integrations.IntegrationReplyReason? Reply { get; init; }
    }

    private sealed class DeliveryFacts
    {
        public Guid RunId { get; init; }
        public Guid ActorId { get; init; }
        public string ExternalChannelId { get; init; } = "";
        public IntegrationDeliveryState State { get; init; }
        public int Attempts { get; init; }
        public string? LastErrorCode { get; init; }
        public bool? Answered { get; init; }
        public IntegrationRunEnding? RunEnding { get; init; }
        public string? RunFailure { get; init; }
    }
}
