using Corfedo.Contracts.Configuration;

namespace Corfedo.Features.Repositories;

/// <summary>Whether workspaces choose credential masking or the installation forces it on.</summary>
public enum CredentialMaskingCeiling { WorkspaceChoice, Always }

/// <summary>
/// The installation's repository options (<c>Repositories</c>). <c>Repositories:CredentialMasking</c> is the masking ceiling: with
/// <see cref="CredentialMaskingCeiling.Always"/> every workspace masks credentials whatever it stored, and the stored choice applies again when
/// the ceiling returns to <see cref="CredentialMaskingCeiling.WorkspaceChoice"/>.
/// </summary>
public sealed record RepositoryOptions : ISettings
{
    public static string Section => "Repositories";

    public CredentialMaskingCeiling CredentialMasking { get; init; } = CredentialMaskingCeiling.WorkspaceChoice;

    public void Validate()
    {
        if (!Enum.IsDefined(CredentialMasking)) throw new InvalidOperationException("Repositories:CredentialMasking must be WorkspaceChoice or Always.");
    }
}
