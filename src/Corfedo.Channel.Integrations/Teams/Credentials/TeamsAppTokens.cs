using System.Collections.Concurrent;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Features.Integrations.Apps;
using Corfedo.Features.Integrations.Teams.Client;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Snapshots;

namespace Corfedo.Channel.Integrations.Teams.Credentials;

/// <summary>An app's Entra application and a Bot Connector token for it.</summary>
public sealed record TeamsAppAccess
{
    public required Guid ApplicationId { get; init; }
    public required string Token { get; init; }

    public override string ToString() => $"{nameof(TeamsAppAccess)} {ApplicationId:D}";
}

/// <summary>
/// Bot Connector tokens of the apps' credentials, from each app's home tenant, kept until <see cref="RenewBefore"/> their expiry. A token is keyed
/// by the credential it was issued for, so a replaced credential requests a new one. Each request's outcome for a tenant app is recorded on its
/// check record, which the app page shows. A token Teams refused is dropped (<see cref="Refused"/>).
/// </summary>
public sealed class TeamsAppTokens(SnapshotStore<Guid, TeamsAppCredential> apps, TeamsEntra entra, OperationInvoker destination, TimeProvider time)
{
    public static readonly TimeSpan RenewBefore = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<Guid, (TeamsCredential Credential, TeamsAppToken Token)> _tokens = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _gates = new();

    /// <summary>The app's access; null when the app is unknown or has no credential in this process. A refused token request is a <see cref="TeamsEntraFailure"/>.</summary>
    public async Task<TeamsAppAccess?> ForAsync(Guid appId, CancellationToken cancellationToken)
    {
        if (await apps.GetAsync(appId, cancellationToken) is not { Credential: { } credential } app) return null;
        if (Current(appId, credential) is { } cached) return new() { ApplicationId = app.ApplicationId, Token = cached };
        var gate = _gates.GetOrAdd(appId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (Current(appId, credential) is { } again) return new() { ApplicationId = app.ApplicationId, Token = again };
            TeamsAppToken token;
            try { token = await entra.AppTokenAsync(credential, credential.HomeTenantId, cancellationToken); }
            catch (TeamsEntraFailure failure)
            {
                await RecordAsync(app, failure.Code, cancellationToken);
                throw;
            }
            await RecordAsync(app, null, cancellationToken);
            _tokens[appId] = (credential, token);
            return new() { ApplicationId = app.ApplicationId, Token = token.AccessToken };
        }
        finally { gate.Release(); }
    }

    /// <summary>Drops the app's token after Teams refused it, so the next call requests a new one.</summary>
    public void Refused(Guid appId) => _tokens.TryRemove(appId, out _);

    private string? Current(Guid appId, TeamsCredential credential) =>
        _tokens.TryGetValue(appId, out var entry) && ReferenceEquals(entry.Credential, credential) && entry.Token.ExpiresOn - RenewBefore > time.GetUtcNow()
            ? entry.Token.AccessToken : null;

    private async Task RecordAsync(TeamsAppCredential app, string? failure, CancellationToken cancellationToken)
    {
        if (app.CredentialId is { } credentialId)
            await destination.InvokeSystemAsync(new RecordTeamsAppToken { AppId = app.AppId, CredentialId = credentialId, FailureCode = failure }, cancellationToken);
    }
}

/// <summary>Records the outcome of a token request with a tenant app's credential on its check record. Invoked unbound.</summary>
[Operation("integrations.teams_apps.record_token", PlatformRole.Integrations)]
public sealed record RecordTeamsAppToken : IInstallationOperation<Unit>
{
    public required Guid AppId { get; init; }
    public required Guid CredentialId { get; init; }
    public string? FailureCode { get; init; }
}

public sealed class RecordTeamsAppTokenHandler(CorfedoDbContext db, TimeProvider time) : IOperationHandler<RecordTeamsAppToken, Unit>
{
    public async ValueTask<Unit> Handle(RecordTeamsAppToken request, CancellationToken cancellationToken)
    {
        await IntegrationAppChecks.RecordAsync(db, request.AppId, request.CredentialId, request.FailureCode, time.GetUtcNow(), cancellationToken);
        return default;
    }
}
