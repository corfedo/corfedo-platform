using Corfedo.Contracts.Access;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Security;
using Microsoft.EntityFrameworkCore.Storage;
using Corfedo.Identity.SignIn;

namespace Corfedo.Features.Access.SignIn;

/// <summary>
/// Creating and editing workspace sign-in connections, rotating their client secret and testing a candidate. Each write requires an
/// active administrator, because a connection's mapping decides who signs in as whom.
/// </summary>
public sealed class SignInConnectionWriteHandlers(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor caller, SecretStorage secrets,
    IssuerEgress egress, AuditLog audit, AuditSource source, TimeProvider time)
    : IOperationHandler<CreateSignInConnectionRequest, CreateSignInConnectionResponse>,
        IOperationHandler<ChangeSignInConnectionRequest, ChangeSignInConnectionResponse>,
        IOperationHandler<RotateSignInSecretRequest, RotateSignInSecretResponse>,
        IOperationHandler<StartSignInTestRequest, StartSignInTestResponse>,
        IOperationHandler<RecordSignInTestRequest, RecordSignInTestResponse>
{
    private readonly SignInConnectionChanges _changes = new(db, caller, secrets, egress, audit, source, time);

    public async ValueTask<CreateSignInConnectionResponse> Handle(CreateSignInConnectionRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await BeginAsync(cancellationToken);
        var result = await _changes.CreateAsync(request.Name, request.Configuration, request.ClientSecret, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async ValueTask<ChangeSignInConnectionResponse> Handle(ChangeSignInConnectionRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await BeginAsync(cancellationToken);
        var result = await _changes.ChangeAsync(request, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async ValueTask<RotateSignInSecretResponse> Handle(RotateSignInSecretRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await BeginAsync(cancellationToken);
        var result = await _changes.RotateAsync(request, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async ValueTask<StartSignInTestResponse> Handle(StartSignInTestRequest request, CancellationToken cancellationToken)
    {
        await authorization.RequireDeclaredAsync(cancellationToken);
        await SignInAdministration.RequireAdministratorAsync(db, caller, cancellationToken);
        return new() { CandidateRevision = await _changes.TestableRevisionAsync(request.ConnectionId, cancellationToken) };
    }

    public async ValueTask<RecordSignInTestResponse> Handle(RecordSignInTestRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await BeginAsync(cancellationToken);
        var result = await _changes.RecordTestAsync(request.ConnectionId, request.CandidateRevision, request.Subject, request.Email, request.DisplayName,
            request.Admitted, request.GroupValues, request.GroupsError, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private Task<IDbContextTransaction> BeginAsync(CancellationToken cancellationToken) =>
        SignInAdministration.BeginAsync(db, authorization, caller, cancellationToken);
}
