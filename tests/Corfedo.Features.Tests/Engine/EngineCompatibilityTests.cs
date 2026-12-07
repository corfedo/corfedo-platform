using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Engine;

namespace Corfedo.Features.Tests.Engine;

public class EngineCompatibilityTests
{
    internal static RegisterNodeRequest Request(NodeRole role)
    {
        var request = new RegisterNodeRequest
        {
        Node = new() { NodeId = "engine-1", Incarnation = EngineGuid.ToBytes(Guid.NewGuid()) },
        Role = role, EngineRelease = "0.2.0-fixture", SupportedProtocolVersions = { 1U }, SupportedArtifactFormats = { 1 }, StorageBackends = { "shared" },
        AdvertisedEndpoint = role == NodeRole.Search ? "https://search.example.test:7443" : ""
        };
        if (role == NodeRole.Search)
            request.Search = new() { ManagedMemoryBytes = 1024, MaxDiskBytes = 2048, MaxConcurrentLoads = 1, MaxAssignments = 1, MaxArtifactBytes = 1024,
                MinOutputRevision = EngineCompatibility.MinimumOutputRevision };
        else
            request.Indexer = new() { Slots = 2, MaxBuildMemoryBytes = 1024 };
        return request;
    }

    [Theory]
    [InlineData(NodeRole.Search)]
    [InlineData(NodeRole.Indexer)]
    public void Compatible_registration_selects_wire_and_artifact_versions(NodeRole role)
    {
        var request = Request(role);
        // Release identity is not a substitute for either compatibility dimension.
        request.EngineRelease = "12.0.0+build.7";
        request.SupportedProtocolVersions.Insert(0, 99);
        Formats(request).Insert(0, 8);
        var response = EngineCompatibility.Evaluate(request);
        Assert.Equal(LifecycleDecision.Accepted, response.Decision);
        Assert.Equal(RegistrationRejectionReason.Unspecified, response.RejectionReason);
        Assert.Equal(1U, response.Selection.ProtocolVersion);
        Assert.Equal(1U, response.Selection.ArtifactFormat);
        Assert.Equal(5000U, response.HeartbeatIntervalMs);
    }

    [Theory]
    [InlineData(NodeRole.Indexer, 2U)]
    [InlineData(NodeRole.Search, 2U)]
    public void Unimplemented_role_wire_version_is_rejected_without_fallback(NodeRole role, uint version)
    {
        var request = Request(role); request.SupportedProtocolVersions.Clear(); request.SupportedProtocolVersions.Add(version);
        var response = EngineCompatibility.Evaluate(request);
        Assert.Equal(LifecycleDecision.Rejected, response.Decision);
        Assert.Equal(RegistrationRejectionReason.UnsupportedProtocol, response.RejectionReason);
        Assert.Null(response.Selection);
    }

    // A search node declares the module ranking rounds by listing version 2 beside version 1; registration still selects version 1.
    [Fact]
    public void Ranking_rounds_version_is_declared_but_never_selected()
    {
        var request = Request(NodeRole.Search); request.SupportedProtocolVersions.Add(2U);
        var response = EngineCompatibility.Evaluate(request);
        Assert.Equal(LifecycleDecision.Accepted, response.Decision); Assert.Equal(1U, response.Selection.ProtocolVersion);
        Assert.True(EngineCompatibility.ServesRankingRounds([1, 2])); Assert.True(EngineCompatibility.ServesRankingRounds([2, 3]));
        Assert.False(EngineCompatibility.ServesRankingRounds([1])); Assert.False(EngineCompatibility.ServesRankingRounds([1, 3]));
    }

    public static IEnumerable<object[]> Rejections()
    {
        foreach (var role in new[] { NodeRole.Search, NodeRole.Indexer })
        foreach (var scenario in new[] { "release-absent", "protocol-absent", "artifact-absent", "capacity-absent",
            "release-invalid", "release-leading-zero", "release-long", "protocol-zero", "protocol-duplicate", "protocol-many",
            "artifact-zero", "artifact-duplicate", "artifact-many", "identity", "incarnation", "role", "capacity", "capacity-zero", "capacity-above", "endpoint",
            "backends-absent", "backend-invalid", "backend-duplicate", "artifact-bytes", "zone-long", "zone-control", "protocol-unsupported", "artifact-unsupported", "both-unsupported" })
            yield return [role, scenario];
    }

