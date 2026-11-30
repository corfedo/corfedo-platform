using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Integrations;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Data.Entities.System;
using Corfedo.Features.Integrations.Installations;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Changes;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Integrations.Teams;

/// <summary>
/// The settings only a Teams installation has (<see cref="TeamsInstallation"/>). A change locks the installation at its expected revision,
/// advances the revision and is audited as a change of the installation, as the settings every provider has are
/// (<see cref="InstallationWriteHandlers"/>). An installation of another provider is not found.
/// </summary>
public sealed class TeamsInstallationHandlers(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor caller, AuditLog audit,
    AuditSource source, TimeProvider time)
    : IOperationHandler<GetTeamsInstallationRequest, GetTeamsInstallationResponse>,
        IOperationHandler<ChangeTeamsInstallationRequest, ChangeTeamsInstallationResponse>
{
    public async ValueTask<GetTeamsInstallationResponse> Handle(GetTeamsInstallationRequest request, CancellationToken cancellationToken)
    {
        if (!await db.IntegrationInstallations.AnyAsync(x => x.InstallationId == request.InstallationId && x.Provider == IntegrationProvider.Teams, cancellationToken))
            throw NotFound();
        var row = await db.TeamsInstallations.AsNoTracking().SingleOrDefaultAsync(x => x.InstallationId == request.InstallationId, cancellationToken);
        return new() { Settings = Settings(row) };
    }

    public async ValueTask<ChangeTeamsInstallationResponse> Handle(ChangeTeamsInstallationRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var installation = await InstallationViews.LockAsync(db, caller.TenantId, request.InstallationId, request.ExpectedRevision, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        if (installation.Provider != IntegrationProvider.Teams) throw NotFound();
        if (installation.State == IntegrationInstallationState.Uninstalled)
            throw new OperationFailure(FailureCode.Conflict, "An uninstalled integration cannot be changed.");
        var row = await db.TeamsInstallations.SingleOrDefaultAsync(x => x.InstallationId == installation.InstallationId, cancellationToken);
        if ((row?.PersonalChatThreads ?? true) != request.PersonalChatThreads)
        {
            if (row is null) db.TeamsInstallations.Add(row = new() { InstallationId = installation.InstallationId, TenantId = installation.TenantId });
            row.PersonalChatThreads = request.PersonalChatThreads;
            installation.Revision = checked(installation.Revision + 1);
            ChangeFeed.Record(db, ChangeKind.IntegrationInstallation, installation.TenantId, installation.InstallationId, installation.Revision);
            audit.Append(db, source, AuditActions.IntegrationChanged.For(
                AuditRef.IntegrationInstallation(installation.InstallationId, installation.ExternalWorkspaceName), new() { Fields = ["personal_chat_threads"] }));
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new() { Installation = await InstallationViews.DetailAsync(db, authorization, time, installation, cancellationToken), Settings = Settings(row) };
    }

    // An installation without a row has every setting at its default.
    private static TeamsInstallationSettings Settings(TeamsInstallation? row) => new() { PersonalChatThreads = row?.PersonalChatThreads ?? true };

    private static OperationFailure NotFound() => new(FailureCode.NotFound, "The integration does not exist.");
}
