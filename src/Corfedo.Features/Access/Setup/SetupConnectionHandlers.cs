using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Features.Access.SignIn;
using Corfedo.Identity.Setup;
using Corfedo.Identity.SignIn;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Security;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Access.Setup;

/// <summary>
/// The setup workspace's sign-in connections under setup authority, with the rules of Settings › Sign-in. Setup and recovery create, edit,
/// rotate and test connections; recovery also activates and disables them and changes the allowed set without the lockout refusal, and
/// verifies an identity through a working revision. Test results belong to the session that started the test.
/// </summary>
public sealed class SetupConnectionHandlers(CorfedoDbContext db, ICurrentActor caller, ISetupAuthority authority,
    SecretEncryption encryption, IssuerEgress egress, AuditLog audit, AuditSource source, TimeProvider time)
    : IOperationHandler<CreateSetupConnectionRequest, CreateSetupConnectionResponse>,
        IOperationHandler<ChangeSetupConnectionRequest, ChangeSetupConnectionResponse>,
        IOperationHandler<RotateSetupSecretRequest, RotateSetupSecretResponse>,
        IOperationHandler<StartSetupTestRequest, StartSetupTestResponse>,
        IOperationHandler<StartSetupVerificationRequest, StartSetupVerificationResponse>,
        IOperationHandler<RecordSetupTestRequest, RecordSetupTestResponse>,
        IOperationHandler<ActivateSetupConnectionRequest, ActivateSetupConnectionResponse>,
        IOperationHandler<DisableSetupConnectionRequest, DisableSetupConnectionResponse>,
        IOperationHandler<SetSetupAllowedConnectionsRequest, SetSetupAllowedConnectionsResponse>
{
    public async ValueTask<CreateSetupConnectionResponse> Handle(CreateSetupConnectionRequest request, CancellationToken cancellationToken)
    {
        var result = await ChangeAsync(null, (changes, ct) => changes.CreateAsync(request.Name, request.Configuration, request.ClientSecret, ct), cancellationToken);
        return new() { ConnectionId = result.ConnectionId, Revision = result.Revision, State = result.State };
    }

    public async ValueTask<ChangeSetupConnectionResponse> Handle(ChangeSetupConnectionRequest request, CancellationToken cancellationToken)
    {
        var result = await ChangeAsync(null, (changes, ct) => changes.ChangeAsync(new()
        {
            ConnectionId = request.ConnectionId, ExpectedRevision = request.ExpectedRevision, Name = request.Name, Configuration = request.Configuration,
            ClientSecret = request.ClientSecret
        }, ct), cancellationToken);
        return new() { ConnectionId = result.ConnectionId, Revision = result.Revision, State = result.State };
    }

    public async ValueTask<RotateSetupSecretResponse> Handle(RotateSetupSecretRequest request, CancellationToken cancellationToken)
    {
        var result = await ChangeAsync(null, (changes, ct) => changes.RotateAsync(new()
            { ConnectionId = request.ConnectionId, ExpectedRevision = request.ExpectedRevision, ClientSecret = request.ClientSecret }, ct), cancellationToken);
        return new() { ConnectionId = result.ConnectionId, Revision = result.Revision, State = result.State };
    }

    public async ValueTask<StartSetupTestResponse> Handle(StartSetupTestRequest request, CancellationToken cancellationToken)
    {
        await using var scope = await SetupScope.BeginAsync(db, caller, authority, null, exclusive: false, cancellationToken);
        scope.RequireWorkspace();
        var revision = await Changes(scope).TestableRevisionAsync(request.ConnectionId, cancellationToken);
        await scope.Transaction.CommitAsync(cancellationToken);
        return new() { CandidateRevision = revision };
    }

    public async ValueTask<StartSetupVerificationResponse> Handle(StartSetupVerificationRequest request, CancellationToken cancellationToken)
    {
        await using var scope = await SetupScope.BeginAsync(db, caller, authority, SetupPurpose.Recovery, exclusive: false, cancellationToken);
        scope.RequireWorkspace();
        var revision = await VerifiableRevisionAsync(scope.Db, request.ConnectionId, cancellationToken);
        await scope.Transaction.CommitAsync(cancellationToken);
        return new() { WorkingRevision = revision };
    }

    public async ValueTask<RecordSetupTestResponse> Handle(RecordSetupTestRequest request, CancellationToken cancellationToken)
    {
        await using var scope = await SetupScope.BeginAsync(db, caller, authority, request.Verification ? SetupPurpose.Recovery : null, exclusive: true,
            cancellationToken);
        scope.RequireWorkspace();
        if (request.Verification)
        {
            if (await VerifiableRevisionAsync(scope.Db, request.ConnectionId, cancellationToken) != request.Revision)
                throw new OperationFailure(FailureCode.Conflict, "The connection changed during the verification sign-in. Verify again.");
        }
        else
            await Changes(scope).RecordTestAsync(request.ConnectionId, request.Revision, request.Subject, request.Email, request.DisplayName, request.Admitted,
                null, null, cancellationToken);
        var session = scope.Session;
        session.TestKind = request.Verification ? SetupTestKind.Verification : SetupTestKind.Candidate;
        session.TestConnectionId = request.ConnectionId;
        session.TestRevision = request.Revision;
        session.TestSubject = request.Subject;
        session.TestEmail = request.Email;
        session.TestDisplayName = request.DisplayName;
        session.TestAdmitted = request.Admitted;
        session.TestedAt = time.GetUtcNow();
        session.Revision = checked(session.Revision + 1);
        await scope.Db.SaveChangesAsync(cancellationToken);
        await scope.Transaction.CommitAsync(cancellationToken);
        return new() { ConnectionId = request.ConnectionId, Revision = request.Revision };
    }

    public async ValueTask<ActivateSetupConnectionResponse> Handle(ActivateSetupConnectionRequest request, CancellationToken cancellationToken)
    {
        var result = await ChangeAsync(SetupPurpose.Recovery, (changes, ct) => changes.ActivateAsync(request.ConnectionId, request.ExpectedRevision, lockout: false, ct),
            cancellationToken);
        return new() { ConnectionId = result.ConnectionId, Revision = result.Revision, State = result.State };
    }

    public async ValueTask<DisableSetupConnectionResponse> Handle(DisableSetupConnectionRequest request, CancellationToken cancellationToken)
    {
        var result = await ChangeAsync(SetupPurpose.Recovery, (changes, ct) => changes.DisableAsync(request.ConnectionId, request.ExpectedRevision, lockout: false, ct),
            cancellationToken);
        return new() { ConnectionId = result.ConnectionId, Revision = result.Revision, State = result.State };
    }

    public async ValueTask<SetSetupAllowedConnectionsResponse> Handle(SetSetupAllowedConnectionsRequest request, CancellationToken cancellationToken)
    {
        var result = await ChangeAsync(SetupPurpose.Recovery, (changes, ct) => changes.SetAllowedAsync(new()
            { Allowed = request.Allowed, Preferred = request.Preferred, ExpectedAccessRevision = request.ExpectedAccessRevision }, lockout: false, ct), cancellationToken);
        return new() { AccessRevision = result.AccessRevision };
    }

    private async ValueTask<T> ChangeAsync<T>(SetupPurpose? purpose, Func<SignInConnectionChanges, CancellationToken, Task<T>> change, CancellationToken cancellationToken)
    {
        await using var scope = await SetupScope.BeginAsync(db, caller, authority, purpose, exclusive: true, cancellationToken);
        scope.RequireWorkspace();
        var result = await change(Changes(scope), cancellationToken);
        await scope.Transaction.CommitAsync(cancellationToken);
        return result;
    }

    private SignInConnectionChanges Changes(SetupScope scope) => new(scope.Db, caller, scope.Secrets(encryption), egress, audit, source, time);

    // An identity is verified through the working revision of an enabled connection of the allowed set, whatever its candidate.
    private static async Task<long> VerifiableRevisionAsync(CorfedoDbContext db, Guid connectionId, CancellationToken cancellationToken) =>
        await (from connection in db.SignInConnections
               join allowed in db.TenantSignInConnections on connection.ConnectionId equals allowed.ConnectionId
               where connection.ConnectionId == connectionId && connection.State == SignInConnectionState.Enabled
               select connection.WorkingRevision).SingleOrDefaultAsync(cancellationToken)
        ?? throw new OperationFailure(FailureCode.Conflict, "Verify through an enabled connection the workspace allows.");
}
