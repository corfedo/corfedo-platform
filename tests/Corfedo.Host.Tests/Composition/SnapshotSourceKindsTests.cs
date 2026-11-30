using System.Reflection;
using System.Runtime.CompilerServices;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Snapshots;

namespace Corfedo.Host.Tests.Composition;

public sealed class SnapshotSourceKindsTests
{
    // The feed delivers a store only rows of its source's declared kinds, so a source that reacted to any other kind would hold stale values.
    [Fact]
    public void Every_snapshot_source_reacts_only_to_its_declared_kinds()
    {
        var sources = new[] { typeof(Corfedo.Identity.Sessions.BrowserSessionSource), typeof(Corfedo.Features.Settings.TenantSettingsSource),
                typeof(Corfedo.Channel.Integrations.Installations.IntegrationCredentialSource) }
            .SelectMany(x => x.Assembly.GetTypes())
            .Select(type => (Type: type, Contract: type.GetInterfaces().SingleOrDefault(x => x.IsGenericType && x.GetGenericTypeDefinition() == typeof(ISnapshotSource<,>))))
            .Where(x => x.Contract is not null && !x.Type.IsAbstract).ToArray();
        Assert.Equal(13, sources.Length);
        foreach (var (type, contract) in sources)
        {
            var kinds = (IReadOnlySet<ChangeKind>)type.GetProperty("Kinds", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
            Assert.NotEmpty(kinds);
            // Changed and MayAffectLoading read only the row; the source's dependencies are not needed.
            var source = RuntimeHelpers.GetUninitializedObject(type);
            var changed = contract!.GetMethod("Changed")!;
            var mayAffect = contract.GetMethod("MayAffectLoading")!;
            var id = Guid.NewGuid();
            object key = contract.GetGenericArguments()[0] == typeof(Guid) ? id : id.ToString("D");
            foreach (var kind in Enum.GetValues<ChangeKind>().Where(x => !kinds.Contains(x)))
            foreach (var tenant in new Guid?[] { null, id })
            foreach (var rowKey in new[] { null, id.ToString("D"), "1" })
            {
                var row = new ChangeFeedRow { Kind = kind, TenantId = tenant, Key = rowKey, Revision = 1 };
                var tags = new List<SnapshotTag>();
                changed.Invoke(source, [row, tags]);
                Assert.True(tags.Count == 0, $"{type.Name} reacts to undeclared {kind}");
                Assert.False((bool)mayAffect.Invoke(source, [key, row])!, $"{type.Name} may be affected by undeclared {kind}");
            }
        }
    }
}
