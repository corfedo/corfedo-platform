using Corfedo.Client.Transport;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Execution;
using Corfedo.Troupe;

namespace Corfedo.Host.Composition;

/// <summary>
/// The declared serving profiles and their roles. A workload identity names a profile and may call as that profile's sending roles, so a change
/// to profile declarations is an authorization change; the <c>corfedo-schema</c> value covers them so that caller and receiver agree.
/// </summary>
public static class PlatformProfiles
{
    public static IReadOnlyList<ProfileIdentity> Declared { get; } = CompositionExtensions.DeclaredProfiles<PlatformComposition>();

    public static IReadOnlyDictionary<string, IReadOnlyList<PlatformRole>> Roles { get; } = Declared.ToDictionary(profile => profile.Name,
        profile => (IReadOnlyList<PlatformRole>)[.. profile.Roles.Select(role => PlatformRoles.Parse(role)
            ?? throw new InvalidOperationException($"Profile {profile.Name} names {role}, which is not a platform role."))], StringComparer.Ordinal);

    /// <summary>The operation methods with the <c>corfedo-schema</c> value over their wire schema and the declared profiles.</summary>
    public static OperationMethods Wire(OperationMethods methods) => methods.WithProfiles(Declared.Select(profile => (profile.Name, profile.Roles.AsEnumerable())));
}