    [Theory]
    [MemberData(nameof(Rejections))]
    public void Invalid_or_unsupported_registration_is_rejected_without_selection(NodeRole role, string scenario)
    {
        var request = Request(role);
        var expected = RegistrationRejectionReason.InvalidCapabilities;
        switch (scenario)
        {
            case "release-absent": request.EngineRelease = ""; expected = RegistrationRejectionReason.MissingCapabilities; break;
            case "protocol-absent": request.SupportedProtocolVersions.Clear(); expected = RegistrationRejectionReason.MissingCapabilities; break;
            case "artifact-absent": Formats(request).Clear(); expected = RegistrationRejectionReason.MissingCapabilities; break;
            case "capacity-absent": request.ClearCapacity(); expected = RegistrationRejectionReason.MissingCapabilities; break;
            case "release-invalid": request.EngineRelease = "development"; break;
            case "release-leading-zero": request.EngineRelease = "1.0.0-01"; break;
            case "release-long": request.EngineRelease = "1.0.0+" + new string('x', 128); break;
            case "protocol-zero": request.SupportedProtocolVersions.Add(0); break;
            case "protocol-duplicate": request.SupportedProtocolVersions.Add(request.SupportedProtocolVersions[0]); break;
            case "protocol-many": request.SupportedProtocolVersions.Add(Enumerable.Range(2, 16).Select(x => (uint)x)); break;
            case "artifact-zero": Formats(request).Add(0); break;
            case "artifact-duplicate": Formats(request).Add(1); break;
            case "artifact-many": Formats(request).Add(Enumerable.Range(2, 16).Select(x => (uint)x)); break;
            case "identity": request.Node.NodeId = "../node"; break;
            case "incarnation": request.Node.Incarnation = Google.Protobuf.ByteString.CopyFrom(new byte[16]); break;
            case "role": request.Role = role == NodeRole.Search ? NodeRole.Indexer : NodeRole.Search; break;
            case "capacity": if (role == NodeRole.Search) request.Search.MaxConcurrentLoads = 0; else request.Indexer.Slots = 0; break;
            case "capacity-zero": if (role == NodeRole.Search) request.Search.MaxAssignments = 0; else request.Indexer.MaxBuildMemoryBytes = 0; break;
            case "capacity-above": if (role == NodeRole.Search) request.Search.MaxAssignments = EngineLimits.MaxNodeAssignments + 1; else request.Indexer.Slots = 65; break;
            case "backends-absent": request.StorageBackends.Clear(); expected = RegistrationRejectionReason.MissingCapabilities; break;
            case "backend-invalid": request.StorageBackends.Add("../local"); break;
            case "backend-duplicate": request.StorageBackends.Add("shared"); break;
            case "artifact-bytes": if (role == NodeRole.Search) request.Search.MaxArtifactBytes = 0; else request.StorageBackends.Add(new string('b', 129)); break;
            case "endpoint": request.AdvertisedEndpoint = "https://user:secret@search.example.test"; break;
            case "zone-long": request.Zone = new string('z', 65); break;
            case "zone-control": request.Zone = "eu\ncentral"; break;
            case "protocol-unsupported": request.SupportedProtocolVersions[0] = 99; expected = RegistrationRejectionReason.UnsupportedProtocol; break;
            case "artifact-unsupported": Formats(request)[0] = 99; expected = RegistrationRejectionReason.UnsupportedArtifactFormat; break;
            case "both-unsupported": request.SupportedProtocolVersions[0] = 99; Formats(request)[0] = 99; expected = RegistrationRejectionReason.UnsupportedProtocol; break;
        }
        var response = EngineCompatibility.Evaluate(request);
        Assert.Equal(LifecycleDecision.Rejected, response.Decision);
        Assert.Equal(expected, response.RejectionReason);
        Assert.Null(response.Selection);
        Assert.Equal(0U, response.HeartbeatIntervalMs);
    }

    // A search node reports the oldest output revision it reads. One that reads every revision Control serves is accepted; one that reports
    // none is missing a capability, and one that stopped reading served output is rejected after the wire and format checks.
    [Theory]
    [InlineData("same", RegistrationRejectionReason.Unspecified)]
    [InlineData("absent", RegistrationRejectionReason.MissingCapabilities)]
    [InlineData("newer", RegistrationRejectionReason.UnsupportedOutputRevision)]
    [InlineData("newer-protocol-unsupported", RegistrationRejectionReason.UnsupportedProtocol)]
    [InlineData("newer-artifact-unsupported", RegistrationRejectionReason.UnsupportedArtifactFormat)]
    public void Search_node_output_revision_floor_is_checked_at_registration(string scenario, RegistrationRejectionReason expected)
    {
        var request = Request(NodeRole.Search);
        request.Search.MinOutputRevision = scenario switch
        {
            "same" => EngineCompatibility.MinimumOutputRevision, "absent" => 0, _ => EngineCompatibility.MinimumOutputRevision + 1
        };
        if (scenario == "newer-protocol-unsupported") request.SupportedProtocolVersions[0] = 99;
        if (scenario == "newer-artifact-unsupported") Formats(request)[0] = 99;
        var response = EngineCompatibility.Evaluate(request);
        Assert.Equal(expected == RegistrationRejectionReason.Unspecified ? LifecycleDecision.Accepted : LifecycleDecision.Rejected, response.Decision);
        Assert.Equal(expected, response.RejectionReason);
    }

    private static Google.Protobuf.Collections.RepeatedField<uint> Formats(RegisterNodeRequest request) => request.SupportedArtifactFormats;
}
