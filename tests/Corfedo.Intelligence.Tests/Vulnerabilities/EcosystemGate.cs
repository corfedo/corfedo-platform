using Corfedo.Data.Entities.Intelligence;

namespace Corfedo.Intelligence.Tests.Vulnerabilities;

/// <summary>The tests an ecosystem needs before it is supported for vulnerability matching.</summary>
public enum GateItem { Identity, IdentityRules, ConcreteVersions, Adversarial, RangeTypes, ListedVersions, RecordedFixtures }

/// <summary>Marks a test as covering one gate item for the listed ecosystems.</summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public sealed class EcosystemGateAttribute(GateItem item, params DependencyEcosystem[] ecosystems) : Attribute
{
    public GateItem Item { get; } = item;
    public IReadOnlyList<DependencyEcosystem> Ecosystems { get; } = ecosystems;
}
